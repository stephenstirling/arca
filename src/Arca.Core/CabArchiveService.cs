using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Arca.Core;

/// <summary>
/// Reads CAB files through the LGPL-licensed 7-Zip executable already shipped with Arca.
/// 7-Zip supplies the CAB codecs (stored, MSZIP, Quantum and LZX) and follows linked cabinet volumes.
/// Extraction is streamed one member at a time so Arca can enforce its own path and output limits.
/// </summary>
internal static class CabArchiveService
{
    private sealed record CabEntry(
        string Path, string RawPath, bool IsDirectory, long Size, long PackedSize, DateTime? Modified,
        uint Crc, string? UnsafeReason, int? Block);

    private sealed record ReadResult(long Bytes, uint Crc, string? AbortReason);

    private static string SevenZipPath => SevenZipCli.DefaultPath;

    internal static ArchiveListing List(string archivePath, SafetyLimits limits)
    {
        archivePath = Path.GetFullPath(archivePath);
        var entries = ReadEntries(archivePath, limits.MaxEntries, out var tooMany);
        var warnings = new List<ArchiveWarning>();
        if (tooMany)
            warnings.Add(new ArchiveWarning("too-many-entries",
                $"This cabinet holds more than {limits.MaxEntries:N0} entries. Only the first {limits.MaxEntries:N0} are shown, and extracting it will stop at that limit."));

        var unsafeCount = entries.Count(e => e.UnsafeReason is not null);
        if (unsafeCount > 0)
            warnings.Add(new ArchiveWarning("unsafe-path",
                $"{unsafeCount:N0} entries have names that cannot safely be extracted on Windows."));

        bool solid = entries.Where(e => !e.IsDirectory && e.Block.HasValue)
            .GroupBy(e => e.Block!.Value).Any(g => g.Count() > 1);

        return new ArchiveListing
        {
            ArchivePath = archivePath,
            Format = ArchiveFormat.Cab,
            Entries = entries.Select(e => new ArchiveEntryInfo(
                e.Path, e.IsDirectory, e.Size, e.PackedSize, false, e.Modified, e.UnsafeReason, e.Crc)).ToList(),
            Warnings = warnings,
            IsSolid = solid,
            ArchiveSize = new FileInfo(archivePath).Length,
            Parts = [archivePath],
        };
    }

