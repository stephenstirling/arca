namespace Arca.Core;

/// <summary>
/// The paths dropped onto an archive in File Explorer, handed from the drop handler (src/Arca.Shell/ArchiveDropHandler.cpp)
/// to <c>Arca.exe --drop-onto "archive" "list"</c> in a file, since a large drop doesn't fit on a command line. The
/// file is UTF-16 with a byte order mark, one path per line; the handler writes exactly that.
/// </summary>
public static class DropList
{
    /// <summary>
    /// The files and folders in <paramref name="listPath"/> that still exist, as full paths, each once and in order,
    /// without <paramref name="archivePath"/> itself (an archive is never added into itself). The list file is deleted
    /// once read: it lives in the temporary folder only to cross from Explorer to Arca.
    /// </summary>
    public static IReadOnlyList<string> Read(string listPath, string archivePath)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(listPath); // detects the byte order mark
        }
        finally
        {
            try { File.Delete(listPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        var archive = Path.GetFullPath(archivePath);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new List<string>();
        foreach (var line in lines)
        {
            var text = line.Trim();
            if (text.Length == 0) continue;
            string full;
            try { full = Path.GetFullPath(text); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (string.Equals(full, archive, StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(full) && !Directory.Exists(full)) continue;
            if (seen.Add(full)) paths.Add(full);
        }
        return paths;
    }
}
