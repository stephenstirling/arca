# Windows 11 Explorer integration validation

This checklist is deliberately split between package lifecycle checks (automated by `tools/Test-ExplorerPackageLifecycle.ps1` on Windows) and interactive Explorer checks (which require a real Windows 11 desktop).

## Automated package lifecycle

Run from a Windows PowerShell session with the signed release folder available:

```powershell
.\tools\Test-ExplorerPackageLifecycle.ps1 `
  -PackagePath "C:\path\to\Arca.Identity.msix" `
  -ExternalLocation "C:\path\to\Arca-install-folder" `
  -CertificatePath "C:\path\to\Arca-signing.cer"
```

The test refuses to run if the package is already registered for the current user. It temporarily trusts the supplied certificate only when needed, registers the package, copies the application folder to simulate an Integra versioned install, updates the external location, unregisters the package, and cleans up its temporary registration and certificate trust.

## Interactive Windows 11 test matrix

Use a disposable test folder containing:
- One ZIP archive with several files and a nested folder
- One 7z archive
- Two separate ZIP archives
- A password-protected archive
- A normal text file, an image, and a folder containing several files

| Selection | Explorer action | Expected result |
|---|---|---|
| One ZIP | Arca > Extract here | Contents extracted beside the archive |
| Two ZIPs | Arca > Extract here | Both archives extracted, without one selection being dropped |
| One ZIP | Arca > Extract to a folder | Contents extracted into a folder named after the archive |
| Two ZIPs | Arca > Extract to a folder | Both archives extracted into separate named folders |
| One ZIP | Arca > Open in Arca | That archive opens in Arca |
| Two ZIPs | Arca > Open in Arca | Two Arca windows open, one per archive |
| One file | Create archive with Arca | Arca opens its create-archive flow with that file selected |
| Multiple files and folders | Create archive with Arca | Arca opens its create-archive flow with every selected item |
| One file or folder | Send to > Create archive with Arca | Arca opens its create-archive flow with that item selected |
| Multiple files and folders | Send to > Create archive with Arca | Arca opens one create-archive flow with every selected item |
| Send to shortcut after Arca update | Send to > Create archive with Arca | Shortcut targets the currently running Arca version |
| Explorer integration disabled | Send to menu | Arca shortcut is removed; other Send to items remain |
| Password-protected archive | Extract here / Extract to folder | Arca prompts for the password and completes extraction |
| Normal non-archive file | Right-click | No archive-only Arca submenu is shown |
| Virtual shell item | Right-click | Arca commands remain hidden |

## Send to integration

Arca creates a per-user shortcut named **Create archive with Arca** in the Windows SendTo folder. Windows supplies all selected filesystem paths to the shortcut target; the shortcut uses Arca's existing `a` shell request, which gathers the selection and opens the normal create-archive dialog. The feature reuses the existing archive creation flow, compression options, safety checks, and progress/cancellation UI. It does not create a separate compression implementation.

The shortcut is refreshed on Arca startup so it follows Integra's versioned install folder. Turning off the existing Explorer integration setting or running Arca's unregister path removes only Arca's shortcut. If Windows cannot create the shortcut, Arca continues to work and records no hard failure.

Interactive validation is required on Windows 11. Confirm the Send to entry appears for files and folders, supports multiple selection, opens the normal create dialog, and disappears cleanly when Explorer integration is disabled or Arca is unregistered.

## Archive thumbnails and Preview pane

Use a folder containing valid ZIP, 7z, RAR, and TAR-family archives, plus a truncated ZIP and a normal non-archive file renamed with an archive extension.

| Selection | Explorer view | Expected result |
|---|---|---|
| ZIP, 7z, RAR, or TAR archive | Medium, large, or extra-large icons | Arca thumbnail shows a format-specific tile |
| ZIP archive | Preview pane | Format, archive size, entry/file/folder counts, compressed and uncompressed totals, expansion ratio, compression methods, encryption detection, volume status, file-type breakdown, archive comment, and an explicit not-tested integrity status |
| ZIP archive with entries | Preview pane | A read-only listing shows up to the first 40 central-directory entries with file/folder labels; no entry data is extracted |
| ZIP archive with a UTF-8 filename | Preview pane | Entry names render correctly; malformed names are handled without crashing Explorer |
| ZIP archive with archive comment | Preview pane / Properties > Details | Comment is displayed with a 512-character presentation cap |
| ZIP archive with more than 40,000 entries or a large central directory | Preview pane | Parsing remains bounded to an 8 MiB central directory and 100,000 entries; only the first 40 names are displayed |
| ZIP64 archive | Preview pane | Entry count is marked as 65,535+ when the classic ZIP count is saturated; unavailable ZIP64 totals are not guessed |
| Split ZIP archive | Preview pane on final volume | Multipart status is detected from ZIP end-of-central-directory metadata |
| .7z.001 or .partNN.rar | Preview pane | Multipart status is detected from the volume filename |
| Truncated or malformed archive | Preview pane | A short, safe diagnostic is shown; Explorer remains responsive |
| Normal file renamed to .zip | Preview pane | Header is reported as unrecognized; no extraction or execution occurs |

The native handler reads only a bounded header and, for ZIP, a bounded central-directory region. It never extracts archive entries. ZIP entry counts, size totals, compression methods, file-type counts, comments, and encryption are reported only when the central directory can be parsed; the contents preview is limited to the first 40 names. Other formats explicitly report unavailable metadata rather than guessing. ZIP64 values that require ZIP64 locator/extra-field parsing remain unavailable rather than being inferred from saturated classic fields. Integrity is never claimed without a full test in Arca.

Interactive validation is required on Windows 11. Confirm both thumbnail and Preview pane behavior after package registration, after an Integra versioned update, and after unregistering the package. Also confirm that turning off the existing Explorer integration setting removes the handlers after the package is unregistered.
## Native archive properties

Open **Properties > Details** for valid ZIP, 7z, RAR, TAR-family, GZIP, BZIP2, and XZ archives.

| Property surface | Expected result |
|---|---|
| Details tab: Title / Item type | Identifies the detected archive format |
| Details tab: Subject | Shows the entry, file, and folder counts when available |
| Details tab: Comments | Shows format, archive size, encryption status, multipart status, and "Integrity: Not tested" |
| Explorer Details pane / Windows Search | Uses the same read-only property values when the shell requests them |
| Password-protected or malformed archive | Reports only metadata that can be established safely; unavailable values are not guessed |
| Ordinary file renamed with an archive extension | Reports an unrecognized archive rather than trusting the extension |

The property handler is read-only. It does not write metadata into archives, extract files, or run archive contents. Parsing is bounded and reuses the same conservative ZIP metadata inspection as the Explorer Preview handler. Confirm that Explorer remains responsive when selecting large archives and that Properties does not modify the archive's timestamp or contents.

## Update and removal checks

1. Install or extract Arca into version folder A and enable the modern Explorer menu.
2. Confirm the Arca submenu appears on an archive and the create command appears on files/folders.
3. Confirm **Send to > Create archive with Arca** appears for a file and a folder.
4. Install the next Arca version into a different version folder B using Integra, then launch Arca from B.
5. Confirm the registered package and Send to shortcut now point to B and all commands still work.
6. Turn off the Explorer-menu setting and confirm the modern menu and Send to shortcut disappear after Explorer refresh.
7. Re-enable it, then use Arca's normal uninstall/unregister path and confirm `Get-AppxPackage -Name StephenStirling.Arca` returns no package and Arca's Send to shortcut is gone.

Record Windows version/build, Arca version, and any deployment error from the AppX deployment log if a step fails. Do not merge until the automated Windows build/package checks and this interactive matrix have passed.

## Drag-and-drop archive editing

Use a writable ZIP, 7z, or plain TAR archive containing at least two folders.

| Drag source | Drop target | Expected result |
|---|---|---|
| One archive in Explorer | Empty Arca window | Archive opens without extracting |
| Files or folders in Explorer | Empty Arca window | New archive flow opens |
| Files or folders in Explorer | Arca window with a writable archive open | Arca asks whether to add them to the open archive or create a new archive |
| Files or folders in Explorer | A folder row inside a writable archive | Items are added directly inside that folder, not the currently viewed folder |
| Files or folders in Explorer | A file row, parent row, or non-editable archive | Drop is rejected |
| Selected archive entries | Explorer folder or desktop | Entries are extracted straight into the destination, with progress and "Extracted N files to ..." at the end |
| Selected archive entries | Explorer's side panel, or a protected folder | Entries are extracted to temporary drag staging, which is removed when Windows has finished copying. After Cancel in Windows' own window Arca does not say "Extracted" |
| Selected encrypted entries without a known password | Explorer folder or desktop | Drag is rejected with guidance to use Extract To first |
| Any item while Arca is busy | Arca window or archive folder row | Drop is rejected; the running operation is not interrupted |

For folder-row drops, verify that replacement confirmation names the paths inside the target folder and that the archive reopens at the same folder after the operation. Also verify that dragging files out and dropping them back into Arca does not accidentally add the extracted staging copies to the source archive.

## Compare two archives

Open the first archive in Arca, then choose **Commands → Compare with another archive…** and select a second archive.

- Compares normalized, case-insensitive entry paths.
- Reports entries only in the first archive, only in the second, and changed entries.
- File changes use size and CRC when both formats provide CRC values. If CRC is unavailable, size and modification time are a best-effort fallback and are labeled as such.
- Folder entries are compared by path and type; aggregate folder sizes and timestamps are not treated as file-content changes.
- Duplicate paths are reported as ambiguous instead of silently choosing one.
- Password-protected second archives prompt for a password.
- Comparison is read-only; neither archive is extracted or modified.
