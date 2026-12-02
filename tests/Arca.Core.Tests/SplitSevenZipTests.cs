using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class SplitSevenZipTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-split-7z-" + Guid.NewGuid().ToString("N"));

    public SplitSevenZipTests() => Directory.CreateDirectory(_work);
    public void Dispose() { try { Directory.Delete(_work, true); } catch (IOException) { } }

    [Fact]
    public void Creates_and_extracts_native_split_7z_volumes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var source = Path.Combine(_work, "large.bin");
        var bytes = new byte[3 * 1024 * 1024 + 37];
        new Random(73).NextBytes(bytes);
        File.WriteAllBytes(source, bytes);
        var archive = Path.Combine(_work, "large.7z");

        var result = ArchiveWriter.Create(archive, new[] { source }, new CreateOptions
        {
            Format = CreateFormat.SevenZip,
            Level = PackLevel.Store,
            VolumeSizeBytes = 1024 * 1024,
        });

        Assert.Equal(archive + ".001", result.ArchivePath);
        var listing = ArchiveService.List(result.ArchivePath);
        Assert.Equal(4, listing.Parts.Count);
        Assert.Equal(1, listing.FileCount);
        var destination = Path.Combine(_work, "out");
        var extracted = ArchiveService.Extract(listing.Parts[^1], destination, new ExtractOptions { SmartFolder = false });
        Assert.True(extracted.Completed);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(destination, "large.bin")));
        Assert.True(ArchiveService.Test(result.ArchivePath).AllGood);
        Assert.False(File.Exists(archive));
    }
}
