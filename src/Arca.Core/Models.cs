namespace Arca.Core;

/// <summary>Ceilings that stop a "zip bomb" (a tiny file that unpacks into terabytes) from filling the disk.</summary>
public sealed record SafetyLimits
{
    public static SafetyLimits Default { get; } = new();

    /// <summary>Most bytes one extraction may write. Default 20 GiB.</summary>
    public long MaxTotalBytes { get; init; } = 20L * 1024 * 1024 * 1024;

    /// <summary>Most entries one archive may hold. Default 1,000,000.</summary>
    public int MaxEntries { get; init; } = 1_000_000;

    /// <summary>Output-to-archive-size ratio that counts as suspicious (default 1000:1), checked only once <see cref="MinBytesForRatioCheck"/> has been written.</summary>
    public double MaxRatio { get; init; } = 1000;

    /// <summary>Small highly-compressible files (a big text file of zeros) are fine; only check the ratio past this many bytes. Default 256 MiB.</summary>
    public long MinBytesForRatioCheck { get; init; } = 256L * 1024 * 1024;

    /// <summary>Longest one small step of unpacking a RAR may take before Arca gives up on it (see <see cref="StallGuard"/>). Default 30 seconds.</summary>
    public TimeSpan MaxStall { get; init; } = TimeSpan.FromSeconds(30);
}

public enum OverwriteMode
{
    /// <summary>Keep the existing file and write the new one as "name (1).ext".</summary>
    Rename,
    /// <summary>Leave the existing file alone and don't extract that entry.</summary>
    Skip,
    /// <summary>Replace the existing file.</summary>
    Overwrite,
}

public sealed record ExtractOptions
{
    public SafetyLimits Limits { get; init; } = SafetyLimits.Default;

    /// <summary>When the archive has several top-level items, put them in a new folder named after the archive. A single top-level item is extracted as it is.</summary>
    public bool SmartFolder { get; init; } = true;

    public OverwriteMode Overwrite { get; init; } = OverwriteMode.Rename;

    /// <summary>Copy the archive's "downloaded from the internet" mark (Mark-of-the-Web) onto every extracted file, as Windows' own extractor does.</summary>
    public bool PropagateMarkOfTheWeb { get; init; } = true;

    public string? Password { get; init; }

    /// <summary>
    /// Extract only these entries (paths as in <see cref="ArchiveNode.FullPath"/>; a folder includes everything under it).
    /// Null extracts everything. When set, <see cref="SmartFolder"/> is ignored.
    /// </summary>
    public IReadOnlyCollection<string>? Only { get; init; }

    /// <summary>A folder inside the archive whose path is removed from the front of each name ("photos" makes "photos/a.jpg" land as "a.jpg").</summary>
    public string? StripPrefix { get; init; }
}

public sealed record ArchiveEntryInfo(
    string Path,
    bool IsDirectory,
    long Size,
    long CompressedSize,
    bool IsEncrypted,
    DateTime? LastModified,
    string? UnsafeReason,
    long Crc = 0);

public sealed record ArchiveWarning(string Kind, string Message);

public sealed class ArchiveListing
{
    public required string ArchivePath { get; init; }
    public required ArchiveFormat Format { get; init; }
    public required IReadOnlyList<ArchiveEntryInfo> Entries { get; init; }
    public required IReadOnlyList<ArchiveWarning> Warnings { get; init; }

    /// <summary>A solid archive compresses files together, so one damaged spot affects everything after it.</summary>
    public bool IsSolid { get; init; }

    /// <summary>Size of every part together, for a multi-part archive.</summary>
    public long ArchiveSize { get; init; }

    /// <summary>The archive's files: just <see cref="ArchivePath"/>, or every part of a multi-part archive in order.</summary>
    public IReadOnlyList<string> Parts { get; init; } = [];

    public long TotalSize => Entries.Where(e => !e.IsDirectory).Sum(e => Math.Max(0, e.Size));
    public long TotalPacked => Entries.Where(e => !e.IsDirectory).Sum(e => Math.Max(0, e.CompressedSize));
    public int FileCount => Entries.Count(e => !e.IsDirectory);
}

public sealed record SkippedEntry(string Path, string Reason);

/// <param name="FilesExtracted">Files finished so far; <paramref name="BytesWritten"/> also counts the part of the current one that is done.</param>
/// <param name="TotalBytes">How much there is in all, when the job itself knows (packing does); otherwise 0.</param>
/// <param name="TotalFiles">How many files there are in all, when the job itself knows; otherwise 0.</param>
public sealed record ExtractProgress(string CurrentEntry, int FilesExtracted, long BytesWritten, long TotalBytes = 0, int TotalFiles = 0);

public sealed class ExtractResult
{
    /// <summary>The folder the files went into (the chosen folder, or the new smart folder inside it).</summary>
    public string Destination { get; init; } = "";
    public int FilesExtracted { get; set; }

    /// <summary>How many of them got a new name ("photo (1).jpg") because that name was taken.</summary>
    public int Renamed { get; set; }

    public long BytesWritten { get; set; }
    public List<SkippedEntry> Skipped { get; } = new();

    /// <summary>Extracted, and counted as such, but with no way to tell whether the content is right: never a plain success.</summary>
    public List<string> Unverified { get; } = new();

    /// <summary>Set when extraction stopped early (a safety limit was hit). Files already written stay where they are.</summary>
    public string? AbortReason { get; set; }

    public bool Completed => AbortReason is null;
}

/// <summary>Files read into memory only (see <see cref="ArchiveService.ReadIntoMemory"/>), by their path in the archive.</summary>
public sealed class MemoryResult
{
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<SkippedEntry> Skipped { get; } = new();
    public string? AbortReason { get; set; }
}

/// <summary>What to say about files that came out but couldn't be checked. Extract, drag-out and Test all use these words.</summary>
public static class CouldNotVerify
{
    public static string Extracted(int files) => "Extracted, but " + Reason(files);

    public static string Reason(int files) =>
        $"Arca couldn't verify {(files == 1 ? "it" : $"{files:N0} files")}. Keep the original archive";

    public static string Why(IReadOnlyList<string> files) =>
        "The archive has no checksum that Arca can compare these with, so they may be damaged:\n"
        + string.Join("\n", files.Take(5).Select(f => "• " + f)) + (files.Count > 5 ? $"\n…and {files.Count - 5:N0} more." : "");
}

/// <summary>What "Test" found: every file is read through and its checksum compared with the one stored in the archive.</summary>
public sealed class TestResult
{
    public int FilesOk { get; set; }
    public long BytesRead { get; set; }
    public List<SkippedEntry> Failed { get; } = new();
    public List<SkippedEntry> Skipped { get; } = new();

    /// <summary>Read to the end, but with no way to tell whether the content is right. Not counted in <see cref="FilesOk"/>.</summary>
    public List<string> Unverified { get; } = new();

    public string? AbortReason { get; set; }

    internal int FilesRead => FilesOk + Failed.Count + Unverified.Count;

    public bool AllGood => AbortReason is null && Failed.Count == 0 && Unverified.Count == 0;
}

/// <summary>The archive can't be read without a password (its file names are encrypted too), or the one given is wrong.</summary>
public sealed class PasswordRequiredException(bool wrongPassword, Exception? inner = null)
    : Exception(wrongPassword ? "That password is wrong." : "This archive is protected by a password.", inner)
{
    public bool WrongPassword { get; } = wrongPassword;
}
