namespace Arca.Core;

public enum ArchiveDifferenceStatus { OnlyInFirst, OnlyInSecond, Changed, Ambiguous }
public sealed record ArchiveDifference(string Path, ArchiveDifferenceStatus Status, string Detail);

public sealed class ArchiveComparisonResult
{
    public required IReadOnlyList<ArchiveDifference> Items { get; init; }
    public int SameCount { get; init; }
    public int ChangedCount => Items.Count(i => i.Status == ArchiveDifferenceStatus.Changed);
    public int OnlyInFirstCount => Items.Count(i => i.Status == ArchiveDifferenceStatus.OnlyInFirst);
    public int OnlyInSecondCount => Items.Count(i => i.Status == ArchiveDifferenceStatus.OnlyInSecond);
}

public static class ArchiveComparer
{
    /// <summary>Compares normalized, Windows-style case-insensitive paths. Neither archive is extracted or modified.</summary>
    public static ArchiveComparisonResult Compare(ArchiveListing first, ArchiveListing second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        var left = Group(first.Entries);
        var right = Group(second.Entries);
        var differences = new List<ArchiveDifference>();
        int same = 0;
        foreach (var path in left.Keys.Union(right.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            bool hasLeft = left.TryGetValue(path, out var a);
            bool hasRight = right.TryGetValue(path, out var b);
            if (!hasLeft) { differences.Add(new(path, ArchiveDifferenceStatus.OnlyInSecond, "Entry exists only in the second archive.")); continue; }
            if (!hasRight) { differences.Add(new(path, ArchiveDifferenceStatus.OnlyInFirst, "Entry exists only in the first archive.")); continue; }
            if (a!.Count != 1 || b!.Count != 1) { differences.Add(new(path, ArchiveDifferenceStatus.Ambiguous, "Duplicate paths exist in at least one archive; comparison is ambiguous.")); continue; }
            var x = a[0]; var y = b[0];
            if (x.IsDirectory != y.IsDirectory) { differences.Add(new(path, ArchiveDifferenceStatus.Changed, "One archive contains a file and the other contains a folder.")); continue; }
            if (x.IsDirectory) { same++; continue; }
            bool changed; string detail;
            if (x.Size != y.Size) { changed = true; detail = $"Size differs ({x.Size:N0} vs {y.Size:N0} bytes)."; }
            else if (x.Crc != 0 && y.Crc != 0) { changed = x.Crc != y.Crc; detail = changed ? $"CRC differs ({x.Crc:X8} vs {y.Crc:X8})." : "CRC and size match."; }
            else { changed = x.LastModified != y.LastModified; detail = changed ? "Size matches, but timestamp differs; content comparison is best-effort because CRC is unavailable." : "Size and timestamp match; CRC unavailable, so content is not verified."; }
            if (changed) differences.Add(new(path, ArchiveDifferenceStatus.Changed, detail)); else same++;
        }
        return new ArchiveComparisonResult { Items = differences, SameCount = same };
    }

    private static Dictionary<string, List<ArchiveEntryInfo>> Group(IEnumerable<ArchiveEntryInfo> entries)
    {
        var result = new Dictionary<string, List<ArchiveEntryInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var path = ArchivePaths.Normalize(entry.Path);
            if (path.Length == 0) continue;
            if (!result.TryGetValue(path, out var group)) result[path] = group = [];
            group.Add(entry);
        }
        return result;
    }
}