using SharpCompress.Common;
using SharpCompress.Writers;
using SharpCompress.Writers.Tar;
using SharpCompress.Writers.Zip;

namespace Arca.Core;

/// <summary>The kinds of archive Arca can make.</summary>
public enum CreateFormat
{
    Zip,
    Zipx,
    Tar,
    TarGz,
    TarBz2,
    SevenZip,
    Rar,
    /// <summary>A TAR compressed with Zstandard (.tar.zst).</summary>
    TarZst,
    /// <summary>One file compressed with Zstandard (.zst); there is no room for a second file or a folder.</summary>
    Zst,
}

public enum PackLevel
{
    /// <summary>No compression: fastest, biggest. Good for photos and videos, which are already compressed.</summary>
    Store,
    Fast,
    Normal,
    Maximum,
}

public sealed record CreateOptions
{
    public CreateFormat Format { get; init; } = CreateFormat.Zip;
    public PackLevel Level { get; init; } = PackLevel.Normal;

    /// <summary>Replace an existing file at the archive path. Off by default: creating never destroys anything.</summary>
    public bool Overwrite { get; init; }

    /// <summary>
    /// Encrypts with AES-256 (ZIP and 7z only; TAR has no encryption). A 7z also hides its file names; a ZIP can't,
    /// and Windows' own zip folders can't open an AES-encrypted ZIP.
    /// </summary>
    public string? Password { get; init; }

    /// <summary>The 7za.exe used for 7z and password-protected archives. Null means the copy shipped beside Arca.</summary>
    public string? SevenZipPath { get; init; }

    /// <summary>Optional maximum volume size in bytes. Supported for 7z archives; zero means one file.</summary>
    public long VolumeSizeBytes { get; init; }

    /// <summary>Makes a self-extracting .exe (7z only, one file): see <see cref="SelfExtractor"/>.</summary>
    public bool SelfExtracting { get; init; }

    /// <summary>7-Zip's extractor program for <see cref="SelfExtracting"/>. Null means the copy shipped beside Arca.</summary>
    public string? SfxModulePath { get; init; }

    public bool RarSolid { get; init; } = true;
    public int RarRecoveryRecordPercent { get; init; } = 5;
    public string? RarPath { get; init; }
}

public sealed class CreateResult
{
    public string ArchivePath { get; set; } = "";
    public int FilesAdded { get; set; }
    public long BytesAdded { get; set; }
    public List<SkippedEntry> Skipped { get; } = new();
}

/// <summary>
/// Makes new archives from files and folders. The archive is written to a temporary file next to its final
/// place and only renamed into place once complete, so a failure or a cancel never leaves a half-written archive.
/// Links (shortcuts to folders, junctions, symlinks) are skipped, not followed, so a folder can't pull in
/// files from elsewhere on the PC or loop forever.
/// </summary>
public static class ArchiveWriter
{
    public static string Extension(CreateFormat format) => format switch
    {
        CreateFormat.Tar => ".tar",
        CreateFormat.TarGz => ".tar.gz",
        CreateFormat.TarBz2 => ".tar.bz2",
        CreateFormat.TarZst => ".tar.zst",
        CreateFormat.Zst => ".zst",
        CreateFormat.SevenZip => ".7z",
        CreateFormat.Zipx => ".zipx",
        CreateFormat.Rar => ".rar",
        _ => ".zip",
    };

    public static string DisplayName(CreateFormat format) => format switch
    {
        CreateFormat.Tar => "TAR",
        CreateFormat.TarGz => "TAR.GZ",
        CreateFormat.TarBz2 => "TAR.BZ2",
        CreateFormat.TarZst => "TAR.ZST",
        CreateFormat.Zst => "ZST (one file)",
        CreateFormat.SevenZip => "7Z",
        CreateFormat.Zipx => "ZIPX (LZMA)",
        CreateFormat.Rar => "RAR5",
        _ => "ZIP",
    };

