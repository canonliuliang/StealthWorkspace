#requires -Version 7.0
param(
    [Parameter(Mandatory)][ValidatePattern('^RC(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}$')][string]$ExpectedCommit,
    [Parameter(Mandatory)][string]$PackageDirectory,
    [string[]]$UiReport = @()
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
if ((git -C $root rev-parse HEAD) -cne $ExpectedCommit -or (git -C $root status --porcelain --untracked-files=normal)) {
    throw 'Finalize only the clean, reviewed integration commit.'
}
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$app = Join-Path $package 'app'
& "$PSScriptRoot/Version.ps1" -Action Verify -Root $root -ArtifactDirectory $app -Configuration Release -RequireClean -ExpectedHead $ExpectedCommit | Out-Null
$manifest = Get-Content -LiteralPath (Join-Path $app 'build-manifest.json') -Raw | ConvertFrom-Json
if ($manifest.productVersion -cne $Version -or $manifest.releaseStatus -cne 'local' -or $manifest.sourceState -cne 'clean' -or
    $manifest.commit -cne $ExpectedCommit -or !$manifest.buildId) { throw 'The tested local binary does not identify this version and commit.' }
$core = Select-String -LiteralPath (Join-Path $package 'core-tests.txt') -Pattern '^Passed: [1-9]\d*\s+Failed: 0\s+Skipped: \d+\s*$'
if (@($core).Count -ne 1) { throw 'The build has no successful core test record.' }
$name = "Stealth-$Version-$($manifest.runtimeIdentifier).zip"
$sha = (Get-FileHash -LiteralPath (Join-Path $package $name)).Hash.ToLowerInvariant()
if ((Get-Content -LiteralPath (Join-Path $package 'SHA256SUMS.txt') -Raw).Trim() -cne "$sha  $name") { throw 'The local archive differs from the tested package.' }
& "$PSScriptRoot/Test-ArchiveFiles.ps1" -Archive (Join-Path $package $name) -AppDirectory $app -Exact
$packages = @("SHA256 $sha  $name")
foreach ($rid in @('win-arm64','win-x64') | Where-Object { $_ -ne $manifest.runtimeIdentifier }) {
    $sibling = Join-Path (Split-Path $package -Parent) $rid
    if (!(Test-Path -LiteralPath $sibling -PathType Container)) { continue }
    $other = & "$PSScriptRoot/Version.ps1" -Action Verify -Root $root -ArtifactDirectory (Join-Path $sibling 'app') -ExpectedHead $ExpectedCommit -ExpectedVersion $Version -RuntimeIdentifier $rid -RequireClean -Configuration Release
    $second = "Stealth-$Version-$rid.zip"
    & "$PSScriptRoot/Test-ArchiveFiles.ps1" -Archive (Join-Path $sibling $second) -AppDirectory (Join-Path $sibling 'app') -Exact
    $line = (Get-FileHash -LiteralPath (Join-Path $sibling $second)).Hash.ToLowerInvariant() + "  $second"
    if (!$other -or (Get-Content -LiteralPath (Join-Path $sibling 'SHA256SUMS.txt') -Raw).Trim() -cne $line -or
        !(Select-String -LiteralPath (Join-Path $sibling 'core-tests.txt') -Pattern '^Passed: [1-9]\d*\s+Failed: 0\s+Skipped: \d+\s*$' -Quiet)) {
        throw "The other architecture has an incomplete package: $rid"
    }
    $packages += "SHA256 $line"
}
$evidence = foreach ($path in $UiReport) {
    $result = Get-Content -LiteralPath $path -Raw
    if ($result -match 'ui-smoke failed:|AUDIT RESULT: FAILED|UnhandledException' -or $result -notmatch '(?m)^(?:.*AUDIT RESULT: OK|.*SMOKE RESULT: OK|.*EXPERIENCE RESULT: OK|.*RENDER AUDIT: OK|.*MANUAL SESSION: completed.*)\s*$') {
        throw "Unsuccessful UI report: $path"
    }
    "UI $([IO.Path]::GetFileName([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($path))))/$([IO.Path]::GetFileName($path))  $((Get-FileHash -LiteralPath $path).Hash)"
}
if (!(Select-String -LiteralPath (Join-Path $root 'CHANGELOG.md') -Pattern ('^## ' + [regex]::Escape($Version) + '(?:\s|$)') -Quiet)) {
    throw 'The version has no changelog entry.'
}
$ref = "refs/tags/$Version"
& "$PSScriptRoot/Version.ps1" -Action CheckReservation -Root $root -ExpectedHead $ExpectedCommit -ExpectedVersion $Version | Out-Null
git -C $root show-ref --verify --quiet $ref
if ($LASTEXITCODE -eq 0) {
    if ((git -C $root rev-parse "$ref^{}") -cne $ExpectedCommit -or (git -C $root cat-file -t $ref) -cne 'tag') { throw "Version collision at $ref." }
    & "$PSScriptRoot/Version.ps1" -Action Complete -Root $root -ExpectedHead $ExpectedCommit -ExpectedVersion $Version | Out-Null
    Write-Output "Already recorded locally: $Version $ExpectedCommit"
    return
}
$message = [IO.Path]::GetTempFileName()
try {
    @("$Version", "Source $ExpectedCommit", "Completed $([DateTime]::UtcNow.ToString('o'))", "Build $($manifest.buildId)", $core.Line) + $packages + @($evidence) |
        Set-Content -LiteralPath $message -Encoding utf8
    git -C $root tag -a $Version $ExpectedCommit -F $message
    if ($LASTEXITCODE) { throw "Could not allocate the local version tag. Recheck $ref before retrying." }
    & "$PSScriptRoot/Version.ps1" -Action Complete -Root $root -ExpectedHead $ExpectedCommit -ExpectedVersion $Version | Out-Null
    Write-Output "Recorded locally: $Version $ExpectedCommit"
} finally { Remove-Item -LiteralPath $message -ErrorAction SilentlyContinue }
