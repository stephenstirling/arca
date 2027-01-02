using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Arca.Core;

/// <summary>
/// Checks password-protected files in a RAR5, which SharpCompress unpacks without checking. It reads the checksums from
/// the archive's headers itself. Written only from published documentation: RARLAB's RAR 5.0 technote
/// (https://www.rarlab.com/technote.htm) for the headers, and for how a password changes a checksum ("tweaked"), section 5
/// of https://github.com/bitplane/rar-research/blob/HEAD/doc/ENCRYPTION_WRITE_SIDE.md. No UnRAR source was used.
/// </summary>
internal sealed class Rar5Checksums
{
    public enum Verdict { Good, Bad, CannotTell }

    private const int MaxHeader = 2 * 1024 * 1024;   // as the technote says
    private const int MaxKdfCount = 24;              // SharpCompress refuses more, too

    /// <param name="Crc">Null when the archive stores none. The same goes for <paramref name="Blake2"/>.</param>
    internal sealed record Stored(uint? Crc, byte[]? Blake2, bool Encrypted, bool Tweaked, int KdfCount, byte[] Salt);

    private readonly Dictionary<string, List<Stored>> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Salt, int KdfCount), byte[]> _keys = new();
    private readonly string _password;
    private bool _namesEncrypted;

    /// <summary>
    /// Set when the list of files is damaged and the names are encrypted too: SharpCompress then leaves files out without a word.
    /// </summary>
    public string? MissingFiles { get; private set; }

    private Rar5Checksums(string? password) => _password = password ?? "";

    /// <param name="openParts">Opens each part of the archive in turn.</param>
    public static Rar5Checksums Read(IEnumerable<Func<Stream>> openParts, string? password, int maxEntries, CancellationToken cancellationToken)
    {
        var checksums = new Rar5Checksums(password);
        try
        {
            foreach (var open in openParts)
            {
                using var part = open();
                checksums.ReadPart(part, maxEntries, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or ArgumentException)
        {
            // Damaged: files that were not reached count as "can't tell", never as good.
            if (checksums._namesEncrypted) checksums.MissingFiles = "part of its list of files is damaged, so files may be missing";
        }
        return checksums;
    }

    /// <summary>Starts checking one file. <paramref name="path"/> is its normalized path in the archive.</summary>
    /// <param name="encrypted">Whether SharpCompress sees the file as password-protected.</param>
    /// <returns>Null when SharpCompress checks the file itself, as it does for every one without a password.</returns>
    public FileCheck? Start(string path, bool encrypted)
    {
        var stored = _files.GetValueOrDefault(path) ?? [];
        return encrypted || stored.Any(s => s.Encrypted) ? new FileCheck(this, stored, encrypted) : null;
    }

    public sealed class FileCheck
    {
        private readonly Rar5Checksums _owner;
        private readonly List<Stored> _stored;
        private readonly bool _decrypted;
        private readonly Blake2sp? _blake2;

        internal FileCheck(Rar5Checksums owner, List<Stored> stored, bool decrypted)
        {
            (_owner, _stored, _decrypted) = (owner, stored, decrypted);
            if (_stored.Any(s => s.Blake2 is not null)) _blake2 = new Blake2sp();
        }

        public void Update(ReadOnlySpan<byte> data) => _blake2?.Update(data);

        /// <param name="crc">The finished CRC-32 of everything that was read.</param>
        public Verdict Finish(uint crc)
        {
            // Without password check data SharpCompress takes the file for an unprotected one, and hands over scrambled bytes.
            if (!_decrypted) return Verdict.Bad;

            // Usually there is one. Two files with the same path can't be told apart here, but a damaged one matches neither.
            var hash = _blake2?.Finish();
            var verdicts = _stored.Select(s => _owner.Compare(s, crc, hash)).ToList();
            return verdicts.Contains(Verdict.Good) ? Verdict.Good
                : verdicts.Count == 0 || verdicts.Contains(Verdict.CannotTell) ? Verdict.CannotTell
                : Verdict.Bad;
        }
    }

    private Verdict Compare(Stored stored, uint crc, byte[]? hash)
    {
        if (stored.Blake2 is not null)
        {
            var expected = stored.Tweaked ? HMACSHA256.HashData(Key(stored), hash!) : hash!;
            return expected.AsSpan().SequenceEqual(stored.Blake2) ? Verdict.Good : Verdict.Bad;
        }
        if (stored.Crc is not { } storedCrc) return Verdict.CannotTell;
        return (stored.Tweaked ? Tweak(crc, Key(stored)) : crc) == storedCrc ? Verdict.Good : Verdict.Bad;
    }

    private static uint Tweak(uint crc, byte[] key)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, crc);
        var mac = HMACSHA256.HashData(key, bytes);
        uint folded = 0;
        for (int i = 0; i < mac.Length; i += 4) folded ^= BinaryPrimitives.ReadUInt32LittleEndian(mac.AsSpan(i));
        return folded;
    }

    /// <summary>The key for checksums: the same derivation as the one for the data, 16 rounds further.</summary>
    private byte[] Key(Stored stored)
    {
        var id = (Convert.ToHexString(stored.Salt), stored.KdfCount);
        if (!_keys.TryGetValue(id, out var key)) _keys[id] = key = Derive(stored.Salt, (1 << stored.KdfCount) + 16);
        return key;
    }

    private byte[] Derive(byte[] salt, int rounds) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(_password), salt, rounds, HashAlgorithmName.SHA256, 32);

    private void ReadPart(Stream part, int maxEntries, CancellationToken cancellationToken)
    {
        var signature = new byte[8];
        part.ReadExactly(signature);
        if (!signature.AsSpan().SequenceEqual("Rar!\x1A\x07\x01\0"u8)) throw new InvalidDataException("Not a RAR5.");

        byte[]? headerKey = null;
        for (int seen = 0; seen <= maxEntries * 4L && part.Position < part.Length; seen++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var header = new Fields(headerKey is null ? ReadHeader(part) : ReadEncryptedHeader(part, headerKey));
            ulong type = header.Number(), flags = header.Number();
            if (type == 4)
            {
                _ = header.Number();   // version
                _ = header.Number();   // flags
                int count = header.Bytes(1)[0];
                if (count > MaxKdfCount) throw new InvalidDataException("Too many rounds.");
                _namesEncrypted = true;
                headerKey = Derive(header.Bytes(16).ToArray(), 1 << count);
                continue;
            }
            if (type == 5) return;

            ulong extraSize = (flags & 1) != 0 ? header.Number() : 0;
            ulong dataSize = (flags & 2) != 0 ? header.Number() : 0;
            // Of a file split over parts, only the last piece has the checksum of the whole file.
            if (type == 2 && (flags & 0x10) == 0) AddFile(header, extraSize);

            if (dataSize > (ulong)(part.Length - part.Position)) throw new EndOfStreamException();
            part.Position += (long)dataSize;
        }
    }

    private void AddFile(Fields header, ulong extraSize)
    {
        ulong fileFlags = header.Number();
        _ = header.Number();                                  // unpacked size
        _ = header.Number();                                  // attributes
        if ((fileFlags & 2) != 0) header.Bytes(4);            // time
        uint? crc = (fileFlags & 4) != 0 ? BinaryPrimitives.ReadUInt32LittleEndian(header.Bytes(4)) : null;
        _ = header.Number();                                  // compression
        _ = header.Number();                                  // system
        var name = Encoding.UTF8.GetString(header.Bytes(header.Number()));
        if ((fileFlags & 1) != 0) return;                     // a folder

        var stored = new Stored(crc, null, false, false, 0, []);
        var extra = new Fields(header.Last(extraSize).ToArray());
        while (!extra.AtEnd)
        {
            var record = new Fields(extra.Bytes(extra.Number()).ToArray());
            switch (record.Number())
            {
                case 1:
                    ulong version = record.Number(), flags = record.Number();
                    int count = record.Bytes(1)[0];
                    if (version != 0 || count > MaxKdfCount) throw new InvalidDataException("Unknown encryption.");
                    stored = stored with { Encrypted = true, Tweaked = (flags & 2) != 0, KdfCount = count, Salt = record.Bytes(16).ToArray() };
                    break;
                case 2 when record.Number() == 0:
                    stored = stored with { Blake2 = record.Bytes(32).ToArray() };
                    break;
            }
        }

        // SharpCompress shows a backslash inside a name as a hyphen.
        var path = ArchivePaths.Normalize(name.Replace('\\', '-'));
        if (!_files.TryGetValue(path, out var same)) _files[path] = same = [];
        same.Add(stored);
    }

    /// <summary>The next header from its type on, once its own CRC-32 is found right.</summary>
    private static byte[] ReadHeader(Stream input)
    {
        var crc = new byte[4];
        input.ReadExactly(crc);
        var size = new List<byte>(3);
        ulong length = 0;
        for (int shift = 0; ; shift += 7)
        {
            int b = input.ReadByte();
            if (b < 0) throw new EndOfStreamException();
            size.Add((byte)b);
            length |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            if (size.Count == 3) throw new InvalidDataException("Header too long.");
        }
        if (length is 0 or > MaxHeader) throw new InvalidDataException("Header too long.");
        var header = new byte[length];
        input.ReadExactly(header);
        var actual = Crc32.Update(Crc32.Update(Crc32.Seed, size.ToArray()), header);
        if (Crc32.Finish(actual) != BinaryPrimitives.ReadUInt32LittleEndian(crc)) throw new InvalidDataException("Damaged header.");
        return header;
    }

    /// <summary>With "encrypt file names", every header is a 16-byte start value and then whole blocks of AES-256.</summary>
    private static byte[] ReadEncryptedHeader(Stream part, byte[] key)
    {
        var iv = new byte[16];
        part.ReadExactly(iv);
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var decryptor = aes.CreateDecryptor();
        return ReadHeader(new BlockReader(part, decryptor));
    }

    /// <summary>Decrypts no further than asked, so the part stands right after the header's last block.</summary>
    private sealed class BlockReader(Stream input, ICryptoTransform decryptor) : Stream
    {
        private readonly byte[] _block = new byte[16];
        private int _used = 16;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;
            if (_used == 16)
            {
                var encrypted = new byte[16];
                input.ReadExactly(encrypted);
                decryptor.TransformBlock(encrypted, 0, 16, _block, 0);
                _used = 0;
            }
            int n = Math.Min(count, 16 - _used);
            Array.Copy(_block, _used, buffer, offset, n);
            _used += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Reads the fields of one header, and never past its end.</summary>
    private sealed class Fields(byte[] data)
    {
        private int _at;

        public bool AtEnd => _at >= data.Length;

        public ulong Number()
        {
            ulong value = 0;
            for (int shift = 0; shift < 70; shift += 7)
            {
                byte b = Bytes(1)[0];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return value;
            }
            throw new InvalidDataException("Number too long.");
        }

        public ReadOnlySpan<byte> Bytes(ulong count)
        {
            if (count > (ulong)(data.Length - _at)) throw new InvalidDataException("Field too long.");
            _at += (int)count;
            return data.AsSpan(_at - (int)count, (int)count);
        }

        /// <summary>The last bytes of the header, which may not reach back over what was already read.</summary>
        public ReadOnlySpan<byte> Last(ulong count)
        {
            if (count > (ulong)(data.Length - _at)) throw new InvalidDataException("Field too long.");
            return data.AsSpan(data.Length - (int)count);
        }
    }
}
