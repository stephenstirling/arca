using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

/// <summary>Links are reported instead of coming out empty or wrong, and a run that stops part-way says so in plain words.</summary>
public sealed class LinksAndMessagesTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-links-" + Guid.NewGuid().ToString("N"));

    public LinksAndMessagesTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private string Save(string name, byte[] bytes)
    {
        var path = Path.Combine(_work, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private ExtractResult Extract(string archive) =>
        ArchiveService.Extract(archive, Path.Combine(_work, "out"), new ExtractOptions { SmartFolder = false });

    private static byte[] TarWithLinks()
    {
        using var data = new MemoryStream();
        using (var tar = new TarWriter(data, TarEntryFormat.Ustar, leaveOpen: true))
        {
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "real.txt") { DataStream = new MemoryStream("real contents"u8.ToArray()) });
            tar.WriteEntry(new UstarTarEntry(TarEntryType.HardLink, "hard.txt") { LinkName = "real.txt" });
            tar.WriteEntry(new UstarTarEntry(TarEntryType.SymbolicLink, "soft.txt") { LinkName = "real.txt" });
            tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "after.txt") { DataStream = new MemoryStream("after"u8.ToArray()) });
        }
        return data.ToArray();
    }

    private static byte[] Gzip(byte[] bytes)
    {
        using var data = new MemoryStream();
        using (var gzip = new GZipStream(data, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(bytes);
        return data.ToArray();
    }

    [Theory]
    [InlineData("a.tar")]
    [InlineData("a.tar.gz")]
    public void Links_in_a_tar_are_reported_not_written_as_empty_files(string name)
    {
        var archive = Save(name, name.EndsWith("gz") ? Gzip(TarWithLinks()) : TarWithLinks());

        var result = Extract(archive);
        Assert.Equal(2, result.FilesExtracted);
        Assert.Equal(["hard.txt", "soft.txt"], result.Skipped.Select(s => s.Path));
        Assert.All(result.Skipped, s => Assert.Contains("link to real.txt", s.Reason));
        Assert.Equal(["after.txt", "real.txt"], Directory.GetFiles(result.Destination).Select(Path.GetFileName).Order());

        var test = ArchiveService.Test(archive);
        Assert.Equal((2, 2), (test.FilesOk, test.Skipped.Count));
    }

    [Fact]
    public void A_link_that_gives_a_size_is_not_filled_with_other_bytes()
    {
        var tar = TarWithLinks();
        const int header = 1024;   // the hard link's, after real.txt's header and data
        Encoding.ASCII.GetBytes("00000000015\0").CopyTo(tar, header + 124);
        "        "u8.CopyTo(tar.AsSpan(header + 148));
        int sum = tar.AsSpan(header, 512).ToArray().Sum(b => b);
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tar, header + 148);

        var result = Extract(Save("a.tar", tar));
        Assert.False(File.Exists(Path.Combine(result.Destination, "hard.txt")));
        Assert.Contains("may be missing", Assert.Single(result.Skipped, s => s.Path == "hard.txt").Reason);
    }

    [Fact]
    public void A_unix_link_in_a_zip_is_reported()
    {
        var archive = Path.Combine(_work, "a.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            foreach (var (name, mode) in new[] { ("soft.txt", 0xA1FF), ("real.txt", 0x81A4) })
            {
                var entry = zip.CreateEntry(name);
                entry.ExternalAttributes = mode << 16;
                using var writer = new StreamWriter(entry.Open());
                writer.Write("real.txt");
            }
        }
        var result = Extract(archive);
        Assert.Equal(1, result.FilesExtracted);
        Assert.Contains("link", Assert.Single(result.Skipped).Reason);
        Assert.False(File.Exists(Path.Combine(result.Destination, "soft.txt")));
    }

    [Fact]
    public void Stopping_part_way_says_what_came_out_in_plain_words()
    {
        var tar = TarWithLinks();
        tar.AsSpan(2048, 512).Fill((byte)'x');   // after.txt's header
        var result = Extract(Save("a.tar.gz", Gzip(tar)));
        Assert.Equal(1, result.FilesExtracted);
        Assert.False(result.Completed);
        Assert.Contains("damaged", result.AbortReason);
        Assert.Equal("real contents", File.ReadAllText(Path.Combine(result.Destination, "real.txt")));
    }
}
