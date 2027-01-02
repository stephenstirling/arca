using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class CopyCheckTests : IDisposable
{
    private readonly string _from = Path.Combine(Path.GetTempPath(), "arca-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _to = Path.Combine(Path.GetTempPath(), "arca-tests-" + Guid.NewGuid().ToString("N"));

    public CopyCheckTests()
    {
        Directory.CreateDirectory(Path.Combine(_from, "sub"));
        Directory.CreateDirectory(Path.Combine(_to, "sub"));
        File.WriteAllText(Path.Combine(_from, "a.txt"), "one");
        File.WriteAllText(Path.Combine(_from, "sub", "b.txt"), "two");
    }

    public void Dispose()
    {
        Directory.Delete(_from, true);
        Directory.Delete(_to, true);
    }

    [Fact]
    public void Nothing_arrived_when_the_copy_was_refused() => Assert.Equal((0, 2), CopyCheck.Count(_from, _to));

    [Fact]
    public void Counts_only_files_that_are_there_in_full()
    {
        File.WriteAllText(Path.Combine(_to, "a.txt"), "o");   // half of it
        File.WriteAllText(Path.Combine(_to, "sub", "b.txt"), "two");
        Assert.Equal((1, 2), CopyCheck.Count(_from, _to));
        File.WriteAllText(Path.Combine(_to, "a.txt"), "one");
        Assert.Equal((2, 2), CopyCheck.Count(_from, _to));
    }
}
