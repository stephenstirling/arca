namespace Arca.Core;

/// <summary>
/// Which entries were asked for, by path; a folder includes everything under it. Looks each entry up instead of comparing
/// it with every selected path: with 20,000 files selected in a folder of 20,000, that is the difference between a moment and minutes.
/// </summary>
internal sealed class EntrySelection
{
    private readonly HashSet<string> _paths;
    private readonly bool _everything;

    private EntrySelection(IEnumerable<string> paths)
    {
        _paths = paths.Select(ArchivePaths.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _everything = _paths.Contains("");
    }

    /// <summary>Null when <paramref name="only"/> is: then everything is wanted.</summary>
    public static EntrySelection? From(IReadOnlyCollection<string>? only) => only is null ? null : new EntrySelection(only);

    /// <param name="normalized">A path from <see cref="ArchivePaths.Normalize"/>.</param>
    public bool Contains(string normalized)
    {
        if (_everything || _paths.Contains(normalized)) return true;
        for (var parent = ArchivePaths.ParentOf(normalized); parent.Length > 0; parent = ArchivePaths.ParentOf(parent))
            if (_paths.Contains(parent)) return true;
        return false;
    }
}
