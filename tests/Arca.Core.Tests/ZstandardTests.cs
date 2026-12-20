using System.Text;
using SharpCompress.Common;
using SharpCompress.Compressors.ZStandard;
using SharpCompress.Writers.Tar;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

/// <summary>Zstandard: .tar.zst and plain .zst, made by Arca and read back through the same safety checks as every other format.</summary>
public sealed class ZstandardTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-zst-" + Guid.NewGuid().ToString("N"));

    public ZstandardTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, true); } catch (IOException) { }
    }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_work, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string Out(string name = "out")
    {
        var dir = Path.Combine(_work, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A .tar.zst written by hand, with entry names exactly as given (including unsafe ones Arca would never write).</summary>
    private string HandMadeTarZst(string fileName, params (string Name, byte[] Content)[] entries)
    {
        var path = Path.Combine(_work, fileName);
        using var file = File.Create(path);
        using var zstd = new CompressionStream(file, 3, 0, leaveOpen: true);
        using (var tar = new TarWriter(zstd, new TarWriterOptions(CompressionType.None, finalizeArchiveOnClose: true) { LeaveStreamOpen = true }))
            foreach (var (name, content) in entries)
                tar.Write(name, new MemoryStream(content), DateTime.Now);
        return path;
    }

    private string HandMadeZst(string fileName, byte[] content)
    {
        var path = Path.Combine(_work, fileName);
        using var file = File.Create(path);
        using var zstd = new CompressionStream(file, 3, 0, leaveOpen: true);
        zstd.Write(content);
        return path;
    }

    [Theory]
    [InlineData(PackLevel.Fast)]
    [InlineData(PackLevel.Normal)]
    [InlineData(PackLevel.Maximum)]
    public void Tar_zst_round_trips_files_and_folders(PackLevel level)
    {
        var a = Write("src/a.txt", "alpha");
        var docs = Path.GetDirectoryName(Write("src/Docs/b.txt", "bravo"))!;
        Write("src/Docs/sub/c.txt", "charlie");
        var archive = Path.Combine(_work, "pack.tar.zst");

        var created = ArchiveWriter.Create(archive, new[] { a, docs }, new CreateOptions { Format = CreateFormat.TarZst, Level = level });
        Assert.Equal(3, created.FilesAdded);
        Assert.Equal(ArchiveFormat.Zstd, FormatDetector.DetectFile(archive));

        var listing = ArchiveService.List(archive);
        Assert.Equal(new[] { "Docs/b.txt", "Docs/sub/c.txt", "a.txt" }, listing.Entries.Where(e => !e.IsDirectory).Select(e => e.Path).OrderBy(p => p, StringComparer.Ordinal));
        Assert.True(ArchiveService.Test(archive).AllGood);

        var output = Out();
        var result = ArchiveService.Extract(archive, output, new ExtractOptions { SmartFolder = false });
        Assert.True(result.Completed);
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(output, "a.txt")));
        Assert.Equal("charlie", File.ReadAllText(Path.Combine(output, "Docs", "sub", "c.txt")));
    }

    [Fact]
    public void Plain_zst_holds_one_file_named_after_the_archive()
    {
        var notes = Write("src/notes.txt", string.Concat(Enumerable.Repeat("line of notes\n", 1000)));
        var name = ArchiveWriter.SuggestName(new[] { notes }, CreateFormat.Zst);
        Assert.Equal("notes.txt.zst", name);
        var archive = Path.Combine(_work, name);

        ArchiveWriter.Create(archive, new[] { notes }, new CreateOptions { Format = CreateFormat.Zst });

        var listing = ArchiveService.List(archive);
        var entry = Assert.Single(listing.Entries);
        Assert.Equal("notes.txt", entry.Path);
        Assert.Equal(new FileInfo(notes).Length, entry.Size);   // from the frame header
        Assert.True(ArchiveService.Test(archive).AllGood);

        var output = Out();
        var result = ArchiveService.Extract(archive, output, new ExtractOptions { SmartFolder = true });
        Assert.True(result.Completed);
        Assert.Equal(output, result.Destination);   // one file: no extra folder
        Assert.Equal(File.ReadAllText(notes), File.ReadAllText(Path.Combine(output, "notes.txt")));
    }

    [Fact]
    public void Plain_zst_refuses_several_files_or_a_folder_and_leaves_nothing_behind()
    {
        var a = Write("src/a.txt", "alpha");
        var b = Write("src/b.txt", "bravo");
        var archive = Path.Combine(_work, "two.zst");

        var several = Assert.Throws<ArgumentException>(() => ArchiveWriter.Create(archive, new[] { a, b }, new CreateOptions { Format = CreateFormat.Zst }));
        Assert.Contains("TAR.ZST", several.Message);
        Assert.Throws<ArgumentException>(() => ArchiveWriter.Create(archive, new[] { Path.GetDirectoryName(a)! }, new CreateOptions { Format = CreateFormat.Zst }));
        Assert.Empty(Directory.GetFiles(_work));
    }

    [Fact]
    public void Unsafe_names_in_a_tar_zst_are_skipped_and_nothing_escapes()
    {
        var archive = HandMadeTarZst("slip.tar.zst",
            ("ok.txt", "fine"u8.ToArray()),
            ("../evil.txt", "bad"u8.ToArray()),
            ("sub/../../evil2.txt", "bad"u8.ToArray()));
        var output = Out();

        Assert.Contains(ArchiveService.List(archive).Warnings, w => w.Kind == "unsafe-path");
        var result = ArchiveService.Extract(archive, output, new ExtractOptions { SmartFolder = false });

        Assert.Equal(1, result.FilesExtracted);
        Assert.Equal(2, result.Skipped.Count);
        Assert.False(File.Exists(Path.Combine(_work, "evil.txt")));
        Assert.Equal(new[] { "ok.txt" }, Directory.GetFiles(output, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public void A_zst_bomb_stops_on_the_ratio_limit_and_removes_the_partial_file()
    {
        var archive = HandMadeZst("zeros.bin.zst", new byte[2_000_000]);
        var output = Out();
        var limits = new SafetyLimits { MaxRatio = 10, MinBytesForRatioCheck = 100_000 };

        var result = ArchiveService.Extract(archive, output, new ExtractOptions { SmartFolder = false, Limits = limits });

        Assert.False(result.Completed);
        Assert.Contains("zip bomb", result.AbortReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(output, "zeros.bin")));
    }

    [Fact]
    public void A_tar_zst_stops_at_the_total_size_limit()
    {
        var archive = HandMadeTarZst("big.tar.zst", ("big.bin", new byte[100_000]));
        var output = Out();

        var result = ArchiveService.Extract(archive, output, new ExtractOptions { SmartFolder = false, Limits = new SafetyLimits { MaxTotalBytes = 1_000 } });

        Assert.False(result.Completed);
        Assert.False(File.Exists(Path.Combine(output, "big.bin")));
    }

    [Fact]
    public void A_zst_with_no_size_in_its_header_still_stops_at_the_size_limit()
    {
        // Streamed Zstandard records no size, so Arca can't know in advance: the bytes actually written are what count.
        var archive = HandMadeZst("liar.bin.zst", new byte[2_000_000]);
        Assert.Equal(0, Zstandard.DeclaredSize(new MemoryStream(File.ReadAllBytes(archive))));

        var output = Out();
        var result = ArchiveService.Extract(archive, output, new ExtractOptions { SmartFolder = false, Limits = new SafetyLimits { MaxTotalBytes = 10_000 } });
        Assert.False(result.Completed);
        Assert.False(File.Exists(Path.Combine(output, "liar.bin")));
    }

    [Fact]
    public void A_damaged_zst_is_reported_by_test_not_crashed_on()
    {
        var random = new Random(1);
        var words = new[] { "archive", "folder", "zip", "file", "photo", "notes", "backup", "Arca" };
        var text = string.Join(" ", Enumerable.Range(0, 20_000).Select(_ => words[random.Next(words.Length)]));
        var archive = HandMadeZst("damaged.txt.zst", Encoding.UTF8.GetBytes(text));
        var bytes = File.ReadAllBytes(archive);
        for (int i = bytes.Length / 2; i < bytes.Length / 2 + 40; i++) bytes[i] ^= 0x5A;
        File.WriteAllBytes(archive, bytes);

        var result = ArchiveService.Test(archive);

        Assert.False(result.AllGood);
        Assert.Single(result.Failed);
    }

    [Fact]
    public void Zst_archives_cannot_be_changed_in_place()
    {
        var archive = HandMadeTarZst("x.tar.zst", ("a.txt", "a"u8.ToArray()));
        Assert.Contains(".tar.zst", ArchiveEditor.WhyNotEditable(ArchiveService.List(archive)));
    }

    [Fact]
    public void Zst_files_are_offered_in_open_with()
    {
        Assert.Contains(".zst", FileAssociations.Extensions);
        Assert.Contains(".tzst", FileAssociations.Extensions);
    }

    [Theory]
    [InlineData(new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 0x20, 0x05 }, 5)]                         // single segment, 1-byte size
    [InlineData(new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 0x60, 0x00, 0x01 }, 256 + 256)]            // single segment, 2-byte size (+256)
    [InlineData(new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x58 }, 0)]                          // no size recorded
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00, 0x00 }, 0)]                          // not Zstandard
    public void Declared_size_is_read_from_the_frame_header(byte[] header, long expected)
    {
        Assert.Equal(expected, Zstandard.DeclaredSize(new MemoryStream(header)));
    }
}
