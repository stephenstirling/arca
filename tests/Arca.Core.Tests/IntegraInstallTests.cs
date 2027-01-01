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

    [Fact]
    public async Task Integra_can_replace_the_list_while_Arca_reads_it()
    {
        // Windows refuses to replace a file while anyone has it open, however it is shared. So Arca opens the list only
        // briefly, and Integra, which writes a new list beside it and moves that into place, tries again when refused.
        Installed(_old);
        using var stop = new CancellationTokenSource();
        var reading = new TaskCompletionSource();
        var seen = new List<IntegraInstall.Listing>();
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                seen.Add(IntegraInstall.Read(_local));
                reading.TrySetResult();
                Thread.Sleep(1);
            }
        });
        await reading.Task;   // otherwise everything may be written before the first read
        try
        {
            for (int i = 0; i < 200; i++) Replace(i % 2 == 0 ? _new : _old);
        }
        finally
        {
            stop.Cancel();
            await reader;
        }

        Assert.True(seen.Count > 10, $"Only {seen.Count} reads while the list was being replaced.");
        // Always one whole list or the other. None at all would let an old copy register itself.
        Assert.All(seen, listing => Assert.True(listing.Readable && (listing.Current == _old || listing.Current == _new), listing.ToString()));
        Assert.Equal(_old, IntegraInstall.Read(_local).Current);
    }

    private void Replace(string path)
    {
        Installed(path, List + ".tmp");
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(List + ".tmp", List, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 20 && ex is (IOException or UnauthorizedAccessException)) { Thread.Sleep(10); }
        }
    }
}
