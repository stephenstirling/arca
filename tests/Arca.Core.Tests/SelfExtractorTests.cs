using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class SelfExtractorTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-sfx-" + Guid.NewGuid().ToString("N"));
    private readonly string _module;

    public SelfExtractorTests()
    {
        Directory.CreateDirectory(_work);
        // Stands in for 7z.sfx: only its bytes matter, since Arca never runs it.
        _module = Path.Combine(_work, "fake.sfx");
        File.WriteAllBytes(_module, "MZ pretend extractor"u8.ToArray());
    }

    public void Dispose() { try { Directory.Delete(_work, true); } catch (IOException) { } }

    [Fact]
    public void TheExeIsTheExtractorFollowedByTheArchive()
    {
        var archive = Path.Combine(_work, "a.7z");
        File.WriteAllBytes(archive, new byte[] { 1, 2, 3, 4 });
        var exe = Path.Combine(_work, "a.exe");

        SelfExtractor.Build(_module, archive, exe);

        Assert.Equal(File.ReadAllBytes(_module).Concat(new byte[] { 1, 2, 3, 4 }).ToArray(), File.ReadAllBytes(exe));
        Assert.Throws<IOException>(() => SelfExtractor.Build(_module, archive, exe)); // never overwrites
    }

    [Fact]
    public void OnlyASingle7zWithAnExeNameAndTheExtractorPresentCanBeMade()
    {
        var ok = new CreateOptions { Format = CreateFormat.SevenZip, SelfExtracting = true, SfxModulePath = _module };
        Assert.Null(SelfExtractor.WhyNot(ok, @"C:\out\photos.exe"));
        Assert.NotNull(SelfExtractor.WhyNot(ok with { Format = CreateFormat.Zip }, @"C:\out\photos.exe"));
        Assert.NotNull(SelfExtractor.WhyNot(ok with { VolumeSizeBytes = 10 * 1024 * 1024 }, @"C:\out\photos.exe"));
        Assert.NotNull(SelfExtractor.WhyNot(ok, @"C:\out\photos.7z"));
        Assert.NotNull(SelfExtractor.WhyNot(ok with { SfxModulePath = Path.Combine(_work, "missing.sfx") }, @"C:\out\photos.exe"));
    }

    [Fact]
    public void RefusedSettingsLeaveNothingBehind()
    {
        var source = Path.Combine(_work, "notes.txt");
        File.WriteAllText(source, "hello");
        var target = Path.Combine(_work, "out", "notes.exe");

        Assert.Throws<ArgumentException>(() => ArchiveWriter.Create(target, new[] { source },
            new CreateOptions { Format = CreateFormat.Zip, SelfExtracting = true, SfxModulePath = _module }));
        Assert.False(Directory.Exists(Path.Combine(_work, "out")));
    }

    [Fact]
    public void CreatesAnExeWhoseArchivePartOpensAsA7z()
    {
        if (!OperatingSystem.IsWindows()) return;   // needs the bundled 7za.exe
        var folder = Path.Combine(_work, "photos");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "first");
        File.WriteAllText(Path.Combine(folder, "b.txt"), "second");
        var target = Path.Combine(_work, "photos.exe");

        var result = ArchiveWriter.Create(target, new[] { folder },
            new CreateOptions { Format = CreateFormat.SevenZip, SelfExtracting = true, SfxModulePath = _module });

        Assert.Equal(target, result.ArchivePath);
        Assert.Equal(2, result.FilesAdded);
        var bytes = File.ReadAllBytes(target);
        var moduleLength = new FileInfo(_module).Length;
        Assert.Equal(File.ReadAllBytes(_module), bytes[..(int)moduleLength]);

        var tail = Path.Combine(_work, "tail.7z");
        File.WriteAllBytes(tail, bytes[(int)moduleLength..]);
        var listing = ArchiveService.List(tail);
        Assert.Equal(ArchiveFormat.SevenZip, listing.Format);
        Assert.Equal(2, listing.FileCount);
        Assert.Empty(Directory.GetFiles(_work, "*.arca-tmp*"));
    }
}
