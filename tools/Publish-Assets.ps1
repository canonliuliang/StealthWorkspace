#requires -Version 7.0
param(
    [Parameter(Mandatory)][ValidatePattern('^RC(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}$')][string]$Commit,
    [Parameter(Mandatory)][string]$Authorization,
    [Parameter(Mandatory)][string]$BuiltDirectory
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Version.Common.ps1')
$repo = 'canonliuliang/StealthWorkspace'
$sourceRoot = if ($env:STEALTH_REVIEWED_ROOT) { $env:STEALTH_REVIEWED_ROOT } else { '.' }
if ($Authorization -cne "PUBLISH $Version@$Commit" -or (git -C $sourceRoot rev-parse HEAD) -cne $Commit -or (git -C $sourceRoot rev-parse "refs/tags/$Version^{commit}") -cne $Commit) {
    throw 'The publication authorization or checked-out version differs from the reviewed source.'
}
$built = (Resolve-Path -LiteralPath $BuiltDirectory).Path
$run = Join-Path ([IO.Path]::GetTempPath()) ('stealth-public-assets-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($run)
try {
    $available = gh release view $Version --repo $repo --json assets,isDraft,isPrerelease,tagName,name,body | ConvertFrom-Json
    if ($LASTEXITCODE -or !$available -or $available.isDraft -or $available.tagName -cne $Version -or
        $available.isPrerelease -isnot [bool] -or !$available.body -or !$available.body.Contains("<!-- reviewed-source: $Commit -->") -or
        (!$available.isPrerelease -and $available.name -cne "Stealth $Version (Preview)")) { throw 'The approved public release record is unavailable.' }
    $sums = @()
    $missing = @()
    foreach ($rid in 'win-arm64','win-x64') {
        $name = "Stealth-$Version-$rid.zip"
        if ($name -cin @($available.assets.name)) {
            # An interrupted previous run may have uploaded this architecture. Its bytes are immutable.
            gh release download $Version --repo $repo --pattern $name --dir $run
            if ($LASTEXITCODE) { throw "Could not recover the public archive $name." }
        } else {
            $candidate = @(Get-ChildItem -LiteralPath $built -Recurse -File -Filter $name)
            if ($candidate.Count -ne 1) { throw "Missing one reviewed build of $rid." }
            Copy-Item -LiteralPath $candidate[0].FullName -Destination (Join-Path $run $name)
            $missing += $name
        }
        $sums += (Get-FileHash -LiteralPath (Join-Path $run $name)).Hash.ToLowerInvariant() + "  $name"
    }
    $checksum = Join-Path $run 'SHA256SUMS.txt'
    if ('SHA256SUMS.txt' -cin @($available.assets.name)) {
        gh release download $Version --repo $repo --pattern SHA256SUMS.txt --dir $run
        if ($LASTEXITCODE) { throw 'Could not retrieve published checksums.' }
        if (Compare-Object $sums @(Get-Content -LiteralPath $checksum) -CaseSensitive) { throw 'Published checksum disagreement. Existing downloads have been preserved.' }
    } else { $sums | Set-Content -LiteralPath $checksum -Encoding ascii; $missing += 'SHA256SUMS.txt' }
    if (!$available.isPrerelease -and $missing.Count) { throw 'Do not add or replace desktop archives after promotion.' }
    & "$PSScriptRoot/Test-ReleaseAssetFixtures.ps1" -Directory $run -Version $Version -ExpectedCommit $Commit
    $publicName = Get-PublicProductName $Version $Commit
    foreach ($name in $missing) {
        $asset = Join-Path $run $name
        if ($publicName -cne $Version -and $name -match '-win-(x64|arm64)\.zip$') {
            $arch = if ($Matches[1] -eq 'arm64') { 'ARM64' } else { 'x64' }
            $asset += "#Stealth $publicName - Windows $arch.zip"
        }
        gh release upload $Version $asset --repo $repo
        if ($LASTEXITCODE) { throw "Upload interrupted at $name. Retry the same reviewed release." }
    }
    $received = Join-Path ([IO.Path]::GetTempPath()) ('stealth-public-download-' + [guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($received)
    gh release download $Version --repo $repo --dir $received
    if ($LASTEXITCODE) { throw 'The final public archives could not be downloaded.' }
    & "$PSScriptRoot/Test-ReleaseAssets.ps1" -Directory $received -ReferenceDirectory $run -Version $Version -ExpectedCommit $Commit
} finally {
    foreach ($temp in @($run,$received)) {
        if (!$temp -or !(Test-Path -LiteralPath $temp)) { continue }
        $path = (Resolve-Path -LiteralPath $temp).Path
        if ((Split-Path $path -Parent) -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -or
            (Split-Path $path -Leaf) -notmatch '^stealth-public-(assets|download)-[a-f0-9]{32}$' -or
            ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected release staging path retained.' }
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
