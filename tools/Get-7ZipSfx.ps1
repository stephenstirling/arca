<#
  Puts 7z.sfx, 7-Zip's extractor for self-extracting archives, in third-party/7-Zip, taken from the official 7-Zip
  installer. The 7-Zip Extra package that 7za.exe comes from no longer includes it.

  Only the installer whose SHA-256 is written below is accepted, so a changed or substituted download stops the
  build. Run by the build and release workflows and by Build-Release.ps1; harmless to run again.
#>
param([string] $Destination = (Join-Path (Split-Path -Parent $PSScriptRoot) 'third-party/7-Zip'))

$ErrorActionPreference = 'Stop'

# Keep in step with the 7za.exe version in third-party/7-Zip/README.md.
$url = 'https://github.com/ip7z/7zip/releases/download/26.05/7z2605-x64.exe'
$installerSha256 = 'FD99E86F57D8F429EF5ED045BF98315AF962E2309B0F1BA87A147A44C71647D0'

$target = Join-Path $Destination '7z.sfx'
if (Test-Path $target) {
    Write-Host "7z.sfx is already in $Destination."
    return
}
$sevenZip = Join-Path $Destination '7za.exe'
if (-not (Test-Path $sevenZip)) { throw "$sevenZip is missing." }

$work = Join-Path ([IO.Path]::GetTempPath()) ('arca-7zsfx-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $work | Out-Null
try {
    $installer = Join-Path $work 'installer.exe'
    Invoke-WebRequest $url -OutFile $installer -UseBasicParsing
    $hash = (Get-FileHash $installer -Algorithm SHA256).Hash
    if ($hash -ne $installerSha256) { throw "The 7-Zip installer's SHA-256 is $hash, not the expected $installerSha256." }

    # The installer is itself a 7-Zip self-extractor: a program, then a 7z archive holding 7-Zip's files. The 7z
    # signature also appears inside the program part, so each place it appears is tried until 7za accepts one.
    $bytes = [IO.File]::ReadAllBytes($installer)
    $signature = [byte[]](0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C)
    $out = Join-Path $work 'out'
    $i = -1
    while (($i = [Array]::IndexOf($bytes, [byte]0x37, $i + 1)) -ge 0 -and $i -le $bytes.Length - $signature.Length) {
        $match = $true
        for ($j = 1; $j -lt $signature.Length; $j++) { if ($bytes[$i + $j] -ne $signature[$j]) { $match = $false; break } }
        if (-not $match) { continue }

        $payload = Join-Path $work 'payload.7z'
        $stream = [IO.File]::Create($payload)
        try { $stream.Write($bytes, $i, $bytes.Length - $i) } finally { $stream.Dispose() }
        & $sevenZip e $payload '7z.sfx' "-o$out" -y -bso0 -bsp0 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0 -and (Test-Path (Join-Path $out '7z.sfx'))) { break }
    }

    $sfx = Join-Path $out '7z.sfx'
    if (-not (Test-Path $sfx)) { throw '7z.sfx was not found in the 7-Zip installer.' }
    $head = [IO.File]::ReadAllBytes($sfx)[0..1]
    if ($head[0] -ne 0x4D -or $head[1] -ne 0x5A) { throw '7z.sfx from the installer is not a Windows program.' }

    Copy-Item $sfx $target
    Write-Host "7z.sfx added to $Destination (SHA-256 $((Get-FileHash $target -Algorithm SHA256).Hash))."
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
