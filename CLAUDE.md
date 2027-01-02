# Arca

Free Windows 11 archive manager by Stephen Stirling: a modern alternative to WinRAR and 7-Zip.
WinUI 3 on the Windows App SDK, .NET 10, runs unpackaged (plain .exe). Part of the suite that
Integra installs and updates (Ocula, Capta, Porta, Scripta, Integra).

## Build and run

The app and tests need only the .NET 10 SDK (`winget install Microsoft.DotNet.SDK.10`). The File Explorer extension
(`src/Arca.Shell`, C++) also needs the Visual Studio C++ build tools; `.github/workflows/build.yml` shows how it is built.

```
dotnet test tests/Arca.Core.Tests
dotnet build src/Arca -c Debug
src\Arca\bin\Debug\net10.0-windows10.0.19041.0\win-x64\Arca.exe  [archive file]
```

## Layout

- `src/Arca.Core/` - plain .NET library, no UI. `ArchiveFormat.cs` (format detection by content),
  `EntryPathGuard.cs` (refuses `../`, absolute paths, device names, streams, links),
  `ArchiveService.cs` (list, extract, test, with size and zip-bomb limits), `ArchiveTree.cs` (folders from the
  flat list of names), `Volumes.cs` (finds every part of a multi-part archive), `ConcatenatedStream.cs`,
  `ArchiveWriter.cs` (creates archives), `EditedFile.cs` (a file opened from an archive, watched so edits can be saved back), `SelfExtractor.cs` (self-extracting .exe: 7-Zip's 7z.sfx plus a 7z), `SevenZipCli.cs` (runs the bundled 7za.exe for 7z and password-protected
  archives), `FileAssociations.cs` (what Arca registers for "Open with"), `Crc32.cs`, `MarkOfTheWeb.cs`, `Models.cs`,
  `PictureDecoder.cs` (has pictures decoded in a separate, limited helper process; never decode an archive's picture in Arca itself),
  `ThumbnailPlan.cs` and `ThumbnailLoader.cs` (which thumbnails to make and when; in memory only, and paused before anything else uses the archive), `JumpReader.cs`,
  `CopyCheck.cs` (did the files that File Explorer copied really arrive),
  `Rar5Checksums.cs` and `Blake2sp.cs` (check password-protected RAR5 files, which SharpCompress doesn't; from published documentation only, never from UnRAR source)
- `src/Arca/` - the WinUI 3 app. `Program.cs` entry point, `Cli.cs` (the switches Integra uses),
  `MainWindow.xaml(.cs)` the WinRAR-style window (menu, toolbar, path bar, file list, status bar, light/dark),
  `Associations.cs` writes the "Open with" / Default apps registration for `--register` and on every start of a release (`--unregister` removes it),
  `EntryRow.cs` one list row, `ShellInfo.cs` Windows' own file-type names and icons, `SettingsStore.cs`
- `src/Arca/MainWindow.Thumbnails.cs` - the Medium and Large views of the file list
- `src/Arca/MainWindow.Progress.cs` - the progress panel, and the question when closing in mid-job. `WorkProgress.cs` (core) works out percentage and time left
- `src/Arca/MainWindow.DragOut.cs` - dragging files out. `DragOut.cs` is Windows' own drag and drop (not WinUI's: that one asks for the files before the drop
  and gives up after six minutes); `DropTargetFinder.cs` finds the folder under the pointer, so Arca can write straight to it, and says nothing when unsure
- `src/Arca/PictureHelper.cs` - that helper: Arca.exe started by Arca with a private switch. `tests/Arca.FakePictureHelper/` stands in for it in the tests
- `tests/Arca.Core.Tests/` - xUnit tests for the core (run on any OS; the 7za.exe ones only do anything on Windows)
- `third-party/7-Zip/` - 7-Zip's `7za.exe` and its `License.txt`, copied beside Arca.exe into `7-Zip\`; the README
  there says where it came from and how to update it. `7z.sfx` (for self-extracting archives) is not in git:
  `tools/Get-7ZipSfx.ps1` fetches it from the official installer, checked by SHA-256
- `integra-app.json` - tells Integra how to install, update and stop Arca (same contract as Porta's)
- `tools/` - release scripts, copied from Porta (`Build-Release.ps1`, `New-IntegraManifest.ps1`,
  `New-ReleaseNotes.ps1`, one-time `New-SigningCert.ps1`)
- `.github/dependabot.yml` - monthly library and Actions updates as pull requests, never merged automatically; `tools/Test-7ZipVersion.ps1`
  makes the release workflow warn (never fail) when the bundled 7-Zip is out of date
- `.github/workflows/` - `build.yml` (build and test on every PR), `release.yml` (tag `vX.Y.Z` = signed release)

## Integra contract (do not break)

- `Arca.exe --version`, `--status`, `--quit` must keep working: exit code 0 on success, `--quit` exit 0 only when
  every Arca window is gone.
- `Arca.exe --register` (named in `integra-app.json`) points Windows at that copy, `--unregister` removes it all; neither opens a
  window. Only the copy Integra lists registers itself, and an older one hands over to it (`IntegraInstall.cs`, `InstalledCopy.cs`).
- Releases ship `Arca-<version>-win-x64.zip` (one folder holding `Arca.exe`), `SHA256SUMS.txt`, `Arca-signing.cer`
  and `integra-app.json`. The exe's file version must equal the tag.
- Settings and data go in `%LOCALAPPDATA%\Arca`, never next to the exe: updates and uninstalls leave them alone.
- Only `tools/Build-Release.ps1` makes a release (`-p:ArcaRelease=true`). Every other build is a test build (`src/Arca/AppBuild.cs`): it shows its
  commit in About, keeps its settings in `%LOCALAPPDATA%\Arca test build`, and never touches "Open with", file types or File Explorer. Keep it so.

## Rules

- Archives are untrusted input. Every entry name goes through `EntryPathGuard`; sizes are counted from bytes
  actually written, never from headers. Add a test with every safety change.
- Commits are small and made after each working step.
- Never push to `main` without asking the owner first; work on branches.
- No paid code signing, no telemetry, no network calls.
- Keep fixes minimal; don't redesign without being asked.
- The owner is not a developer: explain problems in plain words.
