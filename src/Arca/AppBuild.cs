using System.Reflection;
using Arca.Core;

namespace Arca;

/// <summary>
/// Whether this is a release or a test build. Only tools/Build-Release.ps1 makes a release (-p:ArcaRelease=true); every
/// other build is a test build, which leaves "Open with", file types, File Explorer and the installed Arca's settings alone.
/// </summary>
internal static class AppBuild
{
    public static bool IsTestBuild { get; } = Metadata("Release") != "true";

    /// <summary>Settings, the archive index and logs.</summary>
    public static string DataFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), BuildInfo.FolderName(IsTestBuild));

    /// <summary>Files on their way to another app or to File Explorer.</summary>
    public static string TempFolder { get; } = Path.Combine(Path.GetTempPath(), BuildInfo.FolderName(IsTestBuild));

    /// <summary>For About and --version: the version, and for a test build also its commit and build time.</summary>
    public static string Line => BuildInfo.Text(Cli.Version, IsTestBuild, Metadata("Commit"), BuildInfo.BuiltUtc(Metadata("BuildTime")));

    private static string? Metadata(string key) =>
        typeof(AppBuild).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value;
}
