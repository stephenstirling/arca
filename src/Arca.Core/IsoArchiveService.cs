using System.IO;
using DiscUtils;
using DiscUtils.Iso9660;
using DiscUtils.Udf;

namespace Arca.Core;

/// <summary>Read-only ISO/UDF filesystem operations. Disc images are filesystems, not SharpCompress archives.</summary>
internal static class IsoArchiveService
{
    private sealed record Entry(string Path, bool IsDirectory, long Size, DateTime? Modified);

    private static DiscFileSystem Open(string path, FileStream stream)
    {
        stream.Position = 0;
        if (UdfReader.Detect(stream))
        {
            stream.Position = 0;
            return new UdfReader(stream);
        }

        stream.Position = 0;
        if (CDReader.Detect(stream))
        {
            stream.Position = 0;
            return new CDReader(stream, joliet: true, hideVersions: true);
        }

        throw new InvalidDataException("The image does not contain a supported ISO 9660 or UDF filesystem.");
    }

    private static FileStream OpenImage(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    private static List<Entry> Enumerate(DiscFileSystem fs, int maxEntries, out bool tooMany)
    {
        var entries = new List<Entry>();
        var pending = new Stack<(DiscDirectoryInfo Directory, string Prefix)>();
        pending.Push((fs.Root, ""));
        tooMany = false;

        while (pending.Count > 0)
        {
            var (directory, prefix) = pending.Pop();
            foreach (var child in directory.GetDirectories())
            {
                var name = string.IsNullOrEmpty(prefix) ? child.Name : prefix + "/" + child.Name;
                entries.Add(new Entry(name, true, 0, child.LastWriteTimeUtc));
                if (entries.Count > maxEntries) { tooMany = true; return entries.Take(maxEntries).ToList(); }
                pending.Push((child, name));
            }

            foreach (var file in directory.GetFiles())
            {
                var name = string.IsNullOrEmpty(prefix) ? file.Name : prefix + "/" + file.Name;
                entries.Add(new Entry(name, false, file.Length, file.LastWriteTimeUtc));
                if (entries.Count > maxEntries) { tooMany = true; return entries.Take(maxEntries).ToList(); }
            }
        }

        return entries;
    }

    internal static ArchiveListing List(string archivePath, SafetyLimits limits)
    {
        using var stream = OpenImage(archivePath);
        using var fs = Open(archivePath, stream);
        var entries = Enumerate(fs, limits.MaxEntries, out var tooMany);
        var mapped = entries.Select(e => new ArchiveEntryInfo(
            e.Path, e.IsDirectory, e.Size, e.Size, false, e.Modified,
            EntryPathGuard.CheckName(e.Path, out _), 0)).ToList();

        var warnings = new List<ArchiveWarning>
        {
            new("no-checksums", "ISO/UDF filesystems do not provide a per-file CRC-32 in the directory listing. Test reads every file to detect I/O and filesystem errors, but cannot compare archive checksums.")
        };
        if (tooMany)
            warnings.Add(new ArchiveWarning("too-many-entries", $"This image holds more than {limits.MaxEntries:N0} entries. Only the first {limits.MaxEntries:N0} are shown, and extracting it will stop at that limit."));

        var unsafeEntries = mapped.Where(e => e.UnsafeReason is not null).ToList();
        if (unsafeEntries.Count > 0)
            warnings.Add(new ArchiveWarning("unsafe-path", $"{unsafeEntries.Count:N0} entries have names that cannot safely be extracted on Windows."));

        return new ArchiveListing
        {
            ArchivePath = archivePath,
            Format = ArchiveFormat.Iso,
            Entries = mapped,
            Warnings = warnings,
            ArchiveSize = stream.Length,
            Parts = [archivePath],
        };
    }

    /// <summary>Opens the image to read pictures one by one. Its file stays open until this is disposed.</summary>
    internal static JumpReader OpenForJumping(string archivePath, SafetyLimits limits)
    {
        var stream = OpenImage(archivePath);
        try
        {
            var fs = Open(archivePath, stream);
            var known = Enumerate(fs, limits.MaxEntries, out _).Where(e => !e.IsDirectory && EntryPathGuard.CheckName(e.Path, out _) is null)
                .Select(e => ArchivePaths.Normalize(e.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new JumpReader(
                (path, maxFile, token) =>
                {
                    if (!known.Contains(path)) throw new FileNotFoundException("The image has no such file.");
                    using var input = fs.OpenFile(ToDiscPath(path), FileMode.Open, FileAccess.Read);
                    return ArchiveService.ReadWhole(input, maxFile, token);
                },
                () => { fs.Dispose(); stream.Dispose(); });
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static bool NeedsWrapperFolder(string archivePath)
    {
        using var stream = OpenImage(archivePath);
        using var fs = Open(archivePath, stream);
        var roots = fs.Root.GetFileSystemInfos();
        return roots.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
    }

    internal static ExtractResult Extract(
        string archivePath, string destinationFolder, ExtractOptions options,
        IProgress<ExtractProgress>? progress, CancellationToken cancellationToken)
    {
        using var stream = OpenImage(archivePath);
        using var fs = Open(archivePath, stream);
        var entries = Enumerate(fs, options.Limits.MaxEntries, out var tooMany);
        var root = Path.GetFullPath(destinationFolder);
        if (options.Only is null && options.SmartFolder && NeedsWrapperFolderFromEntries(entries))
            root = ArchiveService.UniquePath(Path.Combine(root, Path.GetFileNameWithoutExtension(archivePath)));
        Directory.CreateDirectory(root);

        var result = new ExtractResult { Destination = root };
        var only = EntrySelection.From(options.Only);
        var strip = ArchivePaths.Normalize(options.StripPrefix);
        var mark = options.PropagateMarkOfTheWeb ? MarkOfTheWeb.Read(archivePath) : null;
        var buffer = new byte[81920];
        long total = 0;
        int extracted = 0;
        var ticker = new ProgressTicker(progress);

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalized = ArchivePaths.Normalize(entry.Path);
            if (only?.Contains(normalized) == false) continue;

            var target = entry.Path;
            if (strip.Length > 0 && ArchivePaths.IsUnder(normalized, strip))
            {
                if (normalized.Length == strip.Length) continue;
                target = normalized[(strip.Length + 1)..];
            }

            if (!EntryPathGuard.TryResolve(root, target, out var fullPath, out var problem))
            {
                result.Skipped.Add(new SkippedEntry(entry.Path, problem));
                continue;
            }

            if (entry.IsDirectory)
            {
                try { Directory.CreateDirectory(fullPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { result.Skipped.Add(new SkippedEntry(entry.Path, ex.Message)); }
                continue;
            }

            var renamed = false;
            if (File.Exists(fullPath))
            {
                if (options.Overwrite == OverwriteMode.Skip)
                {
                    result.Skipped.Add(new SkippedEntry(entry.Path, "a file with that name already exists"));
                    continue;
                }
                if (options.Overwrite == OverwriteMode.Rename)
                {
                    fullPath = ArchiveService.UniquePath(fullPath);
                    renamed = true;
                }
            }

            string? temporaryPath = null;
            try
            {
                var directory = Path.GetDirectoryName(fullPath)!;
                Directory.CreateDirectory(directory);
                temporaryPath = Path.Combine(directory, $".arca-{Guid.NewGuid():N}.tmp");
                using (var input = fs.OpenFile(ToDiscPath(entry.Path), FileMode.Open, FileAccess.Read))
                using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    int n;
                    while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var next = total + n;
                        if (next > options.Limits.MaxTotalBytes ||
                            (next >= options.Limits.MinBytesForRatioCheck && stream.Length > 0 &&
                             (double)next / stream.Length > options.Limits.MaxRatio))
                        {
                            result.AbortReason = next > options.Limits.MaxTotalBytes
                                ? $"Stopped: the image contains more than {ArchiveService.FormatBytes(options.Limits.MaxTotalBytes)} of files."
                                : $"Stopped: the output is more than {options.Limits.MaxRatio:N0} times the size of the image.";
                            break;
                        }
                        output.Write(buffer, 0, n);
                        total = next;
                        ticker.Report(entry.Path, extracted, total);
                    }
                }

                result.BytesWritten = total;
                if (result.AbortReason is not null) break;
                if (entry.Modified is DateTime modified)
                {
                    try { File.SetLastWriteTime(temporaryPath, modified); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { }
                }
                if (mark is not null) MarkOfTheWeb.Apply(temporaryPath, mark);
                File.Move(temporaryPath, fullPath, overwrite: options.Overwrite == OverwriteMode.Overwrite);
                temporaryPath = null;
                result.FilesExtracted++;
                if (renamed) result.Renamed++;
                extracted++;
                progress?.Report(new ExtractProgress(entry.Path, extracted, total));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result.Skipped.Add(new SkippedEntry(entry.Path, ex.Message));
            }
            finally
            {
                if (temporaryPath is not null)
                {
                    try { File.Delete(temporaryPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        if (tooMany && result.AbortReason is null)
            result.AbortReason = $"Stopped: the image holds more than {options.Limits.MaxEntries:N0} entries.";
        return result;
    }

    private static bool NeedsWrapperFolderFromEntries(IReadOnlyList<Entry> entries) =>
        entries.Select(e => e.Path.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();

    internal static TestResult Test(
        string archivePath, IProgress<ExtractProgress>? progress,
        CancellationToken cancellationToken, SafetyLimits limits)
    {
        using var stream = OpenImage(archivePath);
        using var fs = Open(archivePath, stream);
        var entries = Enumerate(fs, limits.MaxEntries, out var tooMany);
        var result = new TestResult();
        var ticker = new ProgressTicker(progress);
        var buffer = new byte[81920];
        long total = 0;

        foreach (var entry in entries.Where(e => !e.IsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var input = fs.OpenFile(ToDiscPath(entry.Path), FileMode.Open, FileAccess.Read);
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var next = total + n;
                    if (next > limits.MaxTotalBytes ||
                        (next >= limits.MinBytesForRatioCheck && stream.Length > 0 &&
                         (double)next / stream.Length > limits.MaxRatio))
                    {
                        result.AbortReason = "Stopped: the image exceeded the configured extraction safety limits.";
                        result.BytesRead = total;
                        return result;
                    }
                    total = next;
                    ticker.Report(entry.Path, result.FilesOk + result.Failed.Count, total);
                }
                result.FilesOk++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result.Failed.Add(new SkippedEntry(entry.Path, ex.Message));
            }
            result.BytesRead = total;
            progress?.Report(new ExtractProgress(entry.Path, result.FilesOk + result.Failed.Count, total));
        }

        if (tooMany) result.AbortReason = $"Stopped: the image holds more than {limits.MaxEntries:N0} entries.";
        return result;
    }

    private static string ToDiscPath(string path) => path.Replace('/', (char)92);

}
