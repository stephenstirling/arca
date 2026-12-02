param(
    [Parameter(Mandatory)] [string] $PackagePath,
    [Parameter(Mandatory)] [string] $ExternalLocation,
    [Parameter(Mandatory)] [string] $CertificatePath
)

$ErrorActionPreference = 'Stop'
$packageName = 'StephenStirling.Arca'
$package = (Resolve-Path $PackagePath).Path
$external = (Resolve-Path $ExternalLocation).Path
foreach ($required in @('Arca.exe', 'ArcaShell.dll', 'Assets/Arca.png')) {
    if (-not (Test-Path (Join-Path $external $required))) {
        throw "Sparse package external content is missing: $required"
    }
}
$upgrade = Join-Path $env:RUNNER_TEMP 'arca-versioned-upgrade-smoke'
$certificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($CertificatePath)
$thumbprint = $certificate.Thumbprint
$trusted = Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object Thumbprint -eq $thumbprint
$existing = Get-AppxPackage -Name $packageName
if ($existing) {
    $certificate.Dispose()
    throw "Refusing to disturb an existing $packageName package registration."
}

$importedByTest = $false
try {
    if (-not $trusted) {
        Import-Certificate -FilePath $CertificatePath -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
        $importedByTest = $true
    }

    Write-Host 'Registering sparse package against the first install directory...'
    Add-AppxPackage -Path $package -ExternalLocation $external -ForceUpdateFromAnyVersion
    $registered = Get-AppxPackage -Name $packageName
    if (-not $registered) { throw 'Package was not registered at the first install location.' }
    # Windows reports the package's own WindowsApps folder here, not the external location, so this is logged, not asserted.
    Write-Host "Registered; InstallLocation is '$($registered.InstallLocation)'"

    Write-Host 'Simulating an Integra versioned-folder update...'
    if (Test-Path $upgrade) { Remove-Item $upgrade -Recurse -Force }
    Copy-Item $external $upgrade -Recurse
    $updatedPackage = Join-Path $upgrade (Split-Path $package -Leaf)
    # The same package version cannot move to a new external location in place (0x80073D0B); Arca removes the old registration first.
    Remove-AppxPackage -Package $registered.PackageFullName
    Add-AppxPackage -Path $updatedPackage -ExternalLocation $upgrade -ForceUpdateFromAnyVersion
    $updated = Get-AppxPackage -Name $packageName
    if (-not $updated) { throw 'Package disappeared during the versioned-folder update.' }
    Write-Host "Updated; InstallLocation is '$($updated.InstallLocation)'"

    Write-Host 'Unregistering the sparse package...'
    Remove-AppxPackage -Package $updated.PackageFullName
    if (Get-AppxPackage -Name $packageName) { throw 'Package remains registered after unregistration.' }

    Write-Host 'PASS: first registration, versioned-folder update, and clean unregistration.'
}
finally {
    Get-AppxPackage -Name $packageName | Remove-AppxPackage -ErrorAction SilentlyContinue
    if ($importedByTest) {
        Get-ChildItem Cert:\LocalMachine\TrustedPeople |
            Where-Object Thumbprint -eq $thumbprint |
            Remove-Item -ErrorAction SilentlyContinue
    }
    if (Test-Path $upgrade) { Remove-Item $upgrade -Recurse -Force -ErrorAction SilentlyContinue }
    $certificate.Dispose()
}
