namespace Arca.Core;

/// <summary>
/// "Search this name in Porta" from File Explorer's classic menu: the same link the modern menu opens
/// (src/Arca.Shell/ArcaShell.cpp, SearchTermForPath and UrlEncode), built here so both menus search for the same words.
/// </summary>
public static class PortaSearch
{
    /// <summary>The switch the classic menu runs: <c>Arca.exe --porta-search "path"</c>.</summary>
    public const string Switch = "--porta-search";

    /// <summary>Porta's per-user link protocol; Arca offers the search only when it is registered.</summary>
    public const string ProtocolKey = @"Software\Classes\stirling-porta";

    /// <summary>A file's name without its extension, or a folder's whole name; empty when there is nothing to search for.</summary>
    public static string TermFor(string path, bool isDirectory)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        if (!isDirectory)
        {
            int dot = name.LastIndexOf('.');
            if (dot > 0) name = name[..dot];
        }
        return name.Trim();
    }

    /// <summary>The <c>stirling-porta://search?q=…</c> link for a term, or null for an empty one.</summary>
    public static string? UriFor(string term) =>
        string.IsNullOrWhiteSpace(term) ? null : "stirling-porta://search?q=" + Uri.EscapeDataString(term);
}
