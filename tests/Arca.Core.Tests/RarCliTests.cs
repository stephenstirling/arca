using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class RarCliTests
{
    [Fact]
    public void Builds_rar5_solid_compressed_archive_with_recovery_record()
    {
        var args = RarCli.Arguments("output.rar", new CreateOptions
        {
            Format = CreateFormat.Rar,
            Level = PackLevel.Maximum,
            RarSolid = true,
            RarRecoveryRecordPercent = 7,
        }, "files.txt");

        Assert.Equal("a", args[0]);
        Assert.Contains("-ma5", args);
        Assert.Contains("-m5", args);
        Assert.Contains("-s", args);
        Assert.Contains("-rr7", args);
        Assert.Contains("-scul", args);
        Assert.Equal("output.rar", args[^2]);
        Assert.Equal("@files.txt", args[^1]);
    }

    [Fact]
    public void Supports_store_mode_without_solid_or_recovery_record()
    {
        var args = RarCli.Arguments("output.rar", new CreateOptions
        {
            Format = CreateFormat.Rar,
            Level = PackLevel.Store,
            RarSolid = false,
            RarRecoveryRecordPercent = 0,
        }, "files.txt");

        Assert.Contains("-m0", args);
        Assert.DoesNotContain("-s", args);
        Assert.DoesNotContain(args, arg => arg.StartsWith("-rr", StringComparison.Ordinal));
    }
}
