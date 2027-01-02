using System.Security.Cryptography;
using System.Text;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

/// <summary>
/// SharpCompress doesn't check password-protected files in a RAR5, so Arca does. The archives are made here from the
/// published format, except for one that WinRAR made: it shows that both sides understand the format the same way.
/// </summary>
public sealed class Rar5ChecksumTests : IDisposable
{
    private const string Password = "test";

    private readonly string _dir = Directory.CreateTempSubdirectory("arca-rar5-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>The first file of SharpCompress's own test archive Rar5.none.encrypted.rar (MIT license), made by WinRAR.</summary>
    private const string MadeByWinRar = "526172211a0701004fd19ba60c01050800070101e9818480008cfc3fd35602033c900004850020fc2835bf80000009736d616c6c2e62696e300100030f6b709fb1c3c9ee2a39e6575cf88d0a9e070f9c2933a5ec7508a8bfd6383b5c1651290cbed74c8d807a1deb600a030200006dc64717da01ab865669f89620c7d773bf59177e58761d77565103050400";

    public enum Sum { None, Crc, Blake2 }

    private static readonly byte[] Salt = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];
    private const int KdfCount = 4;   // 16 rounds: quick, and as valid as the usual 32,768

    private static byte[] Derive(int rounds) => Rfc2898DeriveBytes.Pbkdf2(Password, Salt, rounds, HashAlgorithmName.SHA256, 32);

    private static byte[] Number(long value)
    {
        var bytes = new List<byte>();
        for (; value > 0x7F; value >>= 7) bytes.Add((byte)(value & 0x7F | 0x80));
        bytes.Add((byte)value);
        return [.. bytes];
    }

    private static byte[] Header(byte[] content)
    {
        byte[] sized = [.. Number(content.Length), .. content];
        return [.. BitConverter.GetBytes(Crc32.Compute(sized)), .. sized];
    }

    private static byte[] Encrypt(byte[] data, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = Derive(1 << KdfCount);
        aes.Padding = PaddingMode.Zeros;
        return aes.EncryptCbc(data, iv, PaddingMode.Zeros);
    }

    /// <summary>One piece of a file: a header and its data. Flags 8 and 0x10 say that it goes on from, or into, another part.</summary>
    private static byte[] Piece(string name, byte[] whole, byte[] packed, Sum sum, bool tweaked, bool passwordCheck, int split = 0)
    {
        var iv = new byte[16];
        bool last = (split & 0x10) == 0;
        byte[] crc = BitConverter.GetBytes(Crc32.Compute(last ? whole : packed));
        var blake = new Blake2sp();
        blake.Update(last ? whole : packed);
        byte[] hash = blake.Finish();
        if (tweaked && last)
        {
            var key = Derive((1 << KdfCount) + 16);
            hash = HMACSHA256.HashData(key, hash);
            var mac = HMACSHA256.HashData(key, crc);
            crc = [.. Enumerable.Range(0, 4).Select(i => (byte)Enumerable.Range(0, 8).Aggregate(0, (x, j) => x ^ mac[i + j * 4]))];
        }

        var check = Derive((1 << KdfCount) + 32);
        byte[] folded = [.. Enumerable.Range(0, 8).Select(i => (byte)(check[i] ^ check[i + 8] ^ check[i + 16] ^ check[i + 24]))];
        byte[] encryption = [1, 0, (byte)((passwordCheck ? 1 : 0) | (tweaked && last ? 2 : 0)), KdfCount, .. Salt, .. iv,
            .. passwordCheck ? [.. folded, .. SHA256.HashData(folded)[..4]] : Array.Empty<byte>()];
        byte[] extra = [.. Number(encryption.Length), .. encryption];
        if (sum == Sum.Blake2) extra = [.. extra, 34, 2, 0, .. hash];
        var nameBytes = Encoding.UTF8.GetBytes(name);
        return [.. Header([2, (byte)(3 | split), .. Number(extra.Length), .. Number(packed.Length), (byte)(sum == Sum.Crc ? 4 : 0),
            .. Number(whole.Length), 0x20, .. sum == Sum.Crc ? crc : [], 0, 0, .. Number(nameBytes.Length), .. nameBytes, .. extra]), .. packed];
    }

    private static byte[] Archive(params byte[][] files) =>
        [.. "Rar!\x1A\x07\x01\0"u8, .. Header([1, 0, 0]), .. files.SelectMany(f => f), .. Header([5, 0, 0])];

