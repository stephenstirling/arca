param(
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $ShellDllPath,
    [Parameter(Mandatory)] [string] $OutPath,
    [Parameter(Mandatory)] [string] $PfxPath,
    [string] $TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
if (-not $env:ARCA_PFX_PASSWORD) { throw 'Set ARCA_PFX_PASSWORD to the signing certificate password.' }
if (-not (Test-Path $ShellDllPath)) { throw "Native shell extension not found: $ShellDllPath" }
if (-not (Test-Path $PfxPath)) { throw "Signing certificate not found: $PfxPath" }

# MSIX versions are four numeric components. Use the numeric prerelease suffix as the revision.
if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)(?:-[0-9A-Za-z.-]+)?
    throw "Version '$Version' cannot be represented as an MSIX version."
}
$major, $minor, $patch = $Matches[1], $Matches[2], $Matches[3]
$revision = 0
if ($Version -match '-[0-9A-Za-z.-]*\.(\d+)$') { $revision = [int]$Matches[1] }
$packageVersion = "$major.$minor.$patch.$revision"

$repo = Split-Path -Parent $PSScriptRoot
$manifestSource = Join-Path $repo 'src/Arca.Shell/Identity/AppxManifest.xml'
$logoSource = Join-Path $repo 'src/Arca/Assets/Arca.png'
$payload = Join-Path $env:TEMP ("Arca.Identity." + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force (Join-Path $payload 'Assets') | Out-Null
try {
    [xml]$manifest = Get-Content $manifestSource -Raw
    $identity = $manifest.SelectSingleNode("/*[local-name()='Package']/*[local-name()='Identity']")
    if (-not $identity) { throw 'The sparse package manifest has no Identity element.' }
    $identity.SetAttribute('Version', $packageVersion)
    $signingCertificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($PfxPath, $env:ARCA_PFX_PASSWORD)
    try {
        if (-not [string]::Equals($identity.GetAttribute('Publisher'), $signingCertificate.Subject, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Sparse package Publisher '$($identity.GetAttribute('Publisher'))' does not match signing certificate subject '$($signingCertificate.Subject)'."
        }
    } finally {
        $signingCertificate.Dispose()
    }
    $manifest.Save((Join-Path $payload 'AppxManifest.xml'))
    # Sparse packages carry identity and registration metadata only. The COM DLL and
    # visual assets remain beside Arca.exe and are resolved from -ExternalLocation.
    $externalRoot = Split-Path -Parent $ShellDllPath
    if (-not (Test-Path (Join-Path $externalRoot 'Arca.exe'))) {
        throw 'Arca.exe is missing from the sparse package external-content directory.'
    }
    if (-not (Test-Path (Join-Path $externalRoot 'Assets/Arca.png'))) {
        throw 'Assets/Arca.png is missing from the sparse package external-content directory.'
    }

    $kit = Join-Path "${env:ProgramFiles(x86)}" 'Windows Kits/10/bin'
    $makeappx = Get-ChildItem $kit -Filter makeappx.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object FullName -Match '[\\/]x64[\\/]makeappx\.exe$' |
        Sort-Object { [version]($_.FullName -replace '.*\\bin\\(\d+\.\d+\.\d+\.\d+)\\.*', '$1') } -Descending |
        Select-Object -First 1
    if (-not $makeappx) { throw 'makeappx.exe not found. Install the Windows 10/11 SDK.' }

    New-Item -ItemType Directory -Force (Split-Path -Parent $OutPath) | Out-Null
    if (Test-Path $OutPath) { Remove-Item $OutPath -Force }
    & $makeappx.FullName pack /d $payload /p $OutPath /o
    if ($LASTEXITCODE -ne 0) { throw "MakeAppx failed ($LASTEXITCODE)." }

    $signtool = Get-ChildItem $kit -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object FullName -Match '[\\/]x64[\\/]signtool\.exe$' |
        Sort-Object { [version]($_.FullName -replace '.*\\bin\\(\d+\.\d+\.\d+\.\d+)\\.*', '$1') } -Descending |
        Select-Object -First 1
    if (-not $signtool) { throw 'signtool.exe not found. Install the Windows 10/11 SDK.' }

    & $signtool.FullName sign /fd SHA256 /f $PfxPath /p $env:ARCA_PFX_PASSWORD /tr $TimestampUrl /td SHA256 /d 'Arca Windows 11 Explorer integration' $OutPath
    if ($LASTEXITCODE -ne 0) { throw "Signing Arca.Identity.msix failed ($LASTEXITCODE)." }

    & $signtool.FullName verify /pa /v $OutPath
    if ($LASTEXITCODE -ne 0) { throw "Signature verification for Arca.Identity.msix failed ($LASTEXITCODE)." }

    $verifyDir = Join-Path $env:TEMP ("Arca.Identity.Verify." + [guid]::NewGuid().ToString('N'))
    try {
        & $makeappx.FullName unpack /p $OutPath /d $verifyDir
        if ($LASTEXITCODE -ne 0) { throw "MakeAppx could not reopen the generated package ($LASTEXITCODE)." }
        $packedManifest = Join-Path $verifyDir 'AppxManifest.xml'
        if (-not (Test-Path $packedManifest)) {
            throw 'The generated sparse package is missing its manifest.'
        }
        if (Test-Path (Join-Path $verifyDir 'ArcaShell.dll')) {
            throw 'The sparse package must not contain the native DLL; it belongs in the external application directory.'
        }
        [xml]$null = Get-Content $packedManifest -Raw
    } finally {
        Remove-Item $verifyDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-Host "Created and verified signed sparse identity package: $OutPath (version $packageVersion)"
}
finally {
    Remove-Item $payload -Recurse -Force -ErrorAction SilentlyContinue
}
) {
    throw "Version '$Version' cannot be represented as an MSIX version."
}
$major, $minor, $patch = $Matches[1], $Matches[2], $Matches[3]
$revision = 0
if ($Version -match '-[0-9A-Za-z.-]*\.(\d+)$') { $revision = [int]$Matches[1] }
$packageVersion = "$major.$minor.$patch.$revision"

$repo = Split-Path -Parent $PSScriptRoot
$manifestSource = Join-Path $repo 'src/Arca.Shell/Identity/AppxManifest.xml'
$logoSource = Join-Path $repo 'src/Arca/Assets/Arca.png'
$payload = Join-Path $env:TEMP ("Arca.Identity." + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force (Join-Path $payload 'Assets') | Out-Null
try {
    [xml]$manifest = Get-Content $manifestSource -Raw
    $identity = $manifest.SelectSingleNode("/*[local-name()='Package']/*[local-name()='Identity']")
    if (-not $identity) { throw 'The sparse package manifest has no Identity element.' }
    $identity.SetAttribute('Version', $packageVersion)
    $manifest.Save((Join-Path $payload 'AppxManifest.xml'))
    Copy-Item $ShellDllPath (Join-Path $payload 'ArcaShell.dll')
    Copy-Item $logoSource (Join-Path $payload 'Assets/Arca.png')

    $kit = Join-Path "${env:ProgramFiles(x86)}" 'Windows Kits/10/bin'
    $makeappx = Get-ChildItem $kit -Filter makeappx.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object FullName -Match '[\\/]x64[\\/]makeappx\.exe$' |
        Sort-Object { [version]($_.FullName -replace '.*\\bin\\(\d+\.\d+\.\d+\.\d+)\\.*', '$1') } -Descending |
        Select-Object -First 1
    if (-not $makeappx) { throw 'makeappx.exe not found. Install the Windows 10/11 SDK.' }

    New-Item -ItemType Directory -Force (Split-Path -Parent $OutPath) | Out-Null
    if (Test-Path $OutPath) { Remove-Item $OutPath -Force }
    & $makeappx.FullName pack /d $payload /p $OutPath /o
    if ($LASTEXITCODE -ne 0) { throw "MakeAppx failed ($LASTEXITCODE)." }

    $signtool = Get-ChildItem $kit -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object FullName -Match '[\\/]x64[\\/]signtool\.exe$' |
        Sort-Object { [version]($_.FullName -replace '.*\\bin\\(\d+\.\d+\.\d+\.\d+)\\.*', '$1') } -Descending |
        Select-Object -First 1
    if (-not $signtool) { throw 'signtool.exe not found. Install the Windows 10/11 SDK.' }

    & $signtool.FullName sign /fd SHA256 /f $PfxPath /p $env:ARCA_PFX_PASSWORD /tr $TimestampUrl /td SHA256 /d 'Arca Windows 11 Explorer integration' $OutPath
    if ($LASTEXITCODE -ne 0) { throw "Signing Arca.Identity.msix failed ($LASTEXITCODE)." }

    Write-Host "Created signed sparse identity package: $OutPath (version $packageVersion)"
}
finally {
    Remove-Item $payload -Recurse -Force -ErrorAction SilentlyContinue
}
