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

## Update and removal checks

1. Install or extract Arca into version folder A and enable the modern Explorer menu.
2. Confirm the Arca submenu appears on an archive and the create command appears on files/folders.
3. Install the next Arca version into a different version folder B using Integra, then launch Arca from B.
4. Confirm the registered package now points to B and all commands still work.
5. Turn off the Explorer-menu setting and confirm the modern menu disappears after Explorer refresh.
6. Re-enable it, then use Arca's normal uninstall/unregister path and confirm `Get-AppxPackage -Name StephenStirling.Arca` returns no package.

Record Windows version/build, Arca version, and any deployment error from the AppX deployment log if a step fails. Do not merge until the automated Windows build/package checks and this interactive matrix have passed.
