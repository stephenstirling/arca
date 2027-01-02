using System.Text.Json;

namespace Arca.Core;

/// <summary>
/// Which Arca Integra calls the installed one. Integra puts each version in its own folder and keeps a few older ones
/// for going back, so an older copy can still be started (by "Open with" or a pinned shortcut). Only the listed copy
/// may register itself with Windows; an older one hands over to it.
/// </summary>
public static class IntegraInstall
{
    /// <summary>What Integra's list says. <see cref="Current"/> is null when it lists no Arca that is still there.</summary>
    public sealed record Listing(bool Readable, string? Current);

    /// <summary>Where Integra keeps Arca's versions, ending in a separator.</summary>
    public static string AppsFolder(string localAppData) =>
        Path.Combine(localAppData, "Integra", "Apps", "arca") + Path.DirectorySeparatorChar;

    private const int Looks = 10;
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Reads Integra's list. While Integra replaces it, Windows can say for a moment that there is no such file, so one
    /// "not there" is never believed: Arca looks again, and only a list missing every time, without a trace, counts as none.
    /// </summary>
    public static Listing Read(string localAppData)
    {
        var folder = Path.Combine(localAppData, "Integra");
        if (!Directory.Exists(folder)) return new(true, null);   // no Integra: nothing to wait for
        bool onlyMissing = true;
        for (int look = 1; ; look++)
        {
            try
            {
                // Open only briefly: Windows refuses to replace a file that is open, however it is shared, and Integra then has to try again.
                using var file = new FileStream(Path.Combine(folder, "installed.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var json = JsonDocument.Parse(file);
                return new(true, Find(json.RootElement, AppsFolder(localAppData)));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (!Directory.Exists(AppsFolder(localAppData))) return new(true, null);   // Integra never installed an Arca
                onlyMissing &= !HasTrace(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                onlyMissing = false;
            }
            if (look == Looks) return new(onlyMissing, null);
            Thread.Sleep(Pause);
        }
    }

    /// <summary>True when Integra's new list or its backup copy is there (or that can't be seen), so a missing list is only missing for now.</summary>
    private static bool HasTrace(string folder)
    {
        try { return Directory.EnumerateFiles(folder, "installed*.json*").Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static string? Find(JsonElement records, string appsFolder)
    {
        if (records.ValueKind != JsonValueKind.Array) return null;
        foreach (var record in records.EnumerateArray())
        {
            if (record.ValueKind != JsonValueKind.Object
                || !record.TryGetProperty("Id", out var id) || id.GetString() != "arca"
                || !record.TryGetProperty("Path", out var path) || path.GetString() is not { Length: > 0 } exe) continue;
            exe = Path.GetFullPath(exe);
            return exe.StartsWith(appsFolder, StringComparison.OrdinalIgnoreCase) && File.Exists(exe) ? exe : null;
        }
        return null;
    }

    /// <summary>
    /// True when the copy at <paramref name="exe"/> may register itself: it is the one Integra lists, or Integra lists none.
    /// When the list can't be read the answer is no: the next start tries again, and an old copy never takes over by accident.
    /// </summary>
    public static bool OwnsRegistration(string exe, Listing listing) =>
        listing.Readable && (listing.Current is null || Same(exe, listing.Current));

    /// <summary>The copy to start instead of <paramref name="exe"/>, or null to go on. Only copies in Integra's folder hand over: one unzipped elsewhere was started on purpose.</summary>
    public static string? HandOverTo(string exe, string localAppData, Listing listing) =>
        listing.Current is { } current && IsIntegrasCopy(exe, localAppData) && !Same(exe, current) ? current : null;

    public static bool IsIntegrasCopy(string exe, string localAppData) =>
        Path.GetFullPath(exe).StartsWith(AppsFolder(localAppData), StringComparison.OrdinalIgnoreCase);

    private static bool Same(string a, string b) => Path.GetFullPath(a).Equals(Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
