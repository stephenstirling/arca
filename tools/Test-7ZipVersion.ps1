<#
  Warns when 7-Zip has a newer stable release than the 7za.exe in third-party/7-Zip. Run by the release workflow.
  It only warns: a newer 7-Zip, or not being able to check, never stops a release.
#>
param(
    [string] $SevenZip = (Join-Path (Split-Path -Parent $PSScriptRoot) 'third-party/7-Zip/7za.exe'),
    [string] $Repo = 'ip7z/7zip'
)

try {
    $bundled = (Get-Item $SevenZip -ErrorAction Stop).VersionInfo.ProductVersion.Trim()
    # "latest" leaves out drafts and previews.
    $latest = "$(gh api "repos/$Repo/releases/latest" --jq .tag_name)".Trim()
    if ($LASTEXITCODE -ne 0) { throw "GitHub didn't answer (gh exit code $LASTEXITCODE)." }

    if ([version]$latest -gt [version]$bundled) {
        $message = "7-Zip $latest is out; Arca bundles $bundled. third-party/7-Zip/README.md says how to update it."
        $level = 'warning'
    } else {
        $message = "The bundled 7-Zip $bundled is up to date (newest: $latest)."
        $level = 'notice'
    }
} catch {
    $message = "Couldn't check for a newer 7-Zip: $($_.Exception.Message)" -replace '\s+', ' '
    $level = 'warning'
}

Write-Host "::$level title=Bundled 7-Zip::$message"
if ($env:GITHUB_STEP_SUMMARY) { "**Bundled 7-Zip:** $message`n" | Out-File $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8 }
exit 0
