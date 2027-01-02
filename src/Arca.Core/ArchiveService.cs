using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Common.Rar;
using SharpCompress.Readers;

namespace Arca.Core;

/// <summary>
/// Lists, extracts and tests archives. Nothing the archive says is trusted: names go through <see cref="EntryPathGuard"/>,
/// sizes are counted from the bytes actually read (not the sizes in the headers), and the limits in
/// <see cref="SafetyLimits"/> stop a run that is turning into a zip bomb.
/// </summary>
public static class ArchiveService
{
    /// <summary>Reads the table of contents without extracting anything, and collects safety warnings.</summary>
    /// <exception cref="NotSupportedException">The file isn't an archive Arca can read (the message says why).</exception>
    public static ArchiveListing List(string archivePath, string? password = null, SafetyLimits? limits = null)
    {
        limits ??= SafetyLimits.Default;
        var (set, format) = RequireReadable(archivePath);
        if (format == ArchiveFormat.Iso) return IsoArchiveService.List(archivePath, limits);
        if (format == ArchiveFormat.Cab) return CabArchiveService.List(archivePath, limits);
        var archiveLength = set.TotalLength;

        var entries = new List<ArchiveEntryInfo>();
        var warnings = new List<ArchiveWarning>();
        bool tooMany = false;

        // Entries are only looked at here, never opened; for a .tar.gz the reader steps over each file's data.
        var isSolid = WalkAskingForPassword(set, format, password, (e, open) =>
        {
            if (entries.Count >= limits.MaxEntries) { tooMany = true; return false; }
            var name = EntryName(e, set);
            var unsafeReason = EntryPathGuard.CheckName(name, out _);
            entries.Add(new ArchiveEntryInfo(name, e.IsDirectory, e.Size, e.CompressedSize, e.IsEncrypted, e.LastModifiedTime, unsafeReason, StoredCrc(e)));
            return true;
        }, limits, readsData: false);

        if (tooMany)
            warnings.Add(new ArchiveWarning("too-many-entries", $"This archive holds more than {limits.MaxEntries:N0} entries. Only the first {limits.MaxEntries:N0} are shown, and extracting it will stop at that limit."));

        if (format == ArchiveFormat.Ace)
            warnings.Add(new ArchiveWarning("legacy-ace", "ACE is a legacy archive format. Arca can only extract ACE files that were stored without compression, and applies the same safety checks as for other archives."));

        var unsafeEntries = entries.Where(e => e.UnsafeReason is not null).ToList();
        if (unsafeEntries.Count > 0)
            warnings.Add(new ArchiveWarning("unsafe-path",
                $"{unsafeEntries.Count:N0} {(unsafeEntries.Count == 1 ? "entry has" : "entries have")} an unsafe name and will not be extracted. For example \"{unsafeEntries[0].Path}\": {unsafeEntries[0].UnsafeReason}."));

        int encrypted = entries.Count(e => e.IsEncrypted);
        if (encrypted > 0)
            warnings.Add(new ArchiveWarning("encrypted", $"{encrypted:N0} {(encrypted == 1 ? "entry is" : "entries are")} password-protected."));

        long declaredTotal = entries.Where(e => !e.IsDirectory).Sum(e => Math.Max(0, e.Size));
        if (declaredTotal > limits.MaxTotalBytes)
            warnings.Add(new ArchiveWarning("too-large", $"This archive says it unpacks to {FormatBytes(declaredTotal)}, more than the {FormatBytes(limits.MaxTotalBytes)} limit."));
        else if (declaredTotal >= limits.MinBytesForRatioCheck && archiveLength > 0 && (double)declaredTotal / archiveLength > limits.MaxRatio)
            warnings.Add(new ArchiveWarning("high-ratio", $"This {FormatBytes(archiveLength)} archive says it unpacks to {FormatBytes(declaredTotal)}. That is a typical zip bomb pattern."));

        return new ArchiveListing
        {
            ArchivePath = archivePath,
            Format = format,
            Entries = entries,
            Warnings = warnings,
            IsSolid = isSolid,
            ArchiveSize = archiveLength,
            Parts = set.Parts,
        };
    }

