namespace Arca.Core;

/// <summary>Recovers readable entries from a damaged archive into a new ZIP file. The source is never modified.</summary>
public sealed class ArchiveRepairResult
{
    public required string ArchivePath { get; init; }
    public int FilesRecovered { get; init; }
    public long BytesRecovered { get; init; }
    public List<SkippedEntry> Skipped { get; } = new();
}

/// <summary>
/// Salvages files whose data can still be read and whose stored checksum matches. It deliberately writes a new ZIP:
/// damaged source formats are not rewritten in place, and the original remains available for another recovery attempt.
/// </summary>
public static class ArchiveRepairService
{
    public static ArchiveRepairResult RepairToZip(
        string sourcePath,
        string outputPath,
        string? password = null,
        IProgress<ExtractProgress>? progress = null,
        CancellationToken cancellationToken = default,
        SafetyLimits? limits = null)
    {
        limits ??= SafetyLimits.Default;
        var source = Path.GetFullPath(sourcePath);
        var output = Path.GetFullPath(outputPath);

        if (!string.Equals(Path.GetExtension(output), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The recovered archive must have a .zip extension.", nameof(outputPath));
        if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a different file for the recovered archive.");
        if (File.Exists(output) || Directory.Exists(output))
            throw new IOException($"A file or folder already exists at {output}.");

        var listing = ArchiveService.List(source, password, limits);
        if (listing.Parts.Any(p => string.Equals(Path.GetFullPath(p), output, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The recovered archive cannot replace one of the source archive's parts.");

        var test = ArchiveService.Test(source, password, progress, cancellationToken, limits);
        cancellationToken.ThrowIfCancellationRequested();
        if (test.AbortReason is not null)
            throw new IOException("Recovery stopped for safety: " + test.AbortReason);

        var rejected = new HashSet<string>(
            test.Failed.Concat(test.Skipped).Select(x => x.Path).Concat(test.Unverified),
            StringComparer.OrdinalIgnoreCase);
        var candidates = listing.Entries
            .Where(e => !e.IsDirectory && e.UnsafeReason is null && !rejected.Contains(e.Path))
            .ToList();

        if (candidates.Count == 0)
            throw new InvalidOperationException(test.Skipped.Count > 0
                ? "No readable files were found. Password-protected entries need the correct password before they can be recovered."
                : "No undamaged, safe files could be recovered.");

        var staging = Path.Combine(Path.GetTempPath(), "Arca-repair-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var extraction = ArchiveService.Extract(source, staging, new ExtractOptions
            {
                SmartFolder = false,
                Overwrite = OverwriteMode.Overwrite,
                PropagateMarkOfTheWeb = false,
                Password = password,
                Only = candidates.Select(e => e.Path).ToArray(),
                Limits = limits,
            }, progress, cancellationToken);

            if (!extraction.Completed)
                throw new IOException("Recovery stopped for safety: " + extraction.AbortReason);

            var topLevel = Directory.EnumerateFileSystemEntries(extraction.Destination).ToList();
            if (topLevel.Count == 0)
                throw new InvalidOperationException("The archive entries passed the test but none could be extracted.");

            cancellationToken.ThrowIfCancellationRequested();
            var created = ArchiveWriter.Create(output, topLevel, new CreateOptions
            {
                Format = CreateFormat.Zip,
                Level = PackLevel.Normal,
            }, progress, cancellationToken);

            var result = new ArchiveRepairResult
            {
                ArchivePath = created.ArchivePath,
                FilesRecovered = created.FilesAdded,
                BytesRecovered = created.BytesAdded,
            };
            result.Skipped.AddRange(test.Failed);
            result.Skipped.AddRange(test.Unverified.Select(path => new SkippedEntry(path, CouldNotVerify.Reason(1))));
            result.Skipped.AddRange(test.Skipped);
            result.Skipped.AddRange(extraction.Skipped);
            result.Skipped.AddRange(created.Skipped);
            return result;
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