    /// <summary>Whether <paramref name="format"/> can take a password.</summary>
    public static bool SupportsPassword(CreateFormat format) => format is CreateFormat.Zip or CreateFormat.SevenZip;

    /// <summary>
    /// A sensible archive name for these items: the single item's name, or the folder they share
    /// ("Photos" for two files in C:\Photos), plus the format's extension.
    /// </summary>
    public static string SuggestName(IReadOnlyList<string> sources, CreateFormat format)
    {
        string stem;
        if (sources.Count == 1)
        {
            var only = Path.TrimEndingDirectorySeparator(sources[0]);
            // A .zst keeps no name inside, so "notes.txt.zst" is what tells Arca (and zstd) to unpack "notes.txt".
            stem = Directory.Exists(only) ? Path.GetFileName(only)
                : format == CreateFormat.Zst ? Path.GetFileName(only)
                : Path.GetFileNameWithoutExtension(only);
        }
        else
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(sources[0]));
            stem = string.IsNullOrEmpty(parent) ? "Archive" : Path.GetFileName(parent);
        }
        if (string.IsNullOrWhiteSpace(stem)) stem = "Archive";
        return stem + Extension(format);
    }

    /// <summary>
    /// Creates <paramref name="archivePath"/> from <paramref name="sources"/> (files and folders). Each item goes in under its
    /// own name, folders with everything inside them. Unreadable files and links are skipped and listed in the result.
    /// </summary>
    /// <exception cref="IOException">The archive already exists (and <see cref="CreateOptions.Overwrite"/> is off), or can't be written.</exception>
    /// <exception cref="OperationCanceledException">Cancelled; nothing is left behind.</exception>
    public static CreateResult Create(
        string archivePath,
        IReadOnlyList<string> sources,
        CreateOptions? options = null,
        IProgress<ExtractProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new CreateOptions();
        if (sources.Count == 0) throw new ArgumentException("Choose at least one file or folder.", nameof(sources));
        bool encrypted = !string.IsNullOrEmpty(options.Password);
        if (options.VolumeSizeBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Volume size cannot be negative.");
        if (options.VolumeSizeBytes > 0 && options.Format != CreateFormat.SevenZip)
            throw new ArgumentException("Split volumes are currently supported for 7Z archives only; RAR volume support is planned separately.", nameof(options));
        if (options.VolumeSizeBytes > 0 && options.VolumeSizeBytes < 1024 * 1024)
            throw new ArgumentException("Choose a volume size of at least 1 MB.", nameof(options));
        if (options.RarRecoveryRecordPercent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(options), "RAR recovery record size must be between 0 and 100 percent.");
        if (encrypted && !SupportsPassword(options.Format))
            throw new ArgumentException($"{DisplayName(options.Format)} archives can't have a password. Choose ZIP or 7Z.", nameof(options));

        var target = Path.GetFullPath(archivePath);
        if (options.SelfExtracting && SelfExtractor.WhyNot(options, target) is { } whyNot)
            throw new ArgumentException(whyNot, nameof(options));
        if (File.Exists(target) && !options.Overwrite)
            throw new IOException($"{Path.GetFileName(target)} already exists.");
        if (Directory.Exists(target))
            throw new IOException($"There is a folder called {Path.GetFileName(target)} there.");

        var plan = Plan(sources, target, cancellationToken, out var skipped);
        if (options.Format == CreateFormat.Zst && (plan.Count != 1 || sources.Count != 1 || !File.Exists(sources[0])))
            throw new ArgumentException("A .zst holds one file. For several files or a folder, choose TAR.ZST.", nameof(options));
        var result = new CreateResult { ArchivePath = target };
        result.Skipped.AddRange(skipped);

        var folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, "." + Path.GetFileName(target) + "." + Guid.NewGuid().ToString("N")[..8] + ".arca-tmp");

        try
        {
            if (options.Format == CreateFormat.Rar)
            {
                result.ArchivePath = RarCli.Create(options.RarPath ?? RarCli.FindExecutable(), target, options, plan, result, progress, cancellationToken);
                return result;
            }

            if (options.Format == CreateFormat.SevenZip || encrypted)
            {
                SevenZipCli.Create(options.SevenZipPath ?? SevenZipCli.DefaultPath, temp, options, plan, result, progress, cancellationToken);
                if (options.SelfExtracting)
                {
                    var exe = temp + ".exe";
                    try
                    {
                        SelfExtractor.Build(options.SfxModulePath ?? SelfExtractor.DefaultModulePath, temp, exe, cancellationToken);
                        File.Move(exe, target, overwrite: options.Overwrite);
                    }
                    finally
                    {
                        TryDelete(exe);
                        TryDelete(temp);
                    }
                    result.ArchivePath = target;
                }
                else if (options.VolumeSizeBytes > 0)
                {
                    result.ArchivePath = ArchiveVolumeWriter.Split(temp, target, options.VolumeSizeBytes, cancellationToken);
                    TryDelete(temp);
                }
                else
                {
                    File.Move(temp, target, overwrite: options.Overwrite);
                    result.ArchivePath = target;
                }
                return result;
            }

            // The library copies a whole file in one go: watching its reads shows progress inside a big file, and lets Cancel stop it there.
            long totalBytes = plan.Sum(p => SevenZipCli.SafeLength(p.File));
            var ticker = new ProgressTicker(progress, totalBytes, plan.Count);
            Stream Watch(FileStream file, string entryName)
            {
                long read = 0;
                return new WatchedStream(file, cancellationToken, n => ticker.Report(entryName, result.FilesAdded, result.BytesAdded + (read += n)));
            }

            if (options.Format == CreateFormat.Zst)
            {
                var (file, entryName) = plan[0];
                var info = new FileInfo(file);
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var input = Watch(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), entryName))
                using (var compressed = Zstandard.Compress(output, options.Level, input.Length))
                {
                    var buffer = new byte[81920];
                    int n;
                    while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        compressed.Write(buffer, 0, n);
                    }
                }
                result.FilesAdded = 1;
                result.BytesAdded = info.Length;
                progress?.Report(new ExtractProgress(entryName, 1, info.Length, totalBytes, plan.Count));
                // (A file that changed size while being read makes Zstandard refuse to finish: the error stops the run.)
                File.Move(temp, target, overwrite: options.Overwrite);
                return result;
            }

            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zstd = options.Format == CreateFormat.TarZst ? Zstandard.Compress(output, options.Level) : null)
            using (var writer = OpenWriter(zstd ?? output, options))
            {
                foreach (var (file, entryName) in plan)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Stream input;
                    FileInfo info;
                    try
                    {
                        info = new FileInfo(file);
                        input = Watch(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), entryName);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Locked or no permission: nothing was written for it yet, so the archive stays whole.
                        result.Skipped.Add(new SkippedEntry(file, ex.Message));
                        continue;
                    }

                    // A read failing part-way through would leave a broken entry, so that stops the whole run
                    // (and the temporary file is removed) instead of being skipped.
                    using (input)
                        writer.Write(entryName, input, info.LastWriteTime);
                    result.FilesAdded++;
                    result.BytesAdded += info.Length;
                    progress?.Report(new ExtractProgress(entryName, result.FilesAdded, result.BytesAdded, totalBytes, plan.Count));
                }
            }

            File.Move(temp, target, overwrite: options.Overwrite);
            return result;
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            // Closing a half-written .zst fails in its own way, which would hide that this was only Cancel.
            if (ex is not OperationCanceledException) cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    /// <summary>Works out every file to add and the name it gets inside the archive. Nothing is opened yet.</summary>
    internal static List<(string File, string EntryName)> Plan(
        IReadOnlyList<string> sources, string archivePath, CancellationToken cancellationToken, out List<SkippedEntry> skipped)
    {
        skipped = new List<SkippedEntry>();
        var plan = new List<(string, string)>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var archiveFull = Path.GetFullPath(archivePath);

        foreach (var raw in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));

            if (IsLink(source))
            {
                skipped.Add(new SkippedEntry(source, "it is a link (shortcut, junction or symlink), so it isn't followed"));
                continue;
            }

            if (File.Exists(source))
            {
                if (string.Equals(source, archiveFull, StringComparison.OrdinalIgnoreCase)) continue;
                plan.Add((source, Unique(Path.GetFileName(source), usedNames)));
            }
            else if (Directory.Exists(source))
            {
                var top = Unique(Path.GetFileName(source), usedNames);
                AddFolder(source, top, plan, skipped, archiveFull, cancellationToken);
            }
            else
            {
                skipped.Add(new SkippedEntry(source, "it no longer exists"));
            }
        }
        return plan;
    }

    private static void AddFolder(
        string folder, string entryPrefix, List<(string, string)> plan, List<SkippedEntry> skipped, string archiveFull, CancellationToken ct)
    {
        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateFileSystemEntries(folder).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipped.Add(new SkippedEntry(folder, ex.Message));
            return;
        }

        foreach (var child in children)
        {
            ct.ThrowIfCancellationRequested();
            var name = entryPrefix + "/" + Path.GetFileName(child);
            if (IsLink(child))
            {
                skipped.Add(new SkippedEntry(child, "it is a link (shortcut, junction or symlink), so it isn't followed"));
            }
            else if (Directory.Exists(child))
            {
                AddFolder(child, name, plan, skipped, archiveFull, ct);
            }
            else if (!string.Equals(Path.GetFullPath(child), archiveFull, StringComparison.OrdinalIgnoreCase))
            {
                plan.Add((child, name));
            }
        }
    }

    private static bool IsLink(string path)
    {
        try
        {
            // LinkTarget is set for symlinks and junctions, but not for OneDrive's cloud files and folders,
            // which are also "reparse points" and must still be added.
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // the caller finds out when it tries to read it
        }
    }

    /// <summary>"a.txt", then "a (1).txt", "a (2).txt"... when two chosen items share a name.</summary>
    private static string Unique(string name, HashSet<string> used)
    {
        if (used.Add(name)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 1; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (used.Add(candidate)) return candidate;
        }
    }

    private static IWriter OpenWriter(Stream output, CreateOptions options)
    {
        if (options.Format is CreateFormat.Zip or CreateFormat.Zipx)
        {
            // ZIPX has one LZMA setting here: Fast, Normal and Maximum are the same, only Store differs.
            var compressedType = options.Format == CreateFormat.Zipx ? CompressionType.LZMA : CompressionType.Deflate;
            var compressionType = options.Level == PackLevel.Store ? CompressionType.None : compressedType;
            var zip = new ZipWriterOptions(compressionType) { UseZip64 = true };
            if (compressionType == CompressionType.Deflate)
            {
                zip.CompressionLevel = (int)(options.Level switch
                {
                    PackLevel.Fast => SharpCompress.Compressors.Deflate.CompressionLevel.BestSpeed,
                    PackLevel.Maximum => SharpCompress.Compressors.Deflate.CompressionLevel.BestCompression,
                    _ => SharpCompress.Compressors.Deflate.CompressionLevel.Default,
                });
            }
            return new ZipWriter(output, zip);
        }

        var compression = options.Format switch
        {
            CreateFormat.TarGz => CompressionType.GZip,
            CreateFormat.TarBz2 => CompressionType.BZip2,
            _ => CompressionType.None,   // TAR.ZST: the caller has wrapped the output in Zstandard already
        };
        // Leave the Zstandard stream open: it is closed after the TAR's end, which finishes the compressed file.
        return new TarWriter(output, new TarWriterOptions(compression, finalizeArchiveOnClose: true) { LeaveStreamOpen = options.Format == CreateFormat.TarZst });
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
