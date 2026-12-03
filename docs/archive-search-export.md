# Archive search export

Arca exposes a bounded, metadata-only JSON export so external search providers can index archive contents without maintaining a second archive parser.

## Command

    Arca.exe --search-index "D:\Archives\photos.zip" > photos.search.json

The command writes one JSON object to standard output and exits with code 0 on success. On invalid arguments or an unreadable/password-locked archive it writes a JSON error object and exits with code 2.

An optional limit can be supplied:

    Arca.exe --search-index "D:\Archives\photos.zip" --max-documents 25000

The default is 100,000 file entries per archive. The accepted range is 1 through 1,000,000. The limit applies after unsafe paths and directories have been omitted.

## Contract

The top-level object contains:

- schemaVersion: currently 1; consumers should reject unsupported versions.
- archivePath: full path to the source archive.
- format: Arca's display name for the archive format.
- entries: bounded array of safe file-entry metadata.

Each entry contains a stable id for the same archive path and entry path, the archive path and name, normalized entry path, file name and extension, format, uncompressed and compressed sizes, optional last-modified time, and total archive size.

## Safety and indexing behavior

- This is metadata-only. Arca does not extract entries or open individual entry payload streams to produce the export. Some streaming formats, such as TAR.GZ, require reading through the compressed archive stream to enumerate headers.
- Directories, entries already marked unsafe by Arca, rooted paths, traversal segments, alternate-stream-like names, and malformed paths are omitted.
- Negative sizes are normalized to zero.
- The document cap prevents an archive with an extreme number of entries from producing an unbounded response.
- Password-protected formats that conceal their directory listing return an error; the command does not prompt for a password or persist credentials.
- Consumers should treat archivePath as the source object and entryPath as an archive-internal path. They must not concatenate an entry path onto the filesystem or extract it without Arca's path-safety checks.

This contract is the hand-off point for Windows Search indexing and Porta search-result integration. It does not itself register an IFilter, create a Windows Search catalog, or change Porta's search ranking.
