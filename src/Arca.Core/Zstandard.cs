using SharpCompress.Common;
using SharpCompress.Common.Options;
using SharpCompress.Compressors.ZStandard;

namespace Arca.Core;

/// <summary>
/// Zstandard (.zst). A .tar.zst is read by SharpCompress's TAR reader like a .tar.gz. A plain .zst holds one
/// compressed file and no name, which SharpCompress's readers don't handle: Arca shows it as one entry named after
/// the archive ("notes.txt.zst" holds "notes.txt"), the way a plain .gz is shown. Writing uses the same library's
/// compressor. Like everything else, what comes out is counted as it is written, so the size and ratio limits apply.
/// </summary>
public static class Zstandard
{
    /// <summary>Zstandard's own levels for Arca's four: 1 is fastest, 19 the highest that stays reasonable on memory.</summary>
    public static int Level(PackLevel level) => level switch
    {
        PackLevel.Store or PackLevel.Fast => 1,
        PackLevel.Maximum => 19,
        _ => 3,   // zstd's own default
    };

    /// <summary>Decompresses <paramref name="compressed"/>; disposing the result closes it.</summary>
    public static Stream Decompress(Stream compressed) =>
        new DecompressionStream(compressed, bufferSize: 0, checkEndOfStream: true, leaveOpen: false);

    /// <summary>
    /// Compresses into <paramref name="output"/>; dispose the result to finish the file. Leaves the output open.
    /// A known <paramref name="size"/> is recorded in the header, so Arca and other tools can show it before unpacking.
    /// </summary>
    public static Stream Compress(Stream output, PackLevel level, long? size = null)
    {
        var stream = new CompressionStream(output, Level(level), bufferSize: 0, leaveOpen: true);
        if (size is >= 0) stream.SetPledgedSrcSize((ulong)size.Value);
        return stream;
    }

    /// <summary>Whether the decompressed data is a TAR ("ustar" at byte 257, or a name ending .tar.zst / .tzst for very old TARs).</summary>
    public static bool HoldsTar(Func<Stream> openCompressed, string fileName)
    {
        if (fileName.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".tzst", StringComparison.OrdinalIgnoreCase))
            return true;
        var head = new byte[262];
        int total = 0;
        try
        {
            using var data = Decompress(openCompressed());
            while (total < head.Length)
            {
                int n = data.Read(head, total, head.Length - total);
                if (n <= 0) break;
                total += n;
            }
        }
        catch (Exception ex) when (ex is ZstdException or InvalidDataException or EndOfStreamException)
        {
            // Damaged from the start: treat it as one file, so Test and Extract report the damage for that file.
            return false;
        }
        return total == head.Length && head[257] == 'u' && head[258] == 's' && head[259] == 't' && head[260] == 'a' && head[261] == 'r';
    }

    /// <summary>
    /// The size the frame header says the content has, or 0 when it doesn't say. Only shown and used for the early
    /// warning: extraction counts the bytes actually written, never this.
    /// </summary>
    public static long DeclaredSize(Stream compressed)
    {
        Span<byte> header = stackalloc byte[18];
        int total = 0;
        while (total < header.Length)
        {
            int n = compressed.Read(header[total..]);
            if (n <= 0) break;
            total += n;
        }
        if (total < 6 || header[0] != 0x28 || header[1] != 0xB5 || header[2] != 0x2F || header[3] != 0xFD) return 0;

        byte descriptor = header[4];
        int sizeFlag = descriptor >> 6;
        bool singleSegment = (descriptor & 0x20) != 0;
        int dictionaryBytes = (descriptor & 0x03) switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 };
        int sizeBytes = sizeFlag switch { 0 => singleSegment ? 1 : 0, 1 => 2, 2 => 4, _ => 8 };
        if (sizeBytes == 0) return 0;

        int at = 5 + (singleSegment ? 0 : 1) + dictionaryBytes;
        if (at + sizeBytes > total) return 0;
        ulong size = 0;
        for (int i = sizeBytes - 1; i >= 0; i--) size = (size << 8) | header[at + i];
        if (sizeBytes == 2) size += 256;
        return size > long.MaxValue ? 0 : (long)size;
    }

    /// <summary>The one file inside a plain .zst, .gz, .bz2 or .xz.</summary>
    internal sealed class SingleFileEntry(string key, long size, DateTime? modified, CompressionType compression = CompressionType.ZStandard) : IEntry
    {
        public CompressionType CompressionType => compression;
        public DateTime? ArchivedTime => null;
        public long CompressedSize => 0;
        public uint? Crc => null;   // these formats check their own checksum while decompressing
        public DateTime? CreatedTime => null;
        public string Key => key;
        public string? LinkTarget => null;
        public bool IsDirectory => false;
        public bool IsEncrypted => false;
        public bool IsSplitAfter => false;
        public bool IsSolid => false;
        public int VolumeIndexFirst => 0;
        public int VolumeIndexLast => 0;
        public DateTime? LastAccessedTime => null;
        public DateTime? LastModifiedTime => modified;
        public long Size => size;
        public int? Attrib => null;
        public IReaderOptions Options => new SharpCompress.Readers.ReaderOptions();
    }
}
