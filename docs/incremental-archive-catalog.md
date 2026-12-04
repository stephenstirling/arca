# Incremental archive catalog

Arca can maintain a local SQLite catalog of files contained in archives. The catalog is intended for local search providers such as Porta; Arca remains the only component that parses archive formats.

## Build and run

    Arca.exe --index-archives "D:\\Indexes\\arca.db" "D:\\Archives" "E:\\Photos"

Run the command again after adding, removing, or changing files. Unchanged archives are skipped. The command writes a versioned JSON summary to standard output and returns:

- 0 when indexing completed without per-archive errors or limits being reached.
- 1 when one or more archives could not be indexed, or the configured archive-count limit was reached.
- 2 for invalid arguments or a catalog-level failure.

The catalog path is explicit. Arca does not silently choose a folder, scan the entire machine, or start a background service.

## Incremental behavior

- Each archive is identified by its normalized full path, file size, last-write timestamp, and a SHA-256 fingerprint over the first and last 64 KiB plus the file metadata.
- A matching record is skipped without parsing the archive again.
- Changed archives are parsed through `ArchiveService.List`; their document rows and archive metadata are replaced in one SQLite transaction.
- If a changed archive cannot be read, its last successful catalog snapshot is retained and the error is reported.
- Archives deleted from a scanned root, or replaced by files that are no longer supported archives, are removed from the catalog after a complete scan.
- A scan stopped by cancellation or the archive-count limit does not perform stale-entry cleanup.

## Search API

Consumers can use `ArchiveCatalogService.SearchAsync(catalogPath, query, extension, maxResults)` to search entry names, internal paths, and archive names. Extension filtering accepts either `.jpg` or `jpg`. Results contain the same `ArchiveSearchDocument` metadata as the JSON export.

The SQLite database is local and self-contained. It uses WAL journaling and indexed columns for names, extensions, and archive paths. Consumers should treat paths and metadata as untrusted input and should not extract files directly from catalog records.

## Safety and scope

- Indexing is metadata-only. No archive entry payload is extracted or opened.
- Archive paths are checked by the existing search-document projection before they enter the catalog.
- Each archive is isolated: a corrupt, inaccessible, or password-locked archive does not stop the rest of the batch.
- Directory traversal skips reparse-point directories and common system/repository folders.
- Per-archive document and total archive-count limits bound catalog growth.
- TAR.GZ and other streaming formats may require reading through compressed data to enumerate headers, but not extracting file contents.
- The fingerprint samples the beginning and end of an archive. It is a fast change detector, not a cryptographic proof that every byte in the archive is unchanged.