    /// <summary>
    /// Extracts the archive (or the entries in <see cref="ExtractOptions.Only"/>) into <paramref name="destinationFolder"/>,
    /// or a new folder inside it (see <see cref="ExtractOptions.SmartFolder"/>).
    /// Unsafe or password-protected entries are skipped and reported in the result, not thrown.
    /// A safety limit stops the run and sets <see cref="ExtractResult.AbortReason"/>.
    /// </summary>
    /// <exception cref="NotSupportedException">The file isn't an archive Arca can read.</exception>
    /// <exception cref="OperationCanceledException">Cancelled through <paramref name="cancellationToken"/>.</exception>
    public static ExtractResult Extract(
        string archivePath,
        string destinationFolder,
        ExtractOptions? options = null,
        IProgress<ExtractProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ExtractOptions();
        var limits = options.Limits;
        var (set, format) = RequireReadable(archivePath);
        if (format == ArchiveFormat.Iso)
            return IsoArchiveService.Extract(archivePath, destinationFolder, options, progress, cancellationToken);
        if (format == ArchiveFormat.Cab)
            return CabArchiveService.Extract(archivePath, destinationFolder, options, progress, cancellationToken);

        var archiveLength = set.TotalLength;
        var mark = options.PropagateMarkOfTheWeb ? MarkOfTheWeb.Read(archivePath) : null;
        var only = EntrySelection.From(options.Only);
        var strip = ArchivePaths.Normalize(options.StripPrefix);

        var root = Path.GetFullPath(destinationFolder);
        if (only is null && options.SmartFolder && NeedsWrapperFolder(set, format, options.Password))
            root = UniquePath(Path.Combine(root, WrapperFolderName(set)));
        Directory.CreateDirectory(root);

        var result = new ExtractResult { Destination = root };
        var buffer = new byte[81920];
        var meter = new Meter(limits, archiveLength);
        var ticker = new ProgressTicker(progress);
        var rar5 = ReadRar5Checksums(set, format, options.Password, limits, cancellationToken);
        int seen = 0;

        // Returns false to stop the whole run.
        bool Handle(IEntry entry, Func<Stream> open)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (++seen > limits.MaxEntries)
            {
                result.AbortReason = $"Stopped: the archive holds more than {limits.MaxEntries:N0} entries.";
                return false;
            }

            var name = EntryName(entry, set);
            var normalized = ArchivePaths.Normalize(name);
            if (only?.Contains(normalized) == false) return true;

            // Writing a selection from inside a folder: drop that folder's path from the front.
            var target = name;
            if (strip.Length > 0 && ArchivePaths.IsUnder(normalized, strip))
            {
                if (normalized.Length == strip.Length) return true; // the folder itself
                target = normalized[(strip.Length + 1)..];
            }

            if (!EntryPathGuard.TryResolve(root, target, out var fullPath, out var problem))
            {
                result.Skipped.Add(new SkippedEntry(name, problem));
                return true;
            }

            if (entry.IsDirectory)
            {
                try { Directory.CreateDirectory(fullPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.Skipped.Add(new SkippedEntry(name, ex.Message));
                }
                return true;
            }

            if (LinkProblem(entry, format) is { } link)
            {
                result.Skipped.Add(new SkippedEntry(name, link));
                return true;
            }

            if (entry.IsEncrypted && string.IsNullOrEmpty(options.Password))
            {
                result.Skipped.Add(new SkippedEntry(name, "it is password-protected and no password was given"));
                return true;
            }

            var renamed = false;
            if (File.Exists(fullPath))
            {
                if (options.Overwrite == OverwriteMode.Skip)
                {
                    result.Skipped.Add(new SkippedEntry(name, "a file with that name already exists"));
                    return true;
                }
                if (options.Overwrite == OverwriteMode.Rename)
                {
                    fullPath = UniquePath(fullPath);
                    renamed = true;
                }
            }

            string? temporaryPath = null;
            var extracted = false;
            try
            {
                var directory = Path.GetDirectoryName(fullPath)!;
                Directory.CreateDirectory(directory);

                // Always write beside the destination, then move into place only after the entry is complete.
                // In Overwrite mode this keeps the old file intact if reading, writing, or cancellation fails.
                temporaryPath = Path.Combine(directory, $".arca-{Guid.NewGuid():N}.tmp");
                string? abort = null;
                var check = rar5?.Start(normalized, entry.IsEncrypted);
                uint crc = Crc32.Seed;
                long length = 0;
                using (var input = open())
                using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    int n;
                    while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        abort = meter.Add(n);
                        if (abort is not null) break;
                        output.Write(buffer, 0, n);
                        length += n;
                        crc = Crc32.Update(crc, buffer.AsSpan(0, n));
                        check?.Update(buffer.AsSpan(0, n));
                        ticker.Report(name, result.FilesExtracted, meter.Total);
                    }
                }
                result.BytesWritten = meter.Total;

                if (abort is not null)
                {
                    result.AbortReason = abort;
                    return false;
                }
                if (ChecksumProblem(entry, format, Crc32.Finish(crc), length, check, out bool unverified) is { } damage) throw new InvalidDataException(damage);

                if (entry.LastModifiedTime is DateTime modified)
                {
                    try { File.SetLastWriteTime(temporaryPath, modified); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { }
                }
                if (mark is not null) MarkOfTheWeb.Apply(temporaryPath, mark);

                // File.Move on the same volume commits the completed temporary file. Without overwrite,
                // a destination created by another process in the meantime is never silently replaced.
                File.Move(temporaryPath, fullPath, overwrite: options.Overwrite == OverwriteMode.Overwrite);
                temporaryPath = null;

                result.FilesExtracted++;
                if (renamed) result.Renamed++;
                if (unverified) result.Unverified.Add(name);
                extracted = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (StalledArchiveException ex)
            {
                result.AbortReason = "Stopped: " + ex.Message;
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A damaged or wrong-password entry: skip it, say why, and leave any prior destination untouched.
                result.Skipped.Add(new SkippedEntry(name, Reason(ex, entry, format)));
            }
            finally
            {
                if (temporaryPath is not null) TryDelete(temporaryPath);
            }
            // Report only after the extraction try/catch: a faulty progress listener must not make a
            // successfully committed file appear in the result's skipped list.
            if (extracted) progress?.Report(new ExtractProgress(name, result.FilesExtracted, result.BytesWritten));
            return true;
        }

        try
        {
            WalkAskingForPassword(set, format, options.Password, Handle, limits, passwordIsSuspect: false, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (result.FilesExtracted > 0 && ex is InvalidDataException or NotSupportedException or EndOfStreamException)
        {
            // Say that some files did come out, and where they are, instead of only that it failed.
            result.AbortReason = "Stopped: " + ex.Message;
        }
        if (only is null && rar5?.MissingFiles is { } missing) result.Skipped.Add(new SkippedEntry(Path.GetFileName(archivePath), missing));
        return result;
    }

    /// <summary>
    /// Reads every file through without writing anything, and compares each one's CRC-32 with the one stored in the
    /// archive (when the format stores one). The same size and zip-bomb limits apply as for extracting.
    /// </summary>
    /// <exception cref="NotSupportedException">The file isn't an archive Arca can read.</exception>
    /// <exception cref="OperationCanceledException">Cancelled through <paramref name="cancellationToken"/>.</exception>
    public static TestResult Test(
        string archivePath,
        string? password = null,
        IProgress<ExtractProgress>? progress = null,
        CancellationToken cancellationToken = default,
        SafetyLimits? limits = null)
    {
        limits ??= SafetyLimits.Default;
        var (set, format) = RequireReadable(archivePath);
        if (format == ArchiveFormat.Iso)
            return IsoArchiveService.Test(archivePath, progress, cancellationToken, limits);
        if (format == ArchiveFormat.Cab)
            return CabArchiveService.Test(archivePath, progress, cancellationToken, limits);

        var meter = new Meter(limits, set.TotalLength);
        var ticker = new ProgressTicker(progress);
        var result = new TestResult();
        var rar5 = ReadRar5Checksums(set, format, password, limits, cancellationToken);
        var buffer = new byte[81920];
        int seen = 0;

        bool Handle(IEntry entry, Func<Stream> open)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++seen > limits.MaxEntries)
            {
                result.AbortReason = $"Stopped: the archive holds more than {limits.MaxEntries:N0} entries.";
                return false;
            }
            if (entry.IsDirectory) return true;

            var name = EntryName(entry, set);
            if (LinkProblem(entry, format) is { } link)
            {
                result.Skipped.Add(new SkippedEntry(name, link));
                return true;
            }
            if (entry.IsEncrypted && string.IsNullOrEmpty(password))
            {
                result.Skipped.Add(new SkippedEntry(name, "it is password-protected and no password was given"));
                return true;
            }

            try
            {
                var check = rar5?.Start(ArchivePaths.Normalize(name), entry.IsEncrypted);
                uint crc = Crc32.Seed;
                long length = 0;
                using (var input = open())
                {
                    int n;
                    while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var abort = meter.Add(n);
                        if (abort is not null)
                        {
                            result.BytesRead = meter.Total;
                            result.AbortReason = abort;
                            return false;
                        }
                        length += n;
                        crc = Crc32.Update(crc, buffer.AsSpan(0, n));
                        check?.Update(buffer.AsSpan(0, n));
                        ticker.Report(name, result.FilesRead, meter.Total);
                    }
                }
                result.BytesRead = meter.Total;
                crc = Crc32.Finish(crc);

                if (ChecksumProblem(entry, format, crc, length, check, out bool unverified) is { } damage)
                    result.Failed.Add(new SkippedEntry(name, damage));
                else if (unverified)
                    result.Unverified.Add(name);
                else
                    result.FilesOk++;
            }
            catch (OperationCanceledException) { throw; }
            catch (StalledArchiveException ex)
            {
                result.AbortReason = "Stopped: " + ex.Message;
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result.Failed.Add(new SkippedEntry(name, Reason(ex, entry, format)));
            }

            progress?.Report(new ExtractProgress(name, result.FilesRead, result.BytesRead));
            return true;
        }

