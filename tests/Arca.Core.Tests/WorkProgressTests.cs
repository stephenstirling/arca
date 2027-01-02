using System.IO.Compression;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class WorkProgressTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-tests-" + Guid.NewGuid().ToString("N"));

    public WorkProgressTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, true); } catch (IOException) { }
    }

    private sealed class Sync(Action<ExtractProgress> report) : IProgress<ExtractProgress>
    {
        public void Report(ExtractProgress value) => report(value);
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void Percent_moves_with_files_that_have_hardly_any_bytes_and_ends_at_100()
    {
        var work = new WorkProgress(totalBytes: 10, totalFiles: 20_000);
        work.Update(new ExtractProgress("a", 10_000, 5), S(1));
        Assert.Equal(50, work.Percent);
        work.Update(new ExtractProgress("b", 19_999, 10), S(2));
        Assert.Equal(99, work.Percent);
        work.Update(new ExtractProgress("c", 20_000, 10), S(2));
        Assert.Equal(100, work.Percent);
    }

    [Fact]
    public void Percent_never_goes_back_or_past_100_and_is_absent_without_a_total()
    {
        var work = new WorkProgress(100, 0);
        work.Update(new ExtractProgress("a", 0, 60), S(1));
        work.Update(new ExtractProgress("a", 0, 40), S(2));
        Assert.Equal(60, work.Percent);
        work.Update(new ExtractProgress("a", 0, 5000), S(3));   // an archive that lied about its sizes
        Assert.Equal(100, work.Percent);

        var unknown = new WorkProgress(0, 0);
        unknown.Update(new ExtractProgress("a", 3, 60), S(1));
        Assert.Null(unknown.Percent);
    }

    [Fact]
    public void A_job_that_learns_its_total_later_uses_it()
    {
        var work = new WorkProgress(0, 0);
        work.Update(new ExtractProgress("a", 0, 25, TotalBytes: 100), S(1));
        Assert.Equal(25, work.Percent);
    }

    [Fact]
    public void Time_left_waits_until_the_speed_has_settled()
    {
        var work = new WorkProgress(1000, 0);
        for (int s = 0; s <= 10; s++)
        {
            work.Update(new ExtractProgress("a", 0, 10 * (s + 1)), S(20 + s));   // 20 seconds to get to the first file don't count
            if (s < 3) Assert.Null(work.TimeLeft);
        }
        Assert.InRange(work.TimeLeft!.Value.TotalSeconds, 80, 100);

        work.Update(new ExtractProgress("a", 0, 900), S(31));   // suddenly much faster: no promise
        Assert.Null(work.TimeLeft);
    }

    [Fact]
    public void Two_stages_share_one_bar()
    {
        var work = new WorkProgress(100, 0, stages: 2);
        work.Update(new ExtractProgress("a", 0, 100), S(5));
        Assert.Equal(50, work.Percent);
        work.NextStage(S(5));
        work.Set(0.5, S(6));
        Assert.Equal(75, work.Percent);
        work.Set(1, S(7));
        Assert.Equal(100, work.Percent);
        Assert.Null(work.TimeLeft);
    }

    [Theory]
    [InlineData(3, "A few seconds left")]
    [InlineData(31, "About 35 seconds left")]
    [InlineData(58, "About 1 minute left")]
    [InlineData(61, "About 2 minutes left")]
    [InlineData(3600, "About 1 hour left")]
    [InlineData(8400, "About 2 hours 20 minutes left")]
    public void Time_left_in_words(double seconds, string text) => Assert.Equal(text, WorkProgress.Describe(S(seconds)));

    [Fact]
    public void Space_is_checked_for_both_copies_on_one_drive_and_for_each_on_two()
    {
        const long GB = 1L << 30;
        long? Free(string folder) => folder.StartsWith('C') ? 8 * GB : folder.StartsWith('D') ? 3 * GB : null;

        Assert.Null(DiskSpace.Problem(5 * GB, @"C:\Drop", null, Free));
        Assert.Contains("two copies", DiskSpace.Problem(5 * GB, @"C:\Drop", @"C:\Temp", Free));
        Assert.Contains("D:", DiskSpace.Problem(5 * GB, @"D:\Drop", @"C:\Temp", Free));
        Assert.Null(DiskSpace.Problem(2 * GB, @"D:\Drop", @"C:\Temp", Free));
        Assert.Null(DiskSpace.Problem(5 * GB, null, @"C:\Temp", Free));
        Assert.Null(DiskSpace.Problem(5 * GB, @"E:\Unknown", null, Free));
        Assert.True(DiskSpace.Free(_work) > 0);
    }

    [Fact]
    public void A_big_file_reports_progress_from_inside_and_can_be_cancelled_there()
    {
        var zip = Path.Combine(_work, "big.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var s = archive.CreateEntry("big.bin", CompressionLevel.NoCompression).Open())
            for (int i = 0; i < 300; i++) s.Write(new byte[1 << 20]);

        var inside = new List<ExtractProgress>();
        using var cancel = new CancellationTokenSource();
        var target = Path.Combine(_work, "out");
        Assert.ThrowsAny<OperationCanceledException>(() => ArchiveService.Extract(zip, target, null,
            new Sync(p => { inside.Add(p); cancel.Cancel(); }), cancel.Token));

        var first = Assert.Single(inside);
        Assert.Equal(0, first.FilesExtracted);
        Assert.InRange(first.BytesWritten, 1, (300L << 20) - 1);
        Assert.Empty(Directory.GetFileSystemEntries(target));   // no half-written file, under any name
    }

    [Theory]
    [InlineData(CreateFormat.Zip)]
    [InlineData(CreateFormat.Tar)]
    [InlineData(CreateFormat.Zst)]
    public void Packing_a_big_file_reports_progress_from_inside_and_can_be_cancelled_there(CreateFormat format)
    {
        var big = Path.Combine(_work, "big.bin");
        using (var f = File.Create(big)) f.SetLength(600L << 20);
        using var cancel = new CancellationTokenSource();
        ExtractProgress? seen = null;
        var target = Path.Combine(_work, "packed" + ArchiveWriter.Extension(format));

        Assert.ThrowsAny<OperationCanceledException>(() => ArchiveWriter.Create(target, [big], new CreateOptions { Format = format },
            new Sync(p => { seen ??= p; cancel.Cancel(); }), cancel.Token));

        Assert.Equal(600L << 20, seen!.TotalBytes);
        Assert.InRange(seen.BytesWritten, 1, seen.TotalBytes);
        Assert.Equal([big], Directory.GetFiles(_work));
    }

    [Fact]
    public void Picking_every_one_of_20000_files_is_quick_and_reports_renames()
    {
        var zip = Path.Combine(_work, "many.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            for (int i = 0; i < 20_000; i++)
                using (var s = archive.CreateEntry($"photos/{i:D5}.txt", CompressionLevel.NoCompression).Open()) s.WriteByte((byte)i);
        var all = Enumerable.Range(0, 20_000).Select(i => $"photos/{i:D5}.txt").ToList();

        var selection = EntrySelection.From(all)!;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.All(all, p => Assert.True(selection.Contains(p)));
        Assert.True(clock.ElapsedMilliseconds < 2000, $"took {clock.ElapsedMilliseconds} ms");   // one by one: 400 million comparisons

        var options = new ExtractOptions { Only = all.Take(50).ToList(), StripPrefix = "photos" };
        var target = Path.Combine(_work, "out");
        Assert.Equal(0, ArchiveService.Extract(zip, target, options).Renamed);
        var again = ArchiveService.Extract(zip, target, options);
        Assert.Equal(50, again.FilesExtracted);
        Assert.Equal(50, again.Renamed);
        Assert.Equal(100, Directory.GetFiles(target).Length);
    }

    [Fact]
    public void Selection_takes_folders_whole_ignores_case_and_keeps_lookalikes_out()
    {
        var selection = EntrySelection.From(["Photos", "a/b.txt"])!;
        Assert.True(selection.Contains("photos/2024/x.jpg"));
        Assert.True(selection.Contains("A/B.txt"));
        Assert.False(selection.Contains("photos2/x.jpg"));
        Assert.False(selection.Contains("a"));
        Assert.True(EntrySelection.From([""])!.Contains("anything"));
        Assert.Null(EntrySelection.From(null));
    }

    [Fact]
    public void Opening_a_picture_says_it_is_a_picture()
    {
        var photo = Path.Combine(_work, "holiday.jpg");
        File.WriteAllBytes(photo, [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        Assert.Contains("picture, not an archive", Assert.Throws<NotSupportedException>(() => ArchiveService.List(photo)).Message);
    }
}