    private static readonly byte[] Content = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 200).Select(i => $"line {i}\n")));

    private static byte[] File1(Sum sum, bool tweaked = true, bool passwordCheck = true) =>
        Piece("folder/one.txt", Content, Encrypt(Content, new byte[16]), sum, tweaked, passwordCheck);

    private string Save(byte[] rar, string name = "a.rar")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, rar);
        return path;
    }

    private (ExtractResult Result, string Folder) Extract(string archive, string password = Password)
    {
        var folder = Path.Combine(_dir, "out");
        return (ArchiveService.Extract(archive, folder, new ExtractOptions { Password = password, SmartFolder = false }), folder);
    }

    private static byte[] Damaged(byte[] rar, int fromEnd = 200)
    {
        var copy = (byte[])rar.Clone();
        copy[^fromEnd] ^= 1;
        return copy;
    }

    private void AssertGood(string archive, int files = 1)
    {
        var (result, folder) = Extract(archive);
        Assert.Equal((files, 0, 0), (result.FilesExtracted, result.Skipped.Count, result.Unverified.Count));
        Assert.Equal(Content, File.ReadAllBytes(Path.Combine(folder, "folder", "one.txt")));
        var test = ArchiveService.Test(archive, Password);
        Assert.True(test.AllGood);
        Assert.Equal(files, test.FilesOk);
    }

    private void AssertRefused(string archive, string password = Password)
    {
        var (result, folder) = Extract(archive, password);
        Assert.Equal(0, result.FilesExtracted);
        Assert.Equal("the password is wrong, or the file is damaged", Assert.Single(result.Skipped).Reason);
        Assert.Empty(Directory.GetFiles(folder, "*", SearchOption.AllDirectories));
        var test = ArchiveService.Test(archive, password);
        Assert.False(test.AllGood);
        Assert.Single(test.Failed);
        Assert.Empty(ArchiveService.ReadIntoMemory(archive, ["folder/one.txt"], password, SafetyLimits.Default).Files);
    }

    [Theory]
    [InlineData("", "dd0e891776933f43c7d032b08a917e25741f8aa9a12c12e1cac8801500f2ca4f")]
    [InlineData("abc", "70f75b58f1fecab821db43c88ad84edde5a52600616cd22517b7bb14d440a7d5")]
    public void Blake2sp_gives_the_published_results(string text, string expected)
    {
        var hash = new Blake2sp();
        hash.Update(Encoding.ASCII.GetBytes(text));
        Assert.Equal(expected, Convert.ToHexStringLower(hash.Finish()));
    }

    [Fact]
    public void Blake2sp_does_not_depend_on_how_the_data_is_cut()
    {
        var data = new byte[5000];
        new Random(1).NextBytes(data);
        var whole = new Blake2sp();
        whole.Update(data);
        var pieces = new Blake2sp();
        for (int at = 0, n = 1; at < data.Length; at += n, n = n * 3 % 97 + 1) pieces.Update(data.AsSpan(at, Math.Min(n, data.Length - at)));
        Assert.Equal(whole.Finish(), pieces.Finish());
    }

    [Fact]
    public void Checks_an_archive_made_by_WinRAR()
    {
        var rar = Convert.FromHexString(MadeByWinRar);
        var good = ArchiveService.Test(Save(rar), Password);
        Assert.Equal((1, true), (good.FilesOk, good.AllGood));

        int dataEnd = rar.Length - 8;   // the last header is 8 bytes; before it are the file's 16 encrypted bytes
        rar[dataEnd - 16] ^= 1;
        var damaged = ArchiveService.Test(Save(rar), Password);
        Assert.Equal((0, 1), (damaged.FilesOk, damaged.Failed.Count));
    }

    [Theory]
    [InlineData(Sum.Crc, true)]
    [InlineData(Sum.Crc, false)]
    [InlineData(Sum.Blake2, true)]
    [InlineData(Sum.Blake2, false)]
    public void Finds_damage_and_passes_good_files(Sum sum, bool tweaked)
    {
        var rar = Archive(File1(sum, tweaked));
        AssertGood(Save(rar));
        Directory.Delete(Path.Combine(_dir, "out"), recursive: true);
        AssertRefused(Save(Damaged(rar)));
        AssertRefused(Save(rar), "wrong");
    }

    [Fact]
    public void Says_so_when_there_is_nothing_to_compare()
    {
        var archive = Save(Damaged(Archive(File1(Sum.None))));
        var (result, _) = Extract(archive);
        Assert.Equal(1, result.FilesExtracted);
        Assert.Single(result.Unverified);
        Assert.Empty(result.Skipped);

        var test = ArchiveService.Test(archive, Password);
        Assert.Single(test.Unverified);
        Assert.Equal((0, false), (test.FilesOk, test.AllGood));
        Assert.Equal("Extracted, but Arca couldn't verify it. Keep the original archive", CouldNotVerify.Extracted(1));
    }

    [Fact]
    public void Repair_leaves_out_what_cannot_be_verified()
    {
        var archive = Save(Archive(File1(Sum.None), Piece("two.txt", Content, Encrypt(Content, new byte[16]), Sum.Crc, true, true)));
        var result = ArchiveRepairService.RepairToZip(archive, Path.Combine(_dir, "fixed.zip"), Password);
        Assert.Equal(1, result.FilesRecovered);
        Assert.Contains("couldn't verify", Assert.Single(result.Skipped).Reason);
    }

    [Theory]
    [InlineData(Sum.None)]
    [InlineData(Sum.Crc)]
    public void Scrambled_bytes_never_pass_when_no_password_check_is_stored(Sum sum)
    {
        // SharpCompress takes such a file for an unprotected one and doesn't decrypt it.
        var (result, folder) = Extract(Save(Archive(File1(sum, passwordCheck: false))));
        Assert.Equal(0, result.FilesExtracted);
        Assert.Single(result.Skipped);
        Assert.Empty(Directory.GetFiles(folder, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Checks_a_file_split_over_parts()
    {
        var packed = Encrypt(Content, new byte[16]);
        string first = "";
        void SaveParts(byte[] data)
        {
            byte[] Part(int number, int from, int to, int split) =>
                [.. "Rar!\x1A\x07\x01\0"u8, .. Header(number == 0 ? [1, 0, 1] : [1, 0, 3, (byte)number]),
                    .. Piece("folder/one.txt", Content, data[from..to], Sum.Crc, true, true, split), .. Header([5, 0, (byte)((split & 0x10) != 0 ? 1 : 0)])];
            first = Save(Part(0, 0, 640, 0x10), "set.part1.rar");
            Save(Part(1, 640, 1280, 0x18), "set.part2.rar");
            Save(Part(2, 1280, data.Length, 0x08), "set.part3.rar");
        }

        SaveParts(packed);
        AssertGood(first);
        Directory.Delete(Path.Combine(_dir, "out"), recursive: true);
        AssertRefused(first, "wrong");
        packed[700] ^= 1;   // in the middle part
        SaveParts(packed);
        AssertRefused(first);
    }

    /// <summary>The same archive with "encrypt file names": each header is encrypted by itself.</summary>
    private static byte[] WithEncryptedNames(params byte[][] files)
    {
        var rar = new List<byte>([.. "Rar!\x1A\x07\x01\0"u8, .. Header([4, 0, 0, 0, KdfCount, .. Salt])]);
        void Add(byte[] header, byte[] data) { rar.AddRange(new byte[16]); rar.AddRange(Encrypt(header, new byte[16])); rar.AddRange(data); }
        Add(Header([1, 0, 0]), []);
        foreach (var file in files)
        {
            int data = Encrypt(Content, new byte[16]).Length;
            Add(file[..^data], file[^data..]);
        }
        Add(Header([5, 0, 0]), []);
        return [.. rar];
    }

    [Fact]
    public void Damage_to_an_encrypted_list_of_files_is_never_a_success()
    {
        var two = Piece("two.txt", Content, Encrypt(Content, new byte[16]), Sum.Crc, false, true);
        var rar = WithEncryptedNames(File1(Sum.Crc, tweaked: false), two);
        AssertGood(Save(rar), files: 2);
        Directory.Delete(Path.Combine(_dir, "out"), recursive: true);

        for (int i = 8; i < rar.Length; i += 5)
        {
            var copy = (byte[])rar.Clone();
            copy[i] ^= 4;
            TestResult test;
            try { test = ArchiveService.Test(Save(copy), Password); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { continue; }   // an error message is no success either
            Assert.True(test.FilesOk == 2 || !test.AllGood, $"byte {i}: {test.FilesOk} files, and no word about the rest");
        }
    }
}
