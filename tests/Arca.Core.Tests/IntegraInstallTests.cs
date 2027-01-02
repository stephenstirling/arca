using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

/// <summary>Which copy of Arca may register itself, and which hands over, with several versions in Integra's folder.</summary>
public sealed class IntegraInstallTests : IDisposable
{
    private readonly string _local = Path.Combine(Path.GetTempPath(), "arca-integra-" + Guid.NewGuid().ToString("N"));
    private readonly string _old, _new;

    public IntegraInstallTests()
    {
        _old = Copy("0.6.1");
        _new = Copy("0.6.2");
    }

    public void Dispose() => Directory.Delete(_local, recursive: true);

    private string Copy(string version)
    {
        var exe = Path.Combine(_local, "Integra", "Apps", "arca", version, $"Arca-{version}-win-x64", "Arca.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "");
        return exe;
    }

    private string List => Path.Combine(_local, "Integra", "installed.json");
    private void Installed(string path, string? file = null) => File.WriteAllText(file ?? List, JsonSerializer.Serialize(new object[]
    {
        new { Id = "porta", Path = Path.Combine(_local, "Porta.exe") },
        new { Id = "arca", Version = "x", Path = path },
    }));

    private bool Owns(string exe) => IntegraInstall.OwnsRegistration(exe, IntegraInstall.Read(_local));
    private string? HandOver(string exe) => IntegraInstall.HandOverTo(exe, _local, IntegraInstall.Read(_local));

    [Fact]
    public void After_an_update_only_the_new_version_registers_and_the_old_one_hands_over()
    {
        Installed(_new);
        Assert.True(Owns(_new));
        Assert.False(Owns(_old));
        Assert.Equal(_new, HandOver(_old));
        Assert.Null(HandOver(_new));
    }

    [Fact]
    public void After_going_back_the_older_version_is_the_installed_one()
    {
        Installed(_old);
        Assert.True(Owns(_old.ToUpperInvariant()));
        Assert.False(Owns(_new));
        Assert.Equal(_old, HandOver(_new));
        Assert.Null(HandOver(_old.ToUpperInvariant()));   // the same file, written differently
    }

    [Fact]
    public void A_copy_unzipped_elsewhere_opens_itself_but_does_not_take_over()
    {
        Installed(_new);
        var elsewhere = Path.Combine(_local, "Tools", "Arca.exe");
        Assert.False(Owns(elsewhere));
        Assert.Null(HandOver(elsewhere));
    }

    [Fact]
    public void Without_an_installed_Arca_any_copy_registers_itself()
    {
        Assert.True(Owns(_old));                                             // no list at all
        Installed(Path.Combine(Path.GetDirectoryName(_new)!, "gone.exe"));   // listed, but not there any more
        Assert.True(Owns(_old));
        Assert.Null(HandOver(_old));
        File.WriteAllText(List, "[]");
        Assert.True(Owns(_old));
    }

    [Fact]
    public void A_program_outside_Integras_folder_is_never_started()
    {
        var other = Path.Combine(_local, "Integra", "Apps", "arca-other", "Arca.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllText(other, "");
        foreach (var path in new[] { other, Path.Combine(_local, "Integra", "Apps", "arca", "..", "arca-other", "Arca.exe") })
        {
            Installed(path);
            Assert.Null(HandOver(_old));
        }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[{\"Id\": 5}]")]
    [InlineData("")]
    public void A_damaged_list_never_lets_an_old_copy_take_over(string text)
    {
        File.WriteAllText(List, text);
        Assert.False(Owns(_old));
        Assert.Null(HandOver(_old));
    }

    [Theory]
    [InlineData("installed.json.tmp")]
    [InlineData("installed.backup.json")]
    public void A_list_that_is_only_missing_for_now_never_lets_an_old_copy_take_over(string trace)
    {
        Installed(_new, Path.Combine(_local, "Integra", trace));
        Assert.False(Owns(_old));
        Assert.Null(HandOver(_old));
    }

    [Fact]
    public void Without_Integra_or_an_Arca_from_it_there_is_nothing_to_wait_for()
    {
        // Seen by the answer, not by the clock: had Arca waited, the new list beside it would have made this "can't be read".
        var none = new IntegraInstall.Listing(true, null);
        Assert.Equal(none, IntegraInstall.Read(Path.Combine(_local, "nobody")));
        Directory.Delete(Path.Combine(_local, "Integra", "Apps"), recursive: true);
        File.WriteAllText(List + ".tmp", "");
        Assert.Equal(none, IntegraInstall.Read(_local));
    }

    [Fact]
    public async Task Integra_can_replace_the_list_while_Arca_reads_it()
    {
        // Windows refuses to replace a file while anyone has it open, however it is shared. So Arca opens the list only
        // briefly, and Integra, which writes a new list beside it and moves that into place, tries again when refused.
        // It goes on until there were enough of both, however fast or slow the machine is. The time limit is only there so
        // that it can't hang.
        const int replacements = 200, reads = 50;
        Installed(_old);
        var clock = Stopwatch.StartNew();
        using var stop = new CancellationTokenSource();
        var seen = new ConcurrentQueue<IntegraInstall.Listing>();
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                seen.Enqueue(IntegraInstall.Read(_local));
                Thread.Sleep(1);
            }
        });

        int replaced = 0;
        var last = _old;
        var writing = Record.Exception(() =>
        {
            while ((replaced < replacements || seen.Count < reads) && clock.Elapsed < TimeLimit)
            {
                var next = last == _old ? _new : _old;
                Replace(next, clock);
                last = next;
                replaced++;
            }
        });
        int during = seen.Count;
        stop.Cancel();
        var readingFailed = await Record.ExceptionAsync(() => reader);

        // Every one of these is checked and reported, whichever others fail.
        Assert.Multiple(
            // Always one whole list or the other. None at all would let an old copy register itself.
            () => Assert.All(seen, listing => Assert.True(listing.Readable && (listing.Current == _old || listing.Current == _new), listing.ToString())),
            () => Assert.Null(readingFailed),
            () => Assert.Null(writing),
            () => Assert.True(replaced >= replacements && during >= reads, $"Only {replaced} replacements and {during} reads in {clock.Elapsed.TotalSeconds:0} seconds."),
            () => Assert.Equal(last, IntegraInstall.Read(_local).Current));
    }

    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(60);

    private void Replace(string path, Stopwatch clock)
    {
        Installed(path, List + ".tmp");
        while (true)
        {
            try
            {
                File.Move(List + ".tmp", List, overwrite: true);
                return;
            }
            catch (Exception ex) when (clock.Elapsed < TimeLimit && ex is (IOException or UnauthorizedAccessException)) { Thread.Sleep(10); }
        }
    }
}