    internal static bool NeedsWrapperFolder(string archivePath)
    {
        var entries = ReadEntries(archivePath, SafetyLimits.Default.MaxEntries, out _);
        return entries.Where(e => !e.IsDirectory)
            .Select(e => e.Path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
            .Where(x => !string.IsNullOrEmpty(x))
            .Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
    }

    internal static ExtractResult Extract(
        string archivePath, string destinationFolder, ExtractOptions options,
        IProgress<ExtractProgress>? progress, CancellationToken cancellationToken)
    {
        archivePath = Path.GetFullPath(archivePath);
        var entries = ReadEntries(archivePath, options.Limits.MaxEntries, out var tooMany);
        var archiveLength = new FileInfo(archivePath).Length;
        var root = Path.GetFullPath(destinationFolder);
        if (options.Only is null && options.SmartFolder && NeedsWrapperFolderFromEntries(entries))
            root = ArchiveService.UniquePath(Path.Combine(root, Path.GetFileNameWithoutExtension(archivePath)));
        Directory.CreateDirectory(root);

        var result = new ExtractResult { Destination = root };
        var ticker = new ProgressTicker(progress);
        var only = EntrySelection.From(options.Only);
        var strip = ArchivePaths.Normalize(options.StripPrefix);
        var mark = options.PropagateMarkOfTheWeb ? MarkOfTheWeb.Read(archivePath) : null;
        var duplicateNames = entries.Where(e => !e.IsDirectory)
            .GroupBy(e => ArchivePaths.Normalize(e.Path), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        long total = 0;

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.IsDirectory) continue;

            var normalized = ArchivePaths.Normalize(entry.Path);
            if (duplicateNames.Contains(normalized))
            {
                result.Skipped.Add(new SkippedEntry(entry.Path, "the cabinet contains multiple files with this name, so the entry is ambiguous"));
                continue;
            }
            if (only?.Contains(normalized) == false) continue;

            var target = normalized;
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
                ReadResult read;
                using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    read = ExtractEntry(archivePath, entry.RawPath, output, bytes =>
                    {
                        var next = total + bytes;
                        if (next > options.Limits.MaxTotalBytes)
                            return $"Stopped: the cabinet contains more than {ArchiveService.FormatBytes(options.Limits.MaxTotalBytes)} of files.";
                        if (next >= options.Limits.MinBytesForRatioCheck && archiveLength > 0 &&
                            (double)next / archiveLength > options.Limits.MaxRatio)
                            return $"Stopped: the output is more than {options.Limits.MaxRatio:N0} times the size of the cabinet.";
                        ticker.Report(entry.Path, result.FilesExtracted, next);
                        return null;
                    }, cancellationToken);
                }

                if (read.AbortReason is not null)
                {
                    result.AbortReason = read.AbortReason;
                    result.BytesWritten = total + read.Bytes;
                    break;
                }
                if (read.Bytes != entry.Size)
                    throw new InvalidDataException($"The extracted size ({read.Bytes:N0} bytes) does not match the cabinet directory ({entry.Size:N0} bytes).");
                if (entry.Crc != 0 && Crc32.Finish(read.Crc) != entry.Crc)
                    throw new InvalidDataException("The extracted file's CRC-32 does not match the cabinet directory.");

                if (entry.Modified is DateTime modified)
                {
                    try { File.SetLastWriteTime(temporaryPath, modified); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { }
                }
                if (mark is not null) MarkOfTheWeb.Apply(temporaryPath, mark);
                File.Move(temporaryPath, fullPath, overwrite: options.Overwrite == OverwriteMode.Overwrite);
                temporaryPath = null;

                total += read.Bytes;
                result.BytesWritten = total;
                result.FilesExtracted++;
                if (renamed) result.Renamed++;
                progress?.Report(new ExtractProgress(entry.Path, result.FilesExtracted, total));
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
            result.AbortReason = $"Stopped: the cabinet holds more than {options.Limits.MaxEntries:N0} entries.";
        return result;
    }

    internal static TestResult Test(
        string archivePath, IProgress<ExtractProgress>? progress,
        CancellationToken cancellationToken, SafetyLimits limits)
    {
        archivePath = Path.GetFullPath(archivePath);
        var entries = ReadEntries(archivePath, limits.MaxEntries, out var tooMany);
        var archiveLength = new FileInfo(archivePath).Length;
        var result = new TestResult();
        var ticker = new ProgressTicker(progress);
        var duplicates = entries.Where(e => !e.IsDirectory)
            .GroupBy(e => ArchivePaths.Normalize(e.Path), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        long total = 0;

        foreach (var entry in entries.Where(e => !e.IsDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (duplicates.Contains(ArchivePaths.Normalize(entry.Path)))
            {
                result.Skipped.Add(new SkippedEntry(entry.Path, "the cabinet contains multiple files with this name, so the entry is ambiguous"));
                continue;
            }

            try
            {
                var read = ExtractEntry(archivePath, entry.RawPath, Stream.Null, bytes =>
                {
                    var next = total + bytes;
                    if (next > limits.MaxTotalBytes)
                        return "Stopped: the cabinet exceeded the configured output-size limit.";
                    if (next >= limits.MinBytesForRatioCheck && archiveLength > 0 &&
                        (double)next / archiveLength > limits.MaxRatio)
                        return "Stopped: the cabinet exceeded the configured expansion-ratio limit.";
                    ticker.Report(entry.Path, result.FilesOk + result.Failed.Count, next);
                    return null;
                }, cancellationToken);

                if (read.AbortReason is not null)
                {
                    result.AbortReason = read.AbortReason;
                    result.BytesRead = total + read.Bytes;
                    return result;
                }
                if (read.Bytes != entry.Size)
                    throw new InvalidDataException($"The extracted size ({read.Bytes:N0} bytes) does not match the cabinet directory ({entry.Size:N0} bytes).");
                if (entry.Crc != 0 && Crc32.Finish(read.Crc) != entry.Crc)
                    throw new InvalidDataException("The file's CRC-32 does not match the cabinet directory.");

                total += read.Bytes;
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

        if (tooMany) result.AbortReason = $"Stopped: the cabinet holds more than {limits.MaxEntries:N0} entries.";
        return result;
    }

    private static bool NeedsWrapperFolderFromEntries(IReadOnlyList<CabEntry> entries) =>
        entries.Where(e => !e.IsDirectory)
            .Select(e => e.Path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
            .Where(x => !string.IsNullOrEmpty(x))
            .Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();

    private static List<CabEntry> ReadEntries(string archivePath, int maxEntries, out bool tooMany)
    {
        var output = RunText(["l", "-slt", "-sccUTF-8", "-bsp0", "-bse2", "-y", archivePath]);
        if (output.ExitCode != 0)
            throw new IOException("7-Zip couldn't read the cabinet directory: " + output.Error);

        var entries = new List<CabEntry>();
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool inEntries = false;
        bool foundTooMany = false;

        void Flush()
        {
            if (!inEntries || !values.TryGetValue("Path", out var path)) { values.Clear(); return; }
            var attributes = values.GetValueOrDefault("Attributes", "");
            bool directory = attributes.Contains('D') || path.EndsWith('/') || path.EndsWith('\\');
            if (entries.Count >= maxEntries) { foundTooMany = true; values.Clear(); return; }
            long size = ParseLong(values.GetValueOrDefault("Size"));
            long packed = ParseLong(values.GetValueOrDefault("Packed Size"));
            uint.TryParse(values.GetValueOrDefault("CRC"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var crc);
            int? block = int.TryParse(values.GetValueOrDefault("Block"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? b : null;
            DateTime? modified = DateTime.TryParse(values.GetValueOrDefault("Modified"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var date) ? date : null;
            var normalized = path.Replace('\\', '/');
            entries.Add(new CabEntry(normalized, path, directory, size, packed, modified, crc,
                EntryPathGuard.CheckName(normalized, out _ ), block));
            values.Clear();
        }

        foreach (var line in output.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.Trim() == "----------")
            {
                Flush();
                inEntries = true;
                continue;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                Flush();
                continue;
            }
            int separator = line.IndexOf(" = ", StringComparison.Ordinal);
            if (separator > 0) values[line[..separator]] = line[(separator + 3)..];
        }
        Flush();
        tooMany = foundTooMany;
        return entries;
    }

    private static long ParseLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    private static ReadResult ExtractEntry(
        string archivePath, string entryPath, Stream output,
        Func<long, string?> limit, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(SevenZipPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = null,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "x", "-so", "-y", "-spd", "-sccUTF-8", "-bse2", archivePath, entryPath })
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new IOException("7-Zip didn't start.");
        using var kill = cancellationToken.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync();
        var buffer = new byte[81920];
        long bytes = 0;
        uint crc = Crc32.Seed;
        string? abort = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = process.StandardOutput.BaseStream.Read(buffer, 0, buffer.Length);
            if (n == 0) break;
            abort = limit(bytes + n);
            if (abort is not null)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                break;
            }
            output.Write(buffer, 0, n);
            crc = Crc32.Update(crc, buffer.AsSpan(0, n));
            bytes += n;
        }

        process.WaitForExit();
        var error = errors.GetAwaiter().GetResult().Trim();
        cancellationToken.ThrowIfCancellationRequested();
        if (abort is not null) return new ReadResult(bytes, crc, abort);
        if (process.ExitCode != 0)
            throw new IOException("7-Zip couldn't extract this cabinet entry" +
                (error.Length > 0 ? ": " + error : $" (exit code {process.ExitCode})."));
        return new ReadResult(bytes, crc, null);
    }

    private static (string Text, string Error, int ExitCode) RunText(IReadOnlyList<string> arguments)
    {
        if (!File.Exists(SevenZipPath))
            throw new IOException("Arca's bundled 7-Zip (7-Zip\\7za.exe) is missing. Reinstall Arca to restore it.");

        var start = new ProcessStartInfo(SevenZipPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("7-Zip didn't start.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult().Trim(), process.ExitCode);
    }
}
