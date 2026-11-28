#requires -Version 7.0
param(
    [Parameter(Mandatory)][ValidatePattern('^RC(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}$')][string]$Commit,
    [Parameter(Mandatory)][string]$Observation,
    [string]$InstallRoot = (Join-Path $PSScriptRoot '..')
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $InstallRoot).Path
$rid = 'win-' + [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$install = Join-Path $root "bin/Release/net10.0-windows10.0.26100.0/$rid/publish"
$name = "Stealth-$Version-$rid.zip"
$archive = Join-Path $root "artifacts/published/$Version/$name"
$report = Get-Content -LiteralPath $Observation -Raw | ConvertFrom-Json
if (!$report.complete -or $report.version -cne $Version -or $report.commit -cne $Commit -or
    (Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant() -cne $report.archiveSha256.$name) {
    throw 'The local public archive differs from the bytes verified on GitHub.'
}
$identity = Get-Content -LiteralPath (Join-Path $install 'build-manifest.json') -Raw | ConvertFrom-Json
if ($identity.productVersion -cne $Version -or $identity.commit -cne $Commit -or $identity.releaseStatus -cne 'published' -or
    $identity.sourceState -cne 'clean' -or $identity.latestPublicRelease.publishedAtUtc -ne $report.publishedAtUtc) {
    throw 'Installed release identity, publication date or source does not match the public record.'
}
& (Join-Path $PSScriptRoot 'Test-ArchiveFiles.ps1') -Archive $archive -AppDirectory $install
Write-Output "Verified installed public build $($identity.buildId) against $name."
