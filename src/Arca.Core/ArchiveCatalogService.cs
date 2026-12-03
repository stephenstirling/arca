using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Arca.Core;

/// <summary>
/// Maintains a persistent, metadata-only catalog of files inside archives. Archive payloads are never extracted.
/// </summary>
public sealed class ArchiveCatalogService
{
    public const int DefaultMaxArchives = 100_000;
    public const int DefaultMaxResults = 500;
    private const int FingerprintBytes = 64 * 1024;

    public async Task<ArchiveCatalogResult> IndexAsync(
        string catalogPath,
        IEnumerable<string> roots,
        ArchiveCatalogOptions? options = null,
        IProgress<ArchiveCatalogProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogPath);
        ArgumentNullException.ThrowIfNull(roots);
        options ??= new ArchiveCatalogOptions();
        ValidateOptions(options);

        var fullCatalogPath = Path.GetFullPath(catalogPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullCatalogPath)!);
        var normalizedRoots = roots.Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(Path.GetFullPath).Distinct(PathComparer).ToArray();
        if (normalizedRoots.Length == 0) throw new ArgumentException("At least one directory root is required.", nameof(roots));
        foreach (var root in normalizedRoots)
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Archive root does not exist: {root}");

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fullCatalogPath, Pooling = false }.ToString());
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);

        var result = new ArchiveCatalogResult();
        var seen = new HashSet<string>(PathComparer);
        var candidates = EnumerateFiles(normalizedRoots, options.ExcludedDirectoryNames, cancellationToken);
        foreach (var path in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (seen.Count >= options.MaxArchives)
            {
                result.LimitReached = true;
                break;
            }

            // Format detection avoids opening ordinary files through the full archive reader.
            ArchiveFormat format;
            try { format = FormatDetector.DetectFile(path); }
            catch (Exception ex) when (IsRecoverable(ex)) { continue; }
            if (!ArchiveFormats.CanRead(format)) continue;

            seen.Add(path);
            result.ArchivesDiscovered++;
            var info = new FileInfo(path);
            string fingerprint;
            try { fingerprint = ComputeFingerprint(path, info.Length, info.LastWriteTimeUtc.Ticks); }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                result.Errors.Add(new ArchiveCatalogError(path, ex.Message));
                continue;
            }

            if (await IsUnchangedAsync(connection, path, info.Length, info.LastWriteTimeUtc.Ticks, fingerprint, cancellationToken))
            {
                result.ArchivesSkipped++;
                progress?.Report(new ArchiveCatalogProgress(path, result.ArchivesDiscovered, result.ArchivesIndexed, result.ArchivesSkipped, result.Errors.Count));
                continue;
            }

            try
            {
                var listing = ArchiveService.List(path);
                var documents = ArchiveSearchService.CreateDocuments(listing, options.MaxDocumentsPerArchive);
                await ReplaceArchiveAsync(connection, path, info.Length, info.LastWriteTimeUtc.Ticks, fingerprint, documents, cancellationToken);
                result.ArchivesIndexed++;
                result.DocumentsIndexed += documents.Count;
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                // Preserve the previous successful snapshot if an updated archive is temporarily unreadable.
                result.Errors.Add(new ArchiveCatalogError(path, ex.Message));
            }

            progress?.Report(new ArchiveCatalogProgress(path, result.ArchivesDiscovered, result.ArchivesIndexed, result.ArchivesSkipped, result.Errors.Count));
        }

        if (!result.LimitReached)
            result.ArchivesRemoved = await RemoveMissingArchivesAsync(connection, normalizedRoots, seen, cancellationToken);

        return result;
    }

    public async Task<IReadOnlyList<ArchiveSearchDocument>> SearchAsync(
        string catalogPath,
        string? query = null,
        string? extension = null,
        int maxResults = DefaultMaxResults,
        CancellationToken cancellationToken = default)
    {
        if (maxResults is < 1 or > 10_000) throw new ArgumentOutOfRangeException(nameof(maxResults));
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(catalogPath), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken, readOnly: true);

        var terms = string.IsNullOrWhiteSpace(query) ? null : $"%{EscapeLike(query.Trim())}%";
        var ext = string.IsNullOrWhiteSpace(extension) ? null : (extension.StartsWith('.') ? extension : "." + extension);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, archive_path, archive_name, entry_path, name, extension, format,
                   size, compressed_size, last_modified, archive_size
            FROM documents
            WHERE ($query IS NULL OR name LIKE $query ESCAPE '\' COLLATE NOCASE
                   OR entry_path LIKE $query ESCAPE '\' COLLATE NOCASE
                   OR archive_name LIKE $query ESCAPE '\' COLLATE NOCASE)
              AND ($extension IS NULL OR extension = $extension COLLATE NOCASE)
            ORDER BY name COLLATE NOCASE, archive_name COLLATE NOCASE
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$query", (object?)terms ?? DBNull.Value);
        command.Parameters.AddWithValue("$extension", (object?)ext ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", maxResults);

        var results = new List<ArchiveSearchDocument>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new ArchiveSearchDocument
            {
                Id = reader.GetString(0), ArchivePath = reader.GetString(1), ArchiveName = reader.GetString(2),
                EntryPath = reader.GetString(3), Name = reader.GetString(4), Extension = reader.GetString(5),
                Format = reader.GetString(6), Size = reader.GetInt64(7), CompressedSize = reader.GetInt64(8),
                LastModified = reader.IsDBNull(9) ? null : DateTime.Parse(reader.GetString(9), null, System.Globalization.DateTimeStyles.RoundtripKind),
                ArchiveSize = reader.GetInt64(10),
            });
        }
        return results;
    }

    private static async Task EnsureSchemaAsync(SqliteConnection connection, CancellationToken token, bool readOnly = false)
    {
        if (readOnly)
        {
            await using var check = connection.CreateCommand();
            check.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='documents';";
            if (await check.ExecuteScalarAsync(token) is null)
                throw new InvalidOperationException("The archive catalog has not been initialized.");
            return;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys=ON;
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS archives (
                path TEXT PRIMARY KEY COLLATE NOCASE,
                size INTEGER NOT NULL,
                last_write_ticks INTEGER NOT NULL,
                fingerprint TEXT NOT NULL,
                indexed_utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS documents (
                id TEXT PRIMARY KEY COLLATE NOCASE,
                archive_path TEXT NOT NULL COLLATE NOCASE,
                archive_name TEXT NOT NULL,
                entry_path TEXT NOT NULL,
                name TEXT NOT NULL,
                extension TEXT NOT NULL,
                format TEXT NOT NULL,
                size INTEGER NOT NULL,
                compressed_size INTEGER NOT NULL,
                last_modified TEXT NULL,
                archive_size INTEGER NOT NULL,
                FOREIGN KEY(archive_path) REFERENCES archives(path) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS ix_documents_name ON documents(name COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS ix_documents_extension ON documents(extension COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS ix_documents_archive ON documents(archive_path COLLATE NOCASE);
            """;
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<bool> IsUnchangedAsync(SqliteConnection connection, string path, long size, long ticks, string fingerprint, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM archives WHERE path=$path COLLATE NOCASE AND size=$size AND last_write_ticks=$ticks AND fingerprint=$fingerprint;";
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$size", size);
        command.Parameters.AddWithValue("$ticks", ticks);
        command.Parameters.AddWithValue("$fingerprint", fingerprint);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    private static async Task ReplaceArchiveAsync(SqliteConnection connection, string path, long size, long ticks, string fingerprint,
        IReadOnlyList<ArchiveSearchDocument> documents, CancellationToken token)
    {
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var archive = connection.CreateCommand())
        {
            archive.Transaction = (SqliteTransaction)transaction;
            archive.CommandText = """
                INSERT INTO archives(path,size,last_write_ticks,fingerprint,indexed_utc)
                VALUES($path,$size,$ticks,$fingerprint,$indexed)
                ON CONFLICT(path) DO UPDATE SET size=excluded.size,last_write_ticks=excluded.last_write_ticks,
                    fingerprint=excluded.fingerprint,indexed_utc=excluded.indexed_utc;
                """;
            archive.Parameters.AddWithValue("$path", path);
            archive.Parameters.AddWithValue("$size", size);
            archive.Parameters.AddWithValue("$ticks", ticks);
            archive.Parameters.AddWithValue("$fingerprint", fingerprint);
            archive.Parameters.AddWithValue("$indexed", DateTimeOffset.UtcNow.ToString("O"));
            await archive.ExecuteNonQueryAsync(token);
        }
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = (SqliteTransaction)transaction;
            delete.CommandText = "DELETE FROM documents WHERE archive_path=$path COLLATE NOCASE;";
            delete.Parameters.AddWithValue("$path", path);
            await delete.ExecuteNonQueryAsync(token);
        }
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText = """
                INSERT INTO documents(id,archive_path,archive_name,entry_path,name,extension,format,size,compressed_size,last_modified,archive_size)
                VALUES($id,$archive,$archiveName,$entry,$name,$extension,$format,$size,$packed,$modified,$archiveSize);
                """;
            foreach (var document in documents)
            {
                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("$id", document.Id);
                insert.Parameters.AddWithValue("$archive", document.ArchivePath);
                insert.Parameters.AddWithValue("$archiveName", document.ArchiveName);
                insert.Parameters.AddWithValue("$entry", document.EntryPath);
                insert.Parameters.AddWithValue("$name", document.Name);
                insert.Parameters.AddWithValue("$extension", document.Extension);
                insert.Parameters.AddWithValue("$format", document.Format);
                insert.Parameters.AddWithValue("$size", document.Size);
                insert.Parameters.AddWithValue("$packed", document.CompressedSize);
                insert.Parameters.AddWithValue("$modified", (object?)document.LastModified?.ToString("O") ?? DBNull.Value);
                insert.Parameters.AddWithValue("$archiveSize", document.ArchiveSize);
                await insert.ExecuteNonQueryAsync(token);
            }
        }
        await transaction.CommitAsync(token);
    }

    private static async Task<int> RemoveMissingArchivesAsync(SqliteConnection connection, string[] roots, HashSet<string> seen, CancellationToken token)
    {
        var existing = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT path FROM archives;";
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) existing.Add(reader.GetString(0));
        }

        int removed = 0;
        await using var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM archives WHERE path=$path COLLATE NOCASE;";
        var parameter = delete.Parameters.Add("$path", SqliteType.Text);
        foreach (var path in existing)
        {
            token.ThrowIfCancellationRequested();
            bool underRoot = roots.Any(root => IsUnderRoot(path, root));
            if (!underRoot || seen.Contains(path)) continue;
            if (File.Exists(path))
            {
                try
                {
                    if (ArchiveFormats.CanRead(FormatDetector.DetectFile(path))) continue;
                }
                catch (Exception ex) when (IsRecoverable(ex)) { continue; }
            }

            await using (var deleteDocuments = connection.CreateCommand())
            {
                deleteDocuments.CommandText = "DELETE FROM documents WHERE archive_path=$path COLLATE NOCASE;";
                deleteDocuments.Parameters.AddWithValue("$path", path);
                await deleteDocuments.ExecuteNonQueryAsync(token);
            }
            parameter.Value = path;
            removed += await delete.ExecuteNonQueryAsync(token);
        }
        return removed;
    }

    private static IEnumerable<string> EnumerateFiles(string[] roots, IReadOnlySet<string> excluded, CancellationToken token)
    {
        var pending = new Stack<string>(roots);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            IEnumerable<string> subdirectories;
            IEnumerable<string> files;
            try
            {
                subdirectories = Directory.EnumerateDirectories(directory).ToArray();
                files = Directory.EnumerateFiles(directory).ToArray();
            }
            catch (Exception ex) when (IsRecoverable(ex)) { continue; }

            foreach (var child in subdirectories)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var info = new DirectoryInfo(child);
                    if ((info.Attributes & FileAttributes.ReparsePoint) == 0 && !excluded.Contains(info.Name))
                        pending.Push(child);
                }
                catch (Exception ex) when (IsRecoverable(ex)) { }
            }
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                yield return Path.GetFullPath(file);
            }
        }
    }

    private static string ComputeFingerprint(string path, long size, long ticks)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(BitConverter.GetBytes(size));
        hash.AppendData(BitConverter.GetBytes(ticks));
        var buffer = new byte[FingerprintBytes];
        int read = stream.Read(buffer, 0, buffer.Length);
        hash.AppendData(buffer, 0, read);
        if (stream.Length > FingerprintBytes)
        {
            stream.Position = Math.Max(FingerprintBytes, stream.Length - FingerprintBytes);
            read = stream.Read(buffer, 0, buffer.Length);
            hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string EscapeLike(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
    private static bool IsUnderRoot(string path, string root)
    {
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, PathComparison) || string.Equals(path, root, PathComparison);
    }
    private static bool IsRecoverable(Exception ex) => ex is IOException or UnauthorizedAccessException or NotSupportedException
        or InvalidDataException or ArgumentException or System.Security.SecurityException or PasswordRequiredException
        or SharpCompress.Common.ArchiveOperationException or SqliteException;
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static void ValidateOptions(ArchiveCatalogOptions options)
    {
        if (options.MaxArchives is < 1 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(options.MaxArchives));
        if (options.MaxDocumentsPerArchive is < 1 or > ArchiveSearchService.AbsoluteMaxDocuments)
            throw new ArgumentOutOfRangeException(nameof(options.MaxDocumentsPerArchive));
    }
}

public sealed record ArchiveCatalogOptions
{
    public int MaxArchives { get; init; } = ArchiveCatalogService.DefaultMaxArchives;
    public int MaxDocumentsPerArchive { get; init; } = ArchiveSearchService.DefaultMaxDocuments;
    public IReadOnlySet<string> ExcludedDirectoryNames { get; init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", "$RECYCLE.BIN", "System Volume Information" };
}

public sealed record ArchiveCatalogProgress(string CurrentArchive, int ArchivesDiscovered, int ArchivesIndexed, int ArchivesSkipped, int Errors);
public sealed record ArchiveCatalogError(string ArchivePath, string Message);
public sealed record ArchiveCatalogResult
{
    public int ArchivesDiscovered { get; internal set; }
    public int ArchivesIndexed { get; internal set; }
    public int ArchivesSkipped { get; internal set; }
    public int ArchivesRemoved { get; internal set; }
    public int DocumentsIndexed { get; internal set; }
    public bool LimitReached { get; internal set; }
    public List<ArchiveCatalogError> Errors { get; } = [];
}
