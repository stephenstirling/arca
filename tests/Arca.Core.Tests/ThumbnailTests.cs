using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

/// <summary>Loading thumbnails in the background, with the stand-in helper, so they only do anything on Windows. "g…" is a good picture to it, "d…" a damaged one.</summary>
public sealed class ThumbnailTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("arca-thumbs-").FullName;
    private readonly PictureDecoder _decoder = new(Path.Combine(AppContext.BaseDirectory, "Arca.FakePictureHelper.exe"));
    private readonly ConcurrentQueue<string> _made = new();
    private readonly List<ThumbnailLoader> _loaders = [];

    public void Dispose()
    {
        foreach (var loader in _loaders) loader.PauseAsync().Wait(5000);
        _decoder.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private ThumbnailLoader Loader(long memory = 1_000_000, PictureDecoder? decoder = null)
    {
        var loader = new ThumbnailLoader(() => decoder ?? _decoder) { MaxMemory = memory, KeepOpen = TimeSpan.FromMilliseconds(300), RetryAfter = TimeSpan.FromMilliseconds(100) };
        // One that ran out of time on a slow machine isn't made yet: it comes again.
        loader.Changed += path => { if (path is not null && loader.Get(path)?.State != ThumbnailState.Later) _made.Enqueue(path); };
        _loaders.Add(loader);
        return loader;
    }

    private string Zip(int pictures, Func<int, string>? content = null)
    {
        var path = Path.Combine(_dir, "pictures.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        for (int i = 0; i < pictures; i++)
        {
            using var to = new StreamWriter(zip.CreateEntry($"p{i:000}.jpg").Open());
            to.Write(content?.Invoke(i) ?? "good");
        }
        return path;
    }

    private string Pack(CreateFormat format, int pictures, string? password = null, Func<int, string>? content = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "in")).FullName;
        for (int i = 0; i < pictures; i++) File.WriteAllText(Path.Combine(folder, $"p{i:000}.jpg"), content?.Invoke(i) ?? "good " + i);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "not a picture");
        var archive = Path.Combine(_dir, "packed" + ArchiveWriter.Extension(format));
        ArchiveWriter.Create(archive, Directory.GetFiles(folder), new CreateOptions { Format = format, Password = password });
        return archive;
    }

    private static List<ArchiveNode?> Show(ThumbnailLoader loader, string archive, string? password = null)
    {
        var listing = ArchiveService.List(archive, password);
        loader.Open(listing);
        List<ArchiveNode?> rows = [null, .. ArchiveTree.Build(listing.Entries).Children.OrderBy(n => n.Name, StringComparer.Ordinal)];
        loader.Show(rows);
        loader.Resume(password);
        return rows;
    }

    private static async Task Until(Func<bool> done)
    {
        // Only so that a test can't hang: a slow machine must not fail one.
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(60);)
        {
            if (done()) return;
            await Task.Delay(10);
        }
        Assert.Fail("Gave up waiting.");
    }

    [Fact]
    public async Task Only_pictures_in_view_and_just_below_are_read()
    {
        if (!OperatingSystem.IsWindows()) return;
        var loader = Loader();
        Show(loader, Zip(60));   // row 0 is ".."
        loader.Look(0, 5, 2);
        await Until(() => _made.Count >= 7);
        loader.Look(40, 42, 0);
        await Until(() => loader.Get("p041.jpg") is not null);
        await Task.Delay(100);

        Assert.Equal(["p000.jpg", "p001.jpg", "p002.jpg", "p003.jpg", "p004.jpg", "p005.jpg", "p006.jpg", "p039.jpg", "p040.jpg", "p041.jpg"], _made.Order());
        Assert.All(_made, p => Assert.Equal(ThumbnailState.Ready, loader.Get(p)!.State));
    }

    [Fact]
    public async Task Pausing_closes_the_archive_and_going_on_finishes_the_rest()
    {
        if (!OperatingSystem.IsWindows()) return;
        var loader = Loader();
        var archive = Zip(200);
        Show(loader, archive);
        loader.Look(0, 200, 0);
        await Until(() => _made.Count > 3);
        await loader.PauseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using (File.Open(archive, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        int then = _made.Count;
        await Task.Delay(100);

        Assert.Equal(then, _made.Count);
        loader.Resume(null);
        await Until(() => _made.Count == 200);
    }

    [Fact]
    public async Task The_archive_can_be_moved_once_loading_is_done()
    {
        if (!OperatingSystem.IsWindows()) return;
        var loader = Loader();
        var archive = Zip(3);
        Show(loader, archive);
        loader.Look(0, 3, 0);
        await Until(() => _made.Count == 3);
        await Until(() => { try { File.Move(archive, archive + ".moved"); return true; } catch (IOException) { return false; } });
    }

    [Fact]
    public async Task A_damaged_picture_is_marked_and_the_others_carry_on()
    {
        if (!OperatingSystem.IsWindows()) return;
        var loader = Loader();
        Show(loader, Zip(5, i => i == 2 ? "damaged" : i == 3 ? "crashes" : "good"));
        loader.Look(0, 5, 0);
        await Until(() => _made.Count == 5);

        Assert.Equal([ThumbnailState.Ready, ThumbnailState.Ready, ThumbnailState.Damaged, ThumbnailState.Damaged, ThumbnailState.Ready],
            Enumerable.Range(0, 5).Select(i => loader.Get($"p{i:000}.jpg")!.State));
    }

    private PictureDecoder Impatient(double seconds) => new(Path.Combine(AppContext.BaseDirectory, "Arca.FakePictureHelper.exe"),
        new PictureLimits { MaxThumbnailTime = TimeSpan.FromSeconds(seconds) });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_picture_that_ran_out_of_time_is_not_called_too_big_and_is_tried_again(bool solid)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var decoder = Impatient(2);
        var loader = Loader(decoder: decoder);
        var states = new ConcurrentQueue<ThumbnailState>();
        loader.Changed += path => { if (path == "p001.jpg") states.Enqueue(loader.Get(path)!.State); };
        var slow = "s" + Path.Combine(_dir, "tried");
        Show(loader, solid ? Pack(CreateFormat.SevenZip, 3, content: i => i == 1 ? slow : "good") : Zip(3, i => i == 1 ? slow : "good"));
        loader.Look(0, 3, 1);
        await Until(() => Enumerable.Range(0, 3).All(i => loader.Get($"p{i:000}.jpg")?.State == ThumbnailState.Ready));

        Assert.Equal(ThumbnailState.Later, states.First());
        Assert.Equal(ThumbnailState.Ready, states.Last());
        Assert.DoesNotContain(ThumbnailState.TooBig, states);
        await loader.PauseAsync();
    }

    [Fact]
    public async Task A_picture_that_always_hangs_rests_until_its_folder_is_shown_again()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var decoder = Impatient(0.3);
        var loader = Loader(decoder: decoder);
        int tries = 0;
        loader.Changed += path => { if (path is not null) Interlocked.Increment(ref tries); };
        var rows = Show(loader, Zip(1, _ => "hangs"));
        loader.Look(0, 1, 0);
        await Until(() => Volatile.Read(ref tries) == 1 + ThumbnailLoader.Retries && !loader.IsWorking);
        Assert.Equal(ThumbnailState.Later, loader.Get("p000.jpg")!.State);

        loader.Show([null]);
        loader.Show(rows);
        loader.Look(0, 1, 0);
        await Until(() => Volatile.Read(ref tries) > 1 + ThumbnailLoader.Retries);
        await loader.PauseAsync();
    }

    [Theory]
    [InlineData(CreateFormat.SevenZip)]
    [InlineData(CreateFormat.TarGz)]
    public async Task A_solid_archive_gets_all_its_thumbnails_in_one_pass(CreateFormat format)
    {
        if (!OperatingSystem.IsWindows()) return;
        var loader = Loader();
        Show(loader, Pack(format, 30));
        loader.Look(0, 3, 1);
        await Until(() => _made.Count == 30 && loader.Progress is null);

        Assert.All(_made, p => Assert.Equal(ThumbnailState.Ready, loader.Get(p)!.State));
        Assert.Null(loader.Get("notes.txt"));
    }

    [Fact]
    public async Task A_stopped_pass_ends_and_can_be_started_again()
    {
        if (!OperatingSystem.IsWindows()) return;
        var loader = Loader();
        Show(loader, Pack(CreateFormat.SevenZip, 5, content: i => "hangs " + i));
        loader.Look(0, 3, 1);
        await Until(() => loader.Progress is not null);
        loader.StopPass();
        Assert.True(loader is { IsWorking: false, WillLoad: false, AskFirst: true, Progress: null });

        loader.Allow();
        await Until(() => loader.Progress is not null);
        Assert.True(loader is { IsWorking: true, AskFirst: false });
    }

    [Theory]
    [InlineData(CreateFormat.Zip)]
    [InlineData(CreateFormat.SevenZip)]
    public async Task Locked_pictures_wait_for_a_password_that_is_given_for_something_else(CreateFormat format)
    {
        if (!OperatingSystem.IsWindows()) return;
        var archive = Pack(format, 4, "secret");
        var loader = Loader();
        bool namesHidden = format == CreateFormat.SevenZip;   // then the password was needed to open it at all
        Show(loader, archive, namesHidden ? "secret" : null);
        loader.Look(0, 5, 0);
        if (!namesHidden)
        {
            await Until(() => loader.Get("p003.jpg") is not null);
            Assert.Equal(ThumbnailState.Locked, loader.Get("p000.jpg")!.State);
            loader.Resume("wrong");
            await Until(() => loader.Get("p003.jpg") is not null);
            Assert.Equal(ThumbnailState.Locked, loader.Get("p000.jpg")!.State);
            loader.Resume("secret");
        }
        await Until(() => Enumerable.Range(0, 4).All(i => loader.Get($"p{i:000}.jpg")?.State == ThumbnailState.Ready));
    }

    [Theory]
    [InlineData(CreateFormat.Zip)]
    [InlineData(CreateFormat.SevenZip)]
    public async Task Thumbnails_stay_within_their_memory_and_come_back_when_scrolled_to(CreateFormat format)
    {
        if (!OperatingSystem.IsWindows()) return;
        var loader = Loader(memory: 160);   // the stand-in's pictures are 8 bytes: room for 20
        Show(loader, Pack(format, 100));
        foreach (int first in new[] { 0, 30, 60, 90, 45, 0 })
        {
            loader.Look(first + 2, first + 11, 0);   // two rows come before the pictures: ".." and notes.txt
            await Until(() => Enumerable.Range(first, 10).All(i => loader.Get($"p{i:000}.jpg") is not null));
            Assert.InRange(loader.MemoryUsed, 1, 160);
        }
    }

    [Fact]
    public void Long_solid_archives_ask_first_and_very_long_ones_are_left_alone()
    {
        ThumbnailWay Way(long bytes, bool solid = true, ArchiveFormat format = ArchiveFormat.Rar5) => ThumbnailPlan.Choose(new ArchiveListing
        {
            ArchivePath = "x", Format = format, IsSolid = solid, Entries = [], Warnings = [],
        }, bytes);
        const long mb = 1024 * 1024;

        Assert.Equal(ThumbnailWay.Pass, Way(100 * mb));
        Assert.Equal(ThumbnailWay.AskFirst, Way(101 * mb));
        Assert.Equal(ThumbnailWay.AskFirst, Way(1024 * mb));
        Assert.Equal(ThumbnailWay.None, Way(1025 * mb));
        Assert.Equal(ThumbnailWay.Jump, Way(9999 * mb, solid: false));
        Assert.Equal(ThumbnailWay.AskFirst, Way(500 * mb, solid: false, ArchiveFormat.Gzip));
        Assert.Equal(ThumbnailWay.None, Way(1, solid: false, ArchiveFormat.Cab));
    }

    [Fact]
    public void Only_what_comes_before_the_last_picture_counts()
    {
        ArchiveEntryInfo File(string name, long size) => new(name, false, size, size, false, null, null, 0);
        var listing = new ArchiveListing
        {
            ArchivePath = "x", Format = ArchiveFormat.SevenZip, IsSolid = true, Warnings = [],
            Entries = [File("a.txt", 10), File("b.jpg", 20), File("c.bin", 30), File("d.png", 40), File("e.iso", long.MaxValue), File("f.iso", long.MaxValue)],
        };
        Assert.Equal(100, ThumbnailPlan.BytesToRead(listing, _ => true));
        Assert.Equal(30, ThumbnailPlan.BytesToRead(listing, p => p == "b.jpg"));
        Assert.Equal(0, ThumbnailPlan.BytesToRead(listing, _ => false));
    }

    [Theory]
    [InlineData(8, 13, true)]
    [InlineData(8, 14, false)]
    [InlineData(7, 7, false)]
    [InlineData(600, 1000, true)]
    public void Thumbnails_are_suggested_for_folders_that_are_mostly_pictures(int pictures, int files, bool suggested)
        => Assert.Equal(suggested, ThumbnailPlan.IsMostlyPictures(pictures, files));

    [Fact]
    public async Task The_helper_can_rest_and_starts_again_for_the_next_picture()
    {
        if (!OperatingSystem.IsWindows()) return;
        Task<DecodedPicture> Ask() => _decoder.DecodeAsync(() => "good"u8.ToArray(), 9, 9, PictureUse.Thumbnail);
        Assert.Equal(PictureStatus.Ok, (await Ask()).Status);
        _decoder.Rest();
        await Until(() => _decoder.HelperId is null);
        Assert.Equal(PictureStatus.Ok, (await Ask()).Status);
    }
}
