using System.Runtime.InteropServices;

namespace Arca.Core;

/// <summary>Whether files will fit before any are written. Sizes come from the archive, so this is a courtesy, not a safety limit.</summary>
public static class DiskSpace
{
    /// <summary>Left free on top of what is needed: a completely full drive gives Windows trouble.</summary>
    private const long Margin = 64L * 1024 * 1024;

    /// <summary>What is free for this user in <paramref name="folder"/>, which may be on the network. Null when Windows doesn't say.</summary>
    public static long? Free(string folder)
    {
        if (!OperatingSystem.IsWindows())
        {
            try { return new DriveInfo(folder).AvailableFreeSpace; }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
        }
        var path = Existing(folder);
        return path is not null && GetDiskFreeSpaceExW(path.TrimEnd('\\') + "\\", out var free, out _, out _) ? (long)Math.Min(free, long.MaxValue) : null;
    }

    /// <summary>Why <paramref name="bytes"/> won't fit in <paramref name="destination"/>, or null when they will (or nobody can tell).</summary>
    /// <param name="scratch">Where a first copy goes, when the files are written twice.</param>
    public static string? Problem(long bytes, string? destination, string? scratch = null, Func<string, long?>? free = null)
    {
        free ??= Free;
        if (bytes <= 0) return null;
        if (scratch is not null && destination is not null && SameDrive(scratch, destination))
            return Short(bytes * 2, destination, free, " Windows needs room for two copies here while it works.");
        return (scratch is null ? null : Short(bytes, scratch, free, " That is where Arca unpacks files on their way there."))
            ?? (destination is null ? null : Short(bytes, destination, free, ""));
    }

    private static string? Short(long needed, string folder, Func<string, long?> free, string why)
    {
        if (free(folder) is not { } left || left >= needed + Margin) return null;
        return $"{ArchiveService.FormatBytes(needed)} is needed on {Path.GetPathRoot(Path.GetFullPath(folder))?.TrimEnd('\\')}, and {ArchiveService.FormatBytes(left)} is free.{why}";
    }

    private static bool SameDrive(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private static string? Existing(string folder)
    {
        string? path = Path.GetFullPath(folder);
        while (path is not null && !Directory.Exists(path)) path = Path.GetDirectoryName(path);
        return path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string folder, out ulong available, out ulong total, out ulong free);
}
