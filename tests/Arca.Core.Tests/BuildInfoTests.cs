using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class BuildInfoTests
{
    [Fact]
    public void A_test_build_shows_its_commit_and_build_time_and_a_release_only_its_version()
    {
        var built = BuildInfo.BuiltUtc("2026-12-30T15:04:00Z")!.Value;
        Assert.Equal("0.6.0", BuildInfo.Text("0.6.0", testBuild: false, "abc1234", built));
        Assert.Equal($"0.1.0 \u00b7 test build \u00b7 abc1234 \u00b7 built {built.ToLocalTime():yyyy-MM-dd HH:mm}", BuildInfo.Text("0.1.0", testBuild: true, "abc1234", built));
        Assert.Equal("0.1.0 \u00b7 test build \u00b7 unknown commit \u00b7 built unknown time", BuildInfo.Text("0.1.0", testBuild: true, "", BuildInfo.BuiltUtc(null)));
    }

    [Fact]
    public void A_test_build_has_folders_of_its_own()
    {
        Assert.Equal("Arca", BuildInfo.FolderName(testBuild: false));   // where every release has kept its settings
        Assert.NotEqual("Arca", BuildInfo.FolderName(testBuild: true));
    }
}
