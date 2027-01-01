# Arca

A modern archive manager for Windows 11: a cleaner alternative to WinRAR and 7-Zip, and part of the Stirling suite
that [Integra](https://github.com/stephenstirling/integra) installs and updates.

- **No account, no telemetry, no network calls.**
- **Safe by default.** Every name inside an archive is checked before anything is written: `../` climbs, absolute
  paths, Windows device names (`CON`, `NUL`), hidden data streams and links in the destination folder are refused.
  Output is counted as it is written, so a zip bomb stops at a size or compression-ratio limit instead of filling the disk.
- **Keeps the "downloaded from the internet" mark** (Mark-of-the-Web) on extracted files, so SmartScreen and Office still check them.
- **Smart extract.** Several top-level items go into a folder named after the archive; a single folder is left as it is.
- **Presets in New archive.** **Email-friendly** makes a ZIP anyone can open and warns if it is over 20 MB.
  **Maximum compression** makes the smallest 7Z. **Backup** makes a 7Z with today's date in its name, then reads every
  file back to check it.
- **Thumbnails of the pictures inside.** Details, Medium and Large views, like File Explorer. They load in the background,
  are never written to disk, and never ask for a password. (Not for pictures inside CAB and ACE files.)
- **Drag files out.** Dropped in a File Explorer folder or on the desktop they are unpacked straight into it, with progress,
  time left and Cancel, and a message when they are all there.
- **Edit a file inside an archive.** Open it from the list, change it in its usual app and save: Arca notices and offers
  to put it back into the archive (ZIP, 7z and TAR). Closing the archive or Arca with changes not yet saved into it asks first.

## Formats

| | Status |
|---|---|
| ZIP and ZIPX, 7z, RAR/RAR5, TAR (+ gz, bz2, xz), and single files in `.gz`, `.bz2` or `.xz` | Read, test and extract; ZIPX uses the ZIP reader |
| ACE (legacy) | Lists every ACE; extracts only files stored without compression, not compressed, password-protected or multi-part ones |
| ISO 9660 (including Joliet/Rock Ridge) and UDF disc images | Read, browse, test and extract; read-only; no per-file CRC is available from the filesystem |
| Microsoft Cabinet (CAB) | Read, browse, test and extract; stored, MSZIP, Quantum and LZX codecs through bundled 7-Zip; linked cabinets when all volumes are available |
| Multi-part archives: `.part1.rar` / `.rar` + `.r00`, `.7z.001` (any split), `.z01` + `.zip` | Read and extract, opened from any part |
| Zstandard: `.zst` (one compressed file) and `.tar.zst` / `.tzst` | Read, test and extract, with the same safety checks |
| Brotli, LZ4, ZPAQ, WIM, VHD, DMG, SquashFS, CPIO, RPM, DEB, MSI, CBZ/CBR/CB7 | Planned |
| Creating ZIP, ZIPX (LZMA), 7z, TAR, TAR.GZ, TAR.BZ2 | Yes (Add button, or drop files on the window) |
| Passwords on new ZIP and 7z archives (AES-256; a 7z also hides its file names) | Yes |
| Self-extracting 7z archives (.exe that asks where to unpack, using 7-Zip's own extractor) | Yes (New archive › 7Z › Self-extracting) |
| Split archives (7z in parts of a chosen size: .7z.001, .7z.002, …) | Yes (New archive › 7Z › Split into volumes) |
| Creating TAR.ZST, and ZST from a single file | Yes (New archive › TAR.ZST or ZST) |
| Creating RAR5 | Yes, using the user's installed RARLAB `rar.exe`; Arca does not redistribute the proprietary compressor |

RAR is read with SharpCompress's own reader, so no RARLAB UnRAR source is involved. RAR5 creation invokes the user's installed RARLAB `rar.exe`; users must comply with RARLAB's WinRAR/RAR license terms. Arca does not bundle or modify that executable. Initial RAR creation supports compression levels, solid mode and recovery records; password encryption and RAR multi-volume creation are not included in this first increment. ACE is read with SharpCompress's reader too, which can only unpack files stored without compression; Arca says so when it opens one. ZIPX is the ZIP container with extended compression methods, so Arca opens it through its ZIP reader and creates it with LZMA compression. It reads the ZIPX codecs SharpCompress 0.50.12 supports; WinZip-specific JPEG, MP3 and WavPack methods are not promised. 7z and password-protected
archives are created with 7-Zip's own `7za.exe` (LGPL), which ships beside Arca; see `third-party/7-Zip/README.md`.

## Windows 11 Explorer

Arca adds its commands to File Explorer's right-click menu, under **Show more options** (or Shift + right-click).
On archive files an **Arca** submenu offers **Extract here**, **Extract to a folder** and **Open in Arca**. On any file or
folder, **Compress with Arca** offers **Add to archive…**, **Create ZIP** and **Create 7z**. When Porta is installed,
**Search this name in Porta** sends the item's name to Porta's local search. Porta then searches its existing apps,
games, Windows tools, recent files, Ocula people index and configured web/Wikipedia results. The search hand-off uses
Porta's per-user link registration, so Arca does not need to know where Porta is installed.

Nothing has to be trusted or installed for this. Windows 11's newer, shorter menu only accepts apps signed with a
certificate the PC trusts, and Arca's certificate is self-made (no paid signing), so Arca doesn't ask for that.

**Drop files onto an archive** in File Explorer (a .zip, .7z or .tar) and Arca opens it and adds them, asking first
about any it would replace. This is part of Arca's Explorer integration (the "Show Arca in File Explorer's right-click
menu" option turns both on and off). Where Windows' own ZIP folders are the default for .zip files, dropping onto a .zip
keeps Windows' behavior.

Arca can also build a local, incremental SQLite catalog of archive contents for external search providers. Run `Arca.exe --index-archives <catalog.db> <directory> [directory...]` to scan roots, update changed archives, and remove stale entries. The catalog API is documented in [Incremental archive catalog](docs/incremental-archive-catalog.md). Without a command line: **Options › Search inside archives…** chooses the folders and has **Update now**; Arca then keeps `%LOCALAPPDATA%\Arca\catalog.db` (where Porta's search looks) up to date when it starts, at most every 6 hours.

## Roadmap

Already in Arca, from the original WinRAR / 7-Zip gap list: CAB files, Zstandard, an image viewer for photos inside
an archive, the right-click menu in File Explorer, a Microsoft Defender scan of an archive, taskbar progress, split 7z
archives, recovering readable files from a damaged archive, comparing two archives, and presets in New archive. File
Explorer previews and thumbnails of archives are built too, but Windows only loads them where Arca's certificate is
trusted (see Windows 11 Explorer, above).

Still to do:

1. File Explorer previews and thumbnails without a trusted certificate
2. A background queue, so several jobs can wait their turn
3. Open archives on OneDrive, a network share or WebDAV without downloading the whole file first

## Download

The easiest way to get Arca is through **Integra**, which installs and updates it without Windows' "unrecognized app"
warning. Releases are also on the [Releases page](https://github.com/stephenstirling/arca/releases).

Releases are signed with a self-made certificate (no paid signing). To check one: right-click `Arca.exe` > Properties >
Digital Signatures > Details > View Certificate > Details > Thumbprint. The certificate is named **Arca** (Stephen
Stirling) and its thumbprint is:

`1F9679C588ECBC69AAD04C296DF662759C6ADC48`

Windows will say the certificate is not trusted; that is expected for a self-made certificate, and checking the
thumbprint is how you know the file is Arca's. You don't need to install or trust the certificate (**Arca-signing.cer**,
included in each release) for anything.

## For Integra

`integra-app.json` describes Arca the same way Porta's does. Switches: `Arca.exe --version`, `--status`, `--quit`
(see `src/Arca/Cli.cs`). After installing, updating or going back a version, Integra runs `Arca.exe --register`
(`registerCommand`), which points "Open with", Default apps, File Explorer's menus and "Send to" at that version without
opening a window; `--unregister` takes them away. Only the copy Integra lists as installed registers itself, and an older
one that is still started hands its files to it. Settings live in `%LocalAppData%\Arca`, which updates and uninstalls leave alone.
Releases are signed by the release workflow with the certificate from `tools/New-SigningCert.ps1`, kept in the
`ARCA_SIGNING_PFX_BASE64` and `ARCA_SIGNING_PFX_PASSWORD` repository secrets. Its thumbprint is in `integra-app.json`
and above; a release whose signature doesn't match is refused.

## Build

Needs the .NET 10 SDK and Visual Studio C++ build tools (x64). `dotnet test tests/Arca.Core.Tests` runs the core tests on any OS;
`dotnet build src/Arca -c Debug` builds the app (Windows only). The signed release also builds a sparse MSIX identity package
for the Windows 11 context menu using the Windows SDK `makeappx.exe` and `signtool.exe`.

## License

MIT. See [LICENSE](LICENSE); a copy ships beside Arca.exe as `LICENSE.txt`. Bundled 7-Zip keeps its own license
(`third-party/7-Zip/License.txt`), and so do the libraries Arca uses.
