using System.Globalization;

namespace Arca.Core;

/// <summary>What sets a test build apart from a release: the line in About, and folders of its own.</summary>
public static class BuildInfo
{
    /// <summary>"0.6.0" for a release; a test build adds "test build", its commit and when it was built.</summary>
    public static string Text(string number, bool testBuild, string? commit, DateTimeOffset? builtUtc)
    {
        if (!testBuild) return number;
        var built = builtUtc is { } at ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "unknown time";
        return $"{number} \u00b7 test build \u00b7 {(string.IsNullOrWhiteSpace(commit) ? "unknown commit" : commit)} \u00b7 built {built}";
    }

    /// <summary>Arca's folder under %LOCALAPPDATA% and %TEMP%. A test build never reads or changes the installed Arca's.</summary>
    public static string FolderName(bool testBuild) => testBuild ? "Arca test build" : "Arca";

    public static DateTimeOffset? BuiltUtc(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
}
