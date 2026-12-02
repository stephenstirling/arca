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
| Password-protected archive | Extract here / Extract to folder | Arca prompts for the password and completes extraction |
| Normal non-archive file | Right-click | No archive-only Arca submenu is shown |
| Virtual shell item | Right-click | Arca commands remain hidden |

## Archive thumbnails and Preview pane

Use a folder containing valid ZIP, 7z, RAR, and TAR-family archives, plus a truncated ZIP and a normal non-archive file renamed with an archive extension.

| Selection | Explorer view | Expected result |
|---|---|---|
| ZIP, 7z, RAR, or TAR archive | Medium, large, or extra-large icons | Arca thumbnail shows a format-specific tile |
| ZIP archive | Preview pane | Format, size, entry count, file/folder counts, encryption detection, volume status, and an explicit not-tested integrity status |
| ZIP64 archive | Preview pane | Entry count is marked as 65,535+ when the classic ZIP count is saturated |
| Split ZIP archive | Preview pane on final volume | Multipart status is detected from ZIP end-of-central-directory metadata |
| .7z.001 or .partNN.rar | Preview pane | Multipart status is detected from the volume filename |
| Truncated or malformed archive | Preview pane | A short, safe diagnostic is shown; Explorer remains responsive |
| Normal file renamed to .zip | Preview pane | Header is reported as unrecognized; no extraction or execution occurs |

The native handler reads only a bounded header and, for ZIP, a bounded central-directory region. It never extracts archive entries. ZIP entry counts and encryption are reported only when the central directory can be parsed; other formats explicitly report unavailable metadata rather than guessing. Integrity is never claimed without a full test in Arca.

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
3. Install the next Arca version into a different version folder B using Integra, then launch Arca from B.
4. Confirm the registered package now points to B and all commands still work.
5. Turn off the Explorer-menu setting and confirm the modern menu disappears after Explorer refresh.
6. Re-enable it, then use Arca's normal uninstall/unregister path and confirm `Get-AppxPackage -Name StephenStirling.Arca` returns no package.

Record Windows version/build, Arca version, and any deployment error from the AppX deployment log if a step fails. Do not merge until the automated Windows build/package checks and this interactive matrix have passed.
