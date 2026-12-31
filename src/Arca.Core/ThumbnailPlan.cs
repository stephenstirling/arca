namespace Arca.Core;

/// <summary>How the open archive's pictures can be read for thumbnails.</summary>
public enum ThumbnailWay
{
    /// <summary>Not at all: normal icons.</summary>
    None,
    /// <summary>One by one, in any order: only what is in view is read.</summary>
    Jump,
    /// <summary>Only from the start, and little enough to do that without asking.</summary>
    Pass,
    /// <summary>Only from the start, and enough to ask first.</summary>
    AskFirst,
}

/// <summary>Pure decisions behind the thumbnails, kept out of the window so they can be tested.</summary>
public static class ThumbnailPlan
{
    /// <summary>Most a solid archive may have to unpack for thumbnails to load by themselves.</summary>
    public const long PassWithoutAsking = 100L * 1024 * 1024;

    /// <summary>Most it may have to unpack for thumbnails to be offered at all.</summary>
    public const long LongestPass = 1024L * 1024 * 1024;

    /// <summary>The longest picture file that gets a thumbnail.</summary>
    public const long LongestFile = 64L * 1024 * 1024;

    private static readonly HashSet<string> Always = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".ico",
    };

    private static readonly HashSet<string> WithExtension = new(StringComparer.OrdinalIgnoreCase) { ".heic", ".heif", ".avif" };

    /// <summary>A type of picture Arca shows on every PC.</summary>
    public static bool IsPicture(string name) => Always.Contains(Path.GetExtension(name));

    /// <summary>A type of picture Windows only opens with an extension from the Microsoft Store.</summary>
    public static bool NeedsWindowsExtension(string name) => WithExtension.Contains(Path.GetExtension(name));

    /// <summary>Whether files in the archive can be read without unpacking the ones before them.</summary>
    public static bool CanJump(ArchiveListing listing) =>
        !listing.IsSolid && listing.Format is ArchiveFormat.Zip or ArchiveFormat.SevenZip or ArchiveFormat.Rar4 or ArchiveFormat.Rar5
            or ArchiveFormat.Tar or ArchiveFormat.Iso;

    /// <summary>What has to be unpacked to reach the last of <paramref name="wanted"/>, reading from the start.</summary>
    public static long BytesToRead(ArchiveListing listing, Func<string, bool> wanted)
    {
        long total = 0, needed = 0;
        foreach (var entry in listing.Entries)
        {
            if (entry.IsDirectory) continue;
            total += Math.Clamp(entry.Size, 0, long.MaxValue / 4 - Math.Min(total, long.MaxValue / 4));
            if (MayBePicture(entry.Path) && wanted(ArchivePaths.Normalize(entry.Path))) needed = total;
        }
        return needed;
    }

    public static ThumbnailWay Choose(ArchiveListing listing, long bytesToRead)
    {
        if (CanJump(listing)) return ThumbnailWay.Jump;
        if (listing.Format is ArchiveFormat.Cab or ArchiveFormat.Ace or ArchiveFormat.Iso or ArchiveFormat.Unknown || bytesToRead > LongestPass) return ThumbnailWay.None;
        return bytesToRead <= PassWithoutAsking ? ThumbnailWay.Pass : ThumbnailWay.AskFirst;
    }

    /// <summary>True when a folder is worth suggesting thumbnails for: at least 8 pictures, making up 60% of its files.</summary>
    public static bool IsMostlyPictures(int pictures, int files) => pictures >= 8 && pictures * 10L >= files * 6L;

    internal static bool MayBePicture(string name) => IsPicture(name) || NeedsWindowsExtension(name);
}
