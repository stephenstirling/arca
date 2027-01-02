namespace Arca.Core;

/// <summary>
/// Whether files that another program copied really arrived. File Explorer reports "copied" even when its user stopped the
/// copy or wasn't allowed to write there, so its word isn't enough to tell anyone that the files are there.
/// </summary>
public static class CopyCheck
{
    /// <summary>How many of the files in <paramref name="from"/> are also in <paramref name="to"/>, at the same place and of the same size.</summary>
    public static (int Arrived, int Total) Count(string from, string to)
    {
        int arrived = 0, total = 0;
        var all = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in new DirectoryInfo(from).EnumerateFiles("*", all))
        {
            total++;
            try
            {
                var copy = new FileInfo(Path.Combine(to, Path.GetRelativePath(from, file.FullName)));
                if (copy.Exists && copy.Length == file.Length) arrived++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // can't be seen: not counted
        }
        return (arrived, total);
    }
}