        WalkAskingForPassword(set, format, password, Handle, limits, passwordIsSuspect: false, cancellationToken: cancellationToken);
        if (rar5?.MissingFiles is { } missing) result.Failed.Add(new SkippedEntry(Path.GetFileName(archivePath), missing));
        return result;
    }

    /// <summary>
    /// Reads the files in <paramref name="only"/> into memory, writing nothing to disk: for showing password-protected
    /// pictures. The same checks and limits apply as for extracting. Not for ISO and CAB, which have no passwords.
    /// </summary>
    public static MemoryResult ReadIntoMemory(
        string archivePath, IReadOnlyCollection<string> only, string? password, SafetyLimits limits, CancellationToken cancellationToken = default)
    {
        var wanted = only.Select(ArchivePaths.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new MemoryResult();
        result.AbortReason = ReadEach(archivePath, wanted.Contains, (path, name, content, problem) =>
        {
            if (content is not null) result.Files[path] = content;
            else result.Skipped.Add(new SkippedEntry(name, problem!));
            return true;
        }, password, limits, long.MaxValue, cancellationToken);
        return result;
    }

    /// <summary>
    /// Goes through the archive once and hands over the files <paramref name="wanted"/> says yes to, each read into
    /// memory. Returns why it stopped early, if it did.
    /// </summary>
    /// <param name="got">Path, name as stored, then the content, or null and what was wrong. Return false to stop.</param>
    /// <param name="maxFile">A file longer than this is not kept: it comes with <see cref="TooLong"/> as its problem.</param>
    internal static string? ReadEach(
        string archivePath, Func<string, bool> wanted, Func<string, string, byte[]?, string?, bool> got, string? password,
        SafetyLimits limits, long maxFile, CancellationToken cancellationToken)
    {
        var (set, format) = RequireReadable(archivePath);
        if (format is ArchiveFormat.Iso or ArchiveFormat.Cab) throw new NotSupportedException("ISO and CAB files are read in another way.");
        string? abortReason = null;
        int handedOver = 0;
        var meter = new Meter(limits, set.TotalLength);
        var rar5 = ReadRar5Checksums(set, format, password, limits, cancellationToken);
        var buffer = new byte[81920];
        int seen = 0;

        bool Handle(IEntry entry, Func<Stream> open)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++seen > limits.MaxEntries)
            {
                abortReason = $"Stopped: the archive holds more than {limits.MaxEntries:N0} entries.";
                return false;
            }
            var name = EntryName(entry, set);
            var normalized = ArchivePaths.Normalize(name);
            if (entry.IsDirectory || !wanted(normalized)) return true;

            var problem = EntryPathGuard.CheckName(name, out _) ?? LinkProblem(entry, format)
                ?? (entry.IsEncrypted && string.IsNullOrEmpty(password) ? "it is password-protected and no password was given" : null);
            if (problem is not null)
                return got(normalized, name, null, problem);

            try
            {
                var check = rar5?.Start(normalized, entry.IsEncrypted);
                uint crc = Crc32.Seed;
                var content = new MemoryStream();
                using (var input = open())
                {
                    int n;
                    while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (meter.Add(n) is { } abort)
                        {
                            abortReason = abort;
                            return false;
                        }
                        if (content.Length + n > maxFile) return got(normalized, name, null, TooLong);
                        content.Write(buffer, 0, n);
                        crc = Crc32.Update(crc, buffer.AsSpan(0, n));
                        check?.Update(buffer.AsSpan(0, n));
                    }
                }
                if (ChecksumProblem(entry, format, Crc32.Finish(crc), content.Length, check, out _) is { } damage) throw new InvalidDataException(damage);
                handedOver++;
                return got(normalized, name, content.ToArray(), null);
            }
            catch (OperationCanceledException) { throw; }
            catch (StalledArchiveException ex)
            {
                abortReason = "Stopped: " + ex.Message;
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return got(normalized, name, null, Reason(ex, entry, format));
            }
        }

        try
        {
            WalkAskingForPassword(set, format, password, Handle, limits, passwordIsSuspect: false, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (handedOver > 0 && ex is InvalidDataException or NotSupportedException or EndOfStreamException)
        {
            abortReason = "Stopped: " + ex.Message;
        }
        return abortReason;
    }

    internal const string TooLong = "it is too long";

    /// <summary>
    /// Opens an archive whose files can be read in any order (see <see cref="ThumbnailPlan.CanJump"/>), to read pictures
    /// one by one. The archive's file stays open until this is disposed.
    /// </summary>
    internal static JumpReader OpenForJumping(string archivePath, string? password, SafetyLimits limits, CancellationToken cancellationToken)
    {
        var (set, format) = RequireReadable(archivePath);
        if (format == ArchiveFormat.Iso) return IsoArchiveService.OpenForJumping(archivePath, limits);
        Stream? stream = set.Kind is VolumeKind.Split or VolumeKind.Single ? OpenWhole(set) : null;
        IArchive? archive = null;
        StallGuard? guard = null;
        try
        {
            var options = new ReaderOptions { Password = password };
            archive = stream is null ? ArchiveFactory.OpenArchive(set.OpenPath, options) : ArchiveFactory.OpenArchive(stream, options);
            if (archive.Type == ArchiveType.Rar) guard = new StallGuard(limits.MaxStall, cancellationToken);
            var opened = (archive, stream, guard);
            var rar5 = ReadRar5Checksums(set, format, password, limits, cancellationToken);
            var entries = new Dictionary<string, IEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries.Take(limits.MaxEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = EntryName(entry, set);
                if (!entry.IsDirectory && EntryPathGuard.CheckName(name, out _) is null && LinkProblem(entry, format) is null)
                    entries.TryAdd(ArchivePaths.Normalize(name), entry);
            }

            byte[]? Read(string path, long maxFile, CancellationToken token)
            {
                if (!entries.TryGetValue(path, out var entry)) throw new FileNotFoundException("The archive has no such file.");
                Stream OpenEntry() => ((IArchiveEntry)entry).OpenEntryStream();
                using var input = guard is null ? OpenEntry() : guard.Wrap(OpenEntry, entry.Size);
                if (ReadWhole(input, maxFile, token) is not { } content) return null;
                var check = rar5?.Start(ArchivePaths.Normalize(path), entry.IsEncrypted);
                check?.Update(content);
                return ChecksumProblem(entry, format, Crc32.Compute(content), content.Length, check, out _) is { } damage ? throw new InvalidDataException(damage) : content;
            }

            void Close()
            {
                bool abandoned = opened.guard?.Abandoned == true;
                opened.guard?.Dispose();
                if (!abandoned) opened.archive.Dispose();   // see WalkRar
                opened.stream?.Dispose();
            }
            return new JumpReader(Read, Close);
        }
        catch
        {
            guard?.Dispose();
            archive?.Dispose();
            stream?.Dispose();
            throw;
        }
    }

    /// <summary>Null when there is more than <paramref name="maxFile"/> bytes, counted as they come.</summary>
    internal static byte[]? ReadWhole(Stream input, long maxFile, CancellationToken cancellationToken)
    {
        var content = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (content.Length + n > maxFile) return null;
            content.Write(buffer, 0, n);
        }
        return content.ToArray();
    }

    /// <summary>The CRC-32 the archive stores for a file, or 0 when it has none (or SharpCompress can't say).</summary>
    private static long StoredCrc(IEntry entry)
    {
        try { return entry.Crc ?? 0; }
        catch (Exception ex) when (ex is ArgumentNullException or InvalidOperationException) { return 0; }   // an encrypted RAR5 in parts
    }

    private static Rar5Checksums? ReadRar5Checksums(VolumeSet set, ArchiveFormat format, string? password, SafetyLimits limits, CancellationToken cancellationToken)
    {
        if (format != ArchiveFormat.Rar5) return null;
        var parts = set.Kind is VolumeKind.Split or VolumeKind.Single
            ? [() => OpenWhole(set)]
            : set.Parts.Select(p => (Func<Stream>)(() => new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read)));
        return Rar5Checksums.Read(parts, password, limits.MaxEntries, cancellationToken);
    }

    /// <summary>Compares what was read with the stored checksum. Null when it matches, or when there is nothing to compare.</summary>
    /// <param name="unverified">Set for a password-protected RAR5 file with nothing to compare: the user must be told.</param>
    private static string? ChecksumProblem(IEntry entry, ArchiveFormat format, uint crc, long length, Rar5Checksums.FileCheck? rar5, out bool unverified)
    {
        unverified = false;
        if (format is ArchiveFormat.Rar4 or ArchiveFormat.Rar5 && length < entry.Size && entry.Size != long.MaxValue)   // MaxValue: the archive doesn't say
            return "only part of it could be read: the file is damaged";

        // SharpCompress checks a RAR5 file itself, except when a password protects it: Rar5Checksums does that.
        if (format == ArchiveFormat.Rar5)
        {
            var verdict = rar5?.Finish(crc);
            unverified = verdict == Rar5Checksums.Verdict.CannotTell;
            return verdict != Rar5Checksums.Verdict.Bad ? null
                : entry.IsEncrypted ? "the password is wrong, or the file is damaged" : "it is password-protected in a way Arca can't extract yet";
        }
        if (format == ArchiveFormat.Rar4 && entry.VolumeIndexFirst != entry.VolumeIndexLast) return null;

        var stored = (uint)StoredCrc(entry);
        if (stored == 0) return null;
        if (format == ArchiveFormat.Ace) stored = ~stored;   // ACE stores the CRC-32 with every bit reversed
        if (stored != crc && entry.IsEncrypted) return "the password is wrong, or the file is damaged";
        return stored == crc ? null : $"its checksum doesn't match (stored {stored:X8}, read {crc:X8}): the file is damaged";
    }

    /// <summary>
    /// Why an entry that only points to another file isn't extracted, or null for a real file. Read as an ordinary file,
    /// a link comes out empty or holding something else, with no error.
    /// </summary>
    private static string? LinkProblem(IEntry entry, ArchiveFormat format)
    {
        const int typeBits = 0xF000, linkType = 0xA000, windowsLink = 0x400;
        bool tar = format is ArchiveFormat.Tar or ArchiveFormat.Gzip or ArchiveFormat.Bzip2 or ArchiveFormat.Xz or ArchiveFormat.Zstd;
        if (tar)
        {
            if (string.IsNullOrEmpty(entry.LinkTarget)) return null;
            // The library expects such a link's data next and so misreads what follows it.
            var after = entry.Size > 0 ? ". Files after it may be missing" : "";
            return $"it is a link to {entry.LinkTarget}, and Arca doesn't extract links{after}";
        }

        const string problem = "it is a link to another file, and Arca doesn't extract links";
        if (entry is RarEntry { IsRedir: true }) return problem;
        if (format is not (ArchiveFormat.Zip or ArchiveFormat.SevenZip or ArchiveFormat.Rar4 or ArchiveFormat.Rar5)) return null;

        // ZIP and 7z keep the Unix file type in the upper half; RAR made on Unix keeps it in the lower half.
        int attributes = entry.Attrib ?? 0;
        bool rar = format is ArchiveFormat.Rar4 or ArchiveFormat.Rar5;
        int unixMode = rar ? attributes : attributes >> 16;
        if ((unixMode & typeBits) == linkType) return problem;
        return entry.Size == 0 && (attributes & windowsLink) != 0 ? problem : null;
    }

    /// <summary>Says in plain words why one file couldn't be read. SharpCompress's own messages are meant for programmers.</summary>
    private static string Reason(Exception ex, IEntry entry, ArchiveFormat format)
    {
        if (format == ArchiveFormat.Ace && ex.Message.StartsWith("CompressionMethod", StringComparison.Ordinal))
            return "it is compressed, and Arca can only extract ACE files stored without compression";
        if (ex is NotSupportedException or NotImplementedException
            || ex.Message.Contains("cannot currently read", StringComparison.Ordinal)
            || ex.Message.Contains("does not support", StringComparison.Ordinal))
            return entry.IsEncrypted ? "it is password-protected in a way Arca can't extract yet" : "it is packed in a way Arca can't extract yet";
        if (!IsLibraryError(ex)) return ex.Message;
        return entry.IsEncrypted
            ? "the password is wrong, or the file is damaged"
            : $"it is damaged, or packed in a way Arca can't extract yet ({ex.Message.TrimEnd('.')})";
    }

    /// <summary>An error from reading the archive itself, as opposed to a full disk, a missing file or Arca's own messages.</summary>
    private static bool IsLibraryError(Exception ex) =>
        ex.GetType().Assembly == typeof(ReaderOptions).Assembly
        || ex is System.Security.Cryptography.CryptographicException or IndexOutOfRangeException or NullReferenceException or ArgumentException
            or InvalidOperationException or ArithmeticException or InvalidCastException or EndOfStreamException;

    /// <summary>
    /// Calls <paramref name="handle"/> for each entry in archive order until it returns false. Returns whether the
    /// archive is solid. GZip, BZip2, XZ and Zstandard are read as a stream, which is also what finds the TAR inside a .tar.gz
    /// (opened as an archive, it would look like one big .tar file).
    /// </summary>
    private static bool Walk(VolumeSet set, ArchiveFormat format, ReaderOptions readerOptions, Func<IEntry, Func<Stream>, bool> handle,
        SafetyLimits limits, bool readsData, CancellationToken cancellationToken)
    {
        if (format == ArchiveFormat.Zstd && !Zstandard.HoldsTar(() => OpenWhole(set), set.BaseName))
        {
            // A plain .zst: one file, named after the archive, the way a plain .gz is.
            long declared;
            using (var header = OpenWhole(set)) declared = Zstandard.DeclaredSize(header);
            var modified = File.GetLastWriteTime(set.OpenPath);
            handle(new Zstandard.SingleFileEntry("", declared, modified), () => Zstandard.Decompress(OpenWhole(set)));
            return false;
        }

        if (format is ArchiveFormat.Gzip or ArchiveFormat.Bzip2 or ArchiveFormat.Xz or ArchiveFormat.Zstd)
        {
            // Watched, so that Cancel also works while the library skips over a big file to reach a wanted one.
            Stream Open() => new WatchedStream(CompressedFile.Decompress(format, OpenWhole(set)), cancellationToken);
            if (format != ArchiveFormat.Zstd && !CompressedFile.HoldsTar(Open, set.BaseName))
            {
                IEntry file;
                using (var compressed = OpenWhole(set)) file = CompressedFile.SingleFile(format, compressed, File.GetLastWriteTime(set.OpenPath));
                handle(file, Open);
                return false;
            }

            using var data = Open();
            using var tar = ReaderFactory.OpenReader(data, readerOptions);
            while (tar.MoveToNextEntry())
            {
                if (!handle(tar.Entry, () => tar.OpenEntryStream())) return false;
            }
            // Read on past the last file: a download cut short there is only noticed at the end of the compressed data.
            var rest = new byte[81920];
            for (int total = 0, n; total < 16 * 1024 * 1024 && (n = data.Read(rest, 0, rest.Length)) > 0; total += n)
                cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        if (format == ArchiveFormat.Ace)
        {
            using var stream = OpenWhole(set);
            using var streamReader = ReaderFactory.OpenReader(stream, readerOptions);
            while (streamReader.MoveToNextEntry())
            {
                if (!handle(streamReader.Entry, () => new ReadOnStream(streamReader.OpenEntryStream()))) break;
            }
            return false;
        }

        // Arca opens the file itself rather than handing SharpCompress the path: when the archive fails to open
        // (a wrong password, a damaged header) SharpCompress's own handle would stay open until garbage collection,
        // locking the file against 7-Zip and Explorer.
        if (set.Kind is VolumeKind.Split or VolumeKind.Single)
        {
            using var stream = new WatchedStream(OpenWhole(set), cancellationToken);
            return Walk(ArchiveFactory.OpenArchive(stream, readerOptions), handle, limits, readsData, cancellationToken);
        }

        // RAR volumes and spanned ZIPs: SharpCompress finds the other parts itself from the one it is given.
        return Walk(ArchiveFactory.OpenArchive(set.OpenPath, readerOptions), handle, limits, readsData, cancellationToken);
    }

    /// <summary>The archive as one stream: the file itself, or all the pieces of a split archive end to end.</summary>
    private static Stream OpenWhole(VolumeSet set) => set.Kind == VolumeKind.Split
        ? new ConcatenatedStream(set.Parts)
        : new FileStream(set.OpenPath, FileMode.Open, FileAccess.Read, FileShare.Read);

    /// <summary>
    /// Goes through the entries for an archive whose
    /// file names may themselves be encrypted (7z made with "encrypt file names", RAR with -hp): nothing can be listed
    /// without the password, so that becomes a <see cref="PasswordRequiredException"/> the caller can ask about.
    /// </summary>
    /// <param name="passwordIsSuspect">
    /// Treat any failure with a password given as a wrong password. Only right while listing, where a wrong key garbles
    /// the names; while extracting, a full disk would otherwise be reported as a wrong password.
    /// </param>
    private static bool WalkAskingForPassword(
        VolumeSet set, ArchiveFormat format, string? password, Func<IEntry, Func<Stream>, bool> handle,
        SafetyLimits limits, bool passwordIsSuspect = true, bool readsData = true, CancellationToken cancellationToken = default)
    {
        try
        {
            return Walk(set, format, new ReaderOptions { Password = password }, handle, limits, readsData, cancellationToken);
        }
        catch (OutOfMemoryException ex)
        {
            // A tiny crafted 7z or xz can ask for gigabytes. Nothing was allocated, so Arca can carry on: report it like other damage.
            throw new InvalidDataException("This archive asks for more memory than there is. It is damaged, or made to crash the program that opens it.", ex);
        }
        catch (CryptographicException) when (format == ArchiveFormat.Ace)
        {
            // Asking for a password would only end in calling the right one wrong.
            throw new NotSupportedException("Arca can't open password-protected ACE archives yet.");
        }
        catch (MultiVolumeExtractionException ex)
        {
            throw new NotSupportedException("This archive is in several parts, in a way Arca can't read yet.", ex);
        }
        catch (CryptographicException) when (string.IsNullOrEmpty(password))
        {
            throw new PasswordRequiredException(wrongPassword: false);
        }
        catch (Exception ex) when (passwordIsSuspect && !string.IsNullOrEmpty(password) && ex is not (OutOfMemoryException or OperationCanceledException or MissingPartException or FileNotFoundException or UnauthorizedAccessException))
        {
            // Names decrypted with the wrong key come out as nonsense headers, which fail in assorted ways
            // (some of SharpCompress's exception types aren't even public). A password is only ever passed here
            // after the archive asked for one, so the password is the likely culprit.
            throw new PasswordRequiredException(wrongPassword: true, ex);
        }
        catch (Exception ex) when (IsLibraryError(ex) && ex.GetType() != typeof(InvalidOperationException) && ex is not (ArgumentException or OperationCanceledException))
        {
            // Not the two general ones above: they can also come from the caller's own code, and must reach it unchanged.
            throw new InvalidDataException(string.IsNullOrEmpty(password)
                ? $"This archive is damaged, or made in a way Arca can't read yet. ({ex.Message.TrimEnd('.')})"
                : "Arca couldn't read this archive with that password. The password is wrong, or the archive is damaged or protected in a way Arca can't read yet.", ex);
        }
    }

    /// <param name="readsData">False when only names and sizes are wanted: then nothing is unpacked, not even in a solid archive.</param>
    private static bool Walk(IArchive archive, Func<IEntry, Func<Stream>, bool> handle, SafetyLimits limits, bool readsData, CancellationToken cancellationToken)
    {
        if (archive.Type == ArchiveType.Rar && readsData) return WalkRar(archive, handle, limits, cancellationToken);

        using var closing = archive;
        if (archive.IsSolid && readsData)
        {
            // Solid archives must be read front to back; jumping to single entries would re-unpack everything before them.
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                bool opened = false;
                Stream Open() { opened = true; return new ReadOnStream(reader.OpenEntryStream()); }
                if (!handle(reader.Entry, Open)) break;
                if (!opened && !reader.Entry.IsDirectory) ReadPast(Open);   // left to itself, the reader would stop at damage here too
            }
        }
        else
        {
            foreach (var entry in archive.Entries)
            {
                var current = entry;
                if (!handle(current, () => current.OpenEntryStream())) break;
            }
        }
        return archive.IsSolid;
    }

    /// <summary>Unpacks a RAR through a <see cref="StallGuard"/>: a hostile one can otherwise hang Arca for ever.</summary>
    private static bool WalkRar(IArchive archive, Func<IEntry, Func<Stream>, bool> handle, SafetyLimits limits, CancellationToken cancellationToken)
    {
        using var guard = new StallGuard(limits.MaxStall, cancellationToken);
        IReader? reader = null;
        try
        {
            if (!archive.IsSolid)
            {
                foreach (var entry in archive.Entries)
                {
                    var current = entry;
                    if (!handle(current, () => guard.Wrap(current.OpenEntryStream, current.Size))) break;
                }
                return false;
            }

            reader = guard.Run(archive.ExtractAllEntries);
            while (guard.Run(reader.MoveToNextEntry))
            {
                bool opened = false;
                Stream Open() { opened = true; return guard.Wrap(() => new ReadOnStream(reader.OpenEntryStream()), reader.Entry.Size); }
                if (!handle(reader.Entry, Open)) break;
                if (!opened && !reader.Entry.IsDirectory) ReadPast(Open);
            }
            return true;
        }
        finally
        {
            // Disposing gives the reader's buffers back for reuse, which an abandoned thread may still be writing to.
            if (!guard.Abandoned)
            {
                reader?.Dispose();
                archive.Dispose();
            }
        }
    }

    /// <summary>
    /// A file in an archive that is read front to back. Closing one that failed makes SharpCompress refuse every file after
    /// it, also those the damage doesn't touch. So a failed one is left alone; the reader cleans up at the end. Files after
    /// it are only kept when they pass the same checks as any other.
    /// </summary>
    private sealed class ReadOnStream(Stream inner) : Stream
    {
        private bool _failed;

        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return inner.Read(buffer, offset, count); }
            catch { _failed = true; throw; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_failed) inner.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// The next file in a solid RAR needs this one unpacked first. Left to itself the reader does that in one go, which
    /// for a big file could take minutes and look like a stall, so it is done here block by block.
    /// </summary>
    private static void ReadPast(Func<Stream> open)
    {
        var block = new byte[81920];
        try
        {
            using var skipped = open();
            while (skipped.Read(block, 0, block.Length) > 0) { }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException or StalledArchiveException))
        {
            // Nobody asked for this file, so its damage isn't reported; files after it fail by themselves if they need it.
        }
    }

    /// <summary>Counts bytes coming out and says when a size or ratio limit is crossed.</summary>
    private sealed class Meter
    {
        private readonly SafetyLimits _limits;
        private readonly long _archiveLength;

        public Meter(SafetyLimits limits, long archiveLength)
        {
            _limits = limits;
            _archiveLength = archiveLength;
        }

        public long Total { get; private set; }

        /// <summary>Adds <paramref name="n"/> bytes; returns why to stop, or null to carry on (the bytes are counted only when it returns null).</summary>
        public string? Add(int n)
        {
            long next = Total + n;
            if (next > _limits.MaxTotalBytes)
                return $"Stopped: the archive unpacks to more than {FormatBytes(_limits.MaxTotalBytes)}.";
            if (next >= _limits.MinBytesForRatioCheck && _archiveLength > 0 && (double)next / _archiveLength > _limits.MaxRatio)
                return $"Stopped: the output is more than {_limits.MaxRatio:N0} times the size of the archive, which looks like a zip bomb.";
            Total = next;
            return null;
        }
    }

    /// <summary>Whether <paramref name="path"/> is an archive (or a part of one) that Arca can open.</summary>
    public static bool CanOpen(string path)
    {
        try
        {
            RequireReadable(path);
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static (VolumeSet Set, ArchiveFormat Format) RequireReadable(string archivePath)
    {
        var set = Volumes.Find(archivePath);
        var format = Detect(set);
        if (format == ArchiveFormat.Unknown)
            throw new NotSupportedException(ThumbnailPlan.MayBePicture(archivePath)
                ? "This is a picture, not an archive. Double-click it in File Explorer to see it, or use Add in Arca to pack it into an archive."
                : "Arca doesn't recognize this file as an archive.");
        if (!ArchiveFormats.CanRead(format))
            throw new NotSupportedException($"{ArchiveFormats.DisplayName(format)} archives aren't supported yet.");
        return (set, format);
    }

    private static ArchiveFormat Detect(VolumeSet set)
    {
        switch (set.Kind)
        {
            case VolumeKind.ZipSpanned:
                // The .zip of a spanned set is its last part and usually starts mid-file, without the ZIP signature.
                return ArchiveFormat.Zip;
            case VolumeKind.Split:
                using (var stream = new ConcatenatedStream(set.Parts))
                    return FormatDetector.Detect(stream, set.BaseName);
            default:
                return FormatDetector.DetectFile(set.OpenPath);
        }
    }

    /// <summary>Single-file formats like .gz can come without a stored name; use the archive's own name minus its extension.</summary>
    private static string EntryName(IEntry entry, VolumeSet set)
    {
        var key = entry.Key;
        return string.IsNullOrEmpty(key) ? Path.GetFileNameWithoutExtension(set.BaseName) : key;
    }

    private static bool NeedsWrapperFolder(VolumeSet set, ArchiveFormat format, string? password)
    {
        if (format == ArchiveFormat.Iso) return IsoArchiveService.NeedsWrapperFolder(set.OpenPath);
        if (format == ArchiveFormat.Cab) return CabArchiveService.NeedsWrapperFolder(set.OpenPath);
        var topLevel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        WalkAskingForPassword(set, format, password, (entry, _) =>
        {
            var key = entry.Key;
            if (string.IsNullOrEmpty(key)) return true;
            var first = key.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (first is null || first == ".") return true;
            topLevel.Add(first);
            return topLevel.Count <= 1;   // two different top-level names is enough to know
        }, SafetyLimits.Default, passwordIsSuspect: false, readsData: false);
        return topLevel.Count > 1;
    }

    /// <summary>
    /// A new folder beside the archive, named after it ("photos.zip" → "photos", "photos (1)" if that exists), for
    /// "Extract to a folder". The folder is not created.
    /// </summary>
    public static string OwnFolderFor(string archivePath)
    {
        var set = Volumes.Find(archivePath);
        return UniquePath(Path.Combine(Path.GetDirectoryName(set.OpenPath)!, WrapperFolderName(set)));
    }

    private static string WrapperFolderName(VolumeSet set)
    {
        var name = Path.GetFileNameWithoutExtension(set.BaseName);
        if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.', ' ');
        return name.Length == 0 ? "Extracted" : name;
    }

    /// <summary>"name.txt" becomes "name (1).txt", "name (2).txt", ... until nothing has that name.</summary>
    internal static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int i = 1; i < 10_000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        throw new IOException("Couldn't find a free file name.");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }
}
