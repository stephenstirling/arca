using System.Globalization;

namespace Arca.Core;

/// <summary>The ready-made choices at the top of New archive. Custom leaves every setting as the person sets it.</summary>
public enum CreatePreset
{
    Custom,
    EmailFriendly,
    MaximumCompression,
    Backup,
}

/// <summary>What each <see cref="CreatePreset"/> sets, and what Arca does after making the archive.</summary>
public static class CreatePresets
{
    /// <summary>Most email services refuse attachments much past this (Gmail and Outlook.com stop at 20–25 MB, after encoding).</summary>
    public const long EmailLimitBytes = 20L * 1024 * 1024;

    public static string DisplayName(CreatePreset preset) => preset switch
    {
        CreatePreset.EmailFriendly => "Email-friendly",
        CreatePreset.MaximumCompression => "Maximum compression",
        CreatePreset.Backup => "Backup",
        _ => "Custom",
    };

    /// <summary>The format and compression a preset picks; null for <see cref="CreatePreset.Custom"/>.</summary>
    public static (CreateFormat Format, PackLevel Level)? Settings(CreatePreset preset) => preset switch
    {
        // ZIP opens on any computer without installing anything; no password, since Windows can't open an encrypted ZIP.
        CreatePreset.EmailFriendly => (CreateFormat.Zip, PackLevel.Normal),
        CreatePreset.MaximumCompression => (CreateFormat.SevenZip, PackLevel.Maximum),
        CreatePreset.Backup => (CreateFormat.SevenZip, PackLevel.Normal),
        _ => null,
    };

    /// <summary>One line under the preset saying what it does, in plain words.</summary>
    public static string Hint(CreatePreset preset) => preset switch
    {
        CreatePreset.EmailFriendly =>
            "A ZIP, which opens on any computer without extra apps. Arca warns you if it ends up over 20 MB, the usual email limit.",
        CreatePreset.MaximumCompression =>
            "The smallest file: 7Z at maximum compression. Slower to make. Opens in Arca, 7-Zip or Windows 11.",
        CreatePreset.Backup =>
            "7Z with today's date in its name. After making it, Arca reads every file back to check the backup is good.",
        _ => "Choose the format and compression yourself.",
    };

    /// <summary>Whether Arca reads the new archive back (Test) as soon as it is made.</summary>
    public static bool TestsAfterCreating(CreatePreset preset) => preset == CreatePreset.Backup;

    /// <summary>Whether a finished archive of <paramref name="totalBytes"/> (all its parts together) is too big to email.</summary>
    public static bool TooBigForEmail(CreatePreset preset, long totalBytes) =>
        preset == CreatePreset.EmailFriendly && totalBytes > EmailLimitBytes;

    /// <summary>"Photos" becomes "Photos 2026-12-20"; a name that already ends with that date is left alone.</summary>
    public static string WithDate(string stem, DateTime date)
    {
        var stamp = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        stem = stem.TrimEnd();
        return stem.EndsWith(stamp, StringComparison.Ordinal) ? stem : (stem.Length == 0 ? stamp : stem + " " + stamp);
    }
}
