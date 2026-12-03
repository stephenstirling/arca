using System.Text.Json;

namespace Arca.Core;

/// <summary>
/// Converts an archive listing into small, safe search documents. This is the shared projection consumed by
/// Windows Search integration and other clients such as Porta; it does not maintain a second search index.
/// </summary>
public static class ArchiveSearchService
{
    public const int DefaultMaxDocuments = 100_000;
    public const int AbsoluteMaxDocuments = 1_000_000;
    private static readonly JsonSerializerOptions ExportJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// Creates one document for each safe file in an archive. Directory entries and unsafe paths are omitted.
    /// Text extraction is deliberately separate: indexing metadata must never decompress every file implicitly.
    /// </summary>
    public static IReadOnlyList<ArchiveSearchDocument> CreateDocuments(
        ArchiveListing listing,
        int maxDocuments = DefaultMaxDocuments)
    {
        ArgumentNullException.ThrowIfNull(listing);
        if (maxDocuments is < 1 or > AbsoluteMaxDocuments)
            throw new ArgumentOutOfRangeException(nameof(maxDocuments), $"The limit must be between 1 and {AbsoluteMaxDocuments:N0}.");

        var archivePath = Path.GetFullPath(listing.ArchivePath);
        var documents = new List<ArchiveSearchDocument>(Math.Min(listing.Entries.Count, maxDocuments));

        foreach (var entry in listing.Entries)
        {
            if (documents.Count >= maxDocuments) break;
            if (entry.IsDirectory || !string.IsNullOrWhiteSpace(entry.UnsafeReason)) continue;

            var entryPath = NormalizeEntryPath(entry.Path);
            if (entryPath.Length == 0) continue;

            var name = entryPath[(entryPath.LastIndexOf('/') + 1)..];
            if (name.Length == 0) continue;

            documents.Add(new ArchiveSearchDocument
            {
                Id = archivePath + "::" + entryPath,
                ArchivePath = archivePath,
                ArchiveName = Path.GetFileName(archivePath),
                EntryPath = entryPath,
                Name = name,
                Extension = Path.GetExtension(name),
                Format = ArchiveFormats.DisplayName(listing.Format),
                Size = Math.Max(0, entry.Size),
                CompressedSize = Math.Max(0, entry.CompressedSize),
                LastModified = entry.LastModified,
                ArchiveSize = Math.Max(0, listing.ArchiveSize),
            });
        }

        return documents;
    }

    /// <summary>
    /// Serializes the bounded metadata projection as the versioned JSON contract used by external indexers.
    /// No entry contents are extracted or decompressed.
    /// </summary>
    public static string SerializeExport(ArchiveListing listing, int maxDocuments = DefaultMaxDocuments)
    {
        ArgumentNullException.ThrowIfNull(listing);
        return JsonSerializer.Serialize(new ArchiveSearchExport
        {
            SchemaVersion = 1,
            ArchivePath = Path.GetFullPath(listing.ArchivePath),
            Format = ArchiveFormats.DisplayName(listing.Format),
            Entries = CreateDocuments(listing, maxDocuments),
        }, ExportJsonOptions);
    }

    private static string NormalizeEntryPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':') || normalized.Contains('\0')) return string.Empty;
        if (normalized.Split('/').Any(part => part is "" or "." or "..")) return string.Empty;
        return normalized;
    }
}

/// <summary>Versioned search-export envelope.</summary>
public sealed record ArchiveSearchExport
{
    public int SchemaVersion { get; init; }
    public required string ArchivePath { get; init; }
    public required string Format { get; init; }
    public required IReadOnlyList<ArchiveSearchDocument> Entries { get; init; }
}

/// <summary>
/// A metadata-only search result for a file inside an archive. Id is stable for the same archive path and entry path.
/// </summary>
public sealed record ArchiveSearchDocument
{
    public required string Id { get; init; }
    public required string ArchivePath { get; init; }
    public required string ArchiveName { get; init; }
    public required string EntryPath { get; init; }
    public required string Name { get; init; }
    public required string Extension { get; init; }
    public required string Format { get; init; }
    public long Size { get; init; }
    public long CompressedSize { get; init; }
    public DateTime? LastModified { get; init; }
    public long ArchiveSize { get; init; }
}
