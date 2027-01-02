using System.IO.Compression;
using System.Text;
using Arca.Core;
using SharpCompress.Common;
using SharpCompress.Compressors.BZip2;
using Xunit;

namespace Arca.Core.Tests;

/// <summary>Damage is reported while extracting, not only by Test; and .gz, .bz2 and .xz files that hold one file, not a TAR.</summary>
public sealed class DamageAndSingleFileTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-damage-" + Guid.NewGuid().ToString("N"));

    public DamageAndSingleFileTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, true); } catch (IOException) { }
    }

    private string Save(string name, byte[] bytes)
    {
        var path = Path.Combine(_work, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private ExtractResult Extract(string archive) => ArchiveService.Extract(archive, Path.Combine(_work, "out"), new ExtractOptions { SmartFolder = false });

    private static byte[] Gzip(byte[] content)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal)) gzip.Write(content);
        return packed.ToArray();
    }

    private static byte[] Bzip2(byte[] content)
    {
        using var packed = new MemoryStream();
        using (var bzip2 = BZip2Stream.Create(packed, SharpCompress.Compressors.CompressionMode.Compress, false, true, false)) bzip2.Write(content);
        return packed.ToArray();
    }

    // "hello from an xz file\n" made with the xz tool's format; .NET and SharpCompress can only read xz.
    private static readonly byte[] Xz = Convert.FromHexString("fd377a585a000004e6d6b4460200210116000000742fe5a301001568656c6c6f2066726f6d20616e20787a2066696c650a000000e7affa191d632d3600012e16560955df1fb6f37d010000000004595a");

    [Fact]
    public void Extracting_a_damaged_zip_reports_the_file_and_does_not_keep_it()
    {
        using var packed = new MemoryStream();
        using (var zip = new ZipArchive(packed, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in new[] { "good.txt", "bad.txt" })
            {
                using var s = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                s.Write(Encoding.ASCII.GetBytes("contents of " + name));
            }
        var bytes = packed.ToArray();
        bytes[Encoding.ASCII.GetString(bytes).IndexOf("contents of bad", StringComparison.Ordinal)] ^= 1;

        var result = Extract(Save("a.zip", bytes));

        Assert.Equal(1, result.FilesExtracted);
        Assert.Contains("damaged", Assert.Single(result.Skipped).Reason);
        Assert.Equal(new[] { "good.txt" }, Directory.GetFiles(Path.Combine(_work, "out")).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("gz")]
    [InlineData("bz2")]
    [InlineData("xz")]
    public void A_single_compressed_file_opens_under_the_archives_name(string kind)
    {
        var content = Encoding.ASCII.GetBytes("hello from an xz file\n");
        var archive = Save("notes.txt." + kind, kind switch { "gz" => Gzip(content), "bz2" => Bzip2(content), _ => Xz });

        Assert.Equal("notes.txt", Assert.Single(ArchiveService.List(archive).Entries).Path);
        Assert.True(ArchiveService.Test(archive).AllGood);
        Assert.Equal(1, Extract(archive).FilesExtracted);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_work, "out", "notes.txt")));
    }

    [Theory]
    [InlineData("gz")]
    [InlineData("bz2")]
    [InlineData("xz")]
    public void Several_compressed_streams_end_to_end_are_all_read(string kind)
    {
        var content = Encoding.ASCII.GetBytes("hello from an xz file\n");
        var one = kind switch { "gz" => Gzip(content), "bz2" => Bzip2(content), _ => Xz };
        Extract(Save("notes.txt." + kind, [.. one, .. one]));
        Assert.Equal(content.Length * 2, new FileInfo(Path.Combine(_work, "out", "notes.txt")).Length);
    }

    [Fact]
    public void A_disk_image_that_starts_with_zeros_is_not_an_empty_tar()
    {
        var image = new byte[20000];
        "data"u8.CopyTo(image.AsSpan(9000));
        Assert.Equal(1, Extract(Save("disk.img.gz", Gzip(image))).FilesExtracted);
        Assert.Equal(image, File.ReadAllBytes(Path.Combine(_work, "out", "disk.img")));
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.98)]
    public void A_tar_gz_that_is_cut_short_is_not_called_good(double kept)
    {
        var random = new byte[200_000];
        new Random(1).NextBytes(random);
        var source = Save("random.bin", random);
        var archive = Path.Combine(_work, "a.tar.gz");
        ArchiveWriter.Create(archive, [source], new CreateOptions { Format = CreateFormat.TarGz });
        Assert.True(ArchiveService.Test(archive).AllGood);

        var bytes = File.ReadAllBytes(archive);
        var cut = Save("cut.tar.gz", bytes[..(int)(bytes.Length * kept)]);

        bool noticed;
        try { noticed = !ArchiveService.Test(cut).AllGood; }
        catch (Exception ex) when (ex is InvalidDataException or IOException or SharpCompressException) { noticed = true; }
        Assert.True(noticed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    [InlineData(300_000)]
    public void A_gz_is_only_good_when_it_is_complete(int size)
    {
        var content = new byte[size];
        new Random(2).NextBytes(content);
        var packed = Gzip(content);

        Assert.True(ArchiveService.Test(Save("a.bin.gz", packed)).AllGood);
        Assert.True(ArchiveService.Test(Save("padded.bin.gz", [.. packed, .. new byte[1000]])).AllGood);
        foreach (int missing in new[] { 1, 4, 8, 9, packed.Length / 2 })
            Assert.False(ArchiveService.Test(Save("cut.bin.gz", packed[..^missing])).AllGood, $"{missing} bytes missing");
    }

    [Fact]
    public void A_file_that_asks_for_gigabytes_of_memory_is_damage_not_a_crash()
    {
        // From GHSA-r86r-wrmg-gq6q: 24 bytes that ask SharpCompress for 2 GB.
        var archive = Save("a.xz", Convert.FromHexString("fd377a585a0000016922de36020021ffffffff07c6934e4c"));
        var error = Record.Exception(() => Assert.False(ArchiveService.Test(archive).AllGood));
        Assert.True(error is null or InvalidDataException, error?.ToString());
    }

    [Fact]
    public void A_tar_zst_with_a_wrong_checksum_is_not_called_good()
    {
        var archive = Path.Combine(_work, "a.tar.zst");
        ArchiveWriter.Create(archive, [Save("a.txt", new byte[100])], new CreateOptions { Format = CreateFormat.TarZst });
        Assert.True(ArchiveService.Test(archive).AllGood);
        File.WriteAllBytes(archive, File.ReadAllBytes(archive)[..^1]);
        Assert.NotNull(Record.Exception(() => ArchiveService.Test(archive)));
    }

    /// <summary>A solid 7z with a folder and four files, two to a block, made by the bundled 7-Zip.</summary>
    private byte[] TwoBlocks()
    {
        var source = Directory.CreateDirectory(Path.Combine(_work, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "in"));
        for (int i = 1; i <= 4; i++) File.WriteAllText(Path.Combine(source, "in", $"{i}.txt"), $"file {i} " + new string((char)('a' + i), 500));
        var archive = Path.Combine(_work, "made.7z");
        SevenZipCli.Execute(SevenZipCli.DefaultPath, source, ["a", archive, "in", "-ms=2f", "-m0=lzma2"], null, default);
        return File.ReadAllBytes(archive);
    }

    [Fact]
    public void After_a_damaged_block_in_a_solid_7z_the_rest_is_extracted_and_nothing_goes_unreported()
    {
        if (!OperatingSystem.IsWindows()) return;   // needs the bundled 7za.exe
        var bytes = TwoBlocks();
        bytes[32] = 0x03;   // the first byte of the first block; no LZMA2 data can start like this
        var archive = Save("bad.7z", bytes);
        Assert.True(ArchiveService.List(archive).IsSolid);

        var result = Extract(archive);
        Assert.Null(result.AbortReason);
        Assert.Equal(["in/1.txt", "in/2.txt"], result.Skipped.Select(s => s.Path.Replace('\\', '/')));
        Assert.Equal(["3.txt", "4.txt"], Directory.GetFiles(Path.Combine(_work, "out", "in")).Select(Path.GetFileName).Order());
        Assert.Equal(2, ArchiveService.Test(archive).FilesOk);

        var one = ArchiveService.Extract(archive, Path.Combine(_work, "one"), new ExtractOptions { Only = ["in/4.txt"] });
        Assert.Equal(1, one.FilesExtracted);
        Assert.Empty(one.Skipped);
    }

    [Fact]
    public void A_single_file_bomb_still_stops_at_the_limits()
    {
        var archive = Save("zeros.bin.gz", Gzip(new byte[3_000_000]));
        var limits = new SafetyLimits { MinBytesForRatioCheck = 1_000_000, MaxRatio = 100 };
        var result = ArchiveService.Extract(archive, Path.Combine(_work, "out"), new ExtractOptions { Limits = limits });
        Assert.NotNull(result.AbortReason);
        Assert.Empty(Directory.GetFiles(Path.Combine(_work, "out")));
    }
}
