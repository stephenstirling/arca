using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class ArchiveVolumeWriterTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-volume-writer-" + Guid.NewGuid().ToString("N"));

    public ArchiveVolumeWriterTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, true); } catch (IOException) { }
    }

    [Fact]
    public void Splits_a_file_into_ordered_parts_that_reassemble_exactly()
    {
        var source = Path.Combine(_work, "source.tmp");
        var target = Path.Combine(_work, "backup.7z");
        var bytes = new byte[2 * 1024 * 1024 + 123];
        new Random(42).NextBytes(bytes);
        File.WriteAllBytes(source, bytes);

        var first = ArchiveVolumeWriter.Split(source, target, 1024 * 1024, CancellationToken.None);

        Assert.Equal(target + ".001", first);
        var set = Volumes.Find(first);
        Assert.Equal(VolumeKind.Split, set.Kind);
        Assert.Equal(3, set.Parts.Count);
        Assert.All(set.Parts.Take(2), p => Assert.Equal(1024 * 1024, new FileInfo(p).Length));
        Assert.Equal(123, new FileInfo(set.Parts[2]).Length);
        using var joined = new ConcatenatedStream(set.Parts);
        using var actual = new MemoryStream();
        joined.CopyTo(actual);
        Assert.Equal(bytes, actual.ToArray());
    }

    [Fact]
    public void A_file_smaller_than_the_limit_keeps_the_normal_archive_name()
    {
        var source = Path.Combine(_work, "source.tmp");
        var target = Path.Combine(_work, "backup.7z");
        File.WriteAllBytes(source, new byte[100]);

        var result = ArchiveVolumeWriter.Split(source, target, 1024 * 1024, CancellationToken.None);

        Assert.Equal(target, result);
        Assert.True(File.Exists(target));
        Assert.False(File.Exists(target + ".001"));
    }

    [Fact]
    public void A_collision_does_not_replace_existing_parts_or_leave_new_ones()
    {
        var source = Path.Combine(_work, "source.tmp");
        var target = Path.Combine(_work, "backup.7z");
        File.WriteAllBytes(source, new byte[1024 * 1024 + 1]);
        File.WriteAllText(target + ".002", "keep");

        Assert.Throws<IOException>(() => ArchiveVolumeWriter.Split(source, target, 1024 * 1024, CancellationToken.None));

        Assert.Equal("keep", File.ReadAllText(target + ".002"));
        Assert.False(File.Exists(target + ".001"));
    }

    [Fact]
    public void Cancellation_leaves_no_volume_files()
    {
        var source = Path.Combine(_work, "source.tmp");
        var target = Path.Combine(_work, "backup.7z");
        File.WriteAllBytes(source, new byte[1024 * 1024 + 1]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => ArchiveVolumeWriter.Split(source, target, 1024 * 1024, cts.Token));

        Assert.Empty(Directory.EnumerateFiles(_work, "backup.7z.*"));
    }
}
