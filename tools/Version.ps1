[CmdletBinding()]
param(
    [ValidateSet('Show','Next','Prepare','CheckReservation','Complete','Abandon','Stamp','Verify')][string]$Action = 'Show',
    [string]$Root,
    [ValidateSet('Patch','Minor','Major')][string]$Bump = 'Patch',
    [string]$ExpectedHead, [string]$ExpectedVersion,
    [string]$VersionFile, [string]$OutputDirectory, [string]$ArtifactDirectory,
    [string]$Configuration, [Alias('Runtime')][string]$RuntimeIdentifier,
    [switch]$RequireClean
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. (Join-Path $PSScriptRoot 'Version.Common.ps1')
if (!$Root) { $Root = Join-Path $PSScriptRoot '..' }
$Root = (Resolve-Path -LiteralPath $Root).Path
$canonical = Join-Path $Root 'version.json'
$path = if ($VersionFile) { (Resolve-Path -LiteralPath $VersionFile).Path } else { $canonical }
$override = $path -ne $canonical
$source = Get-VersionSource $path -PublicationSnapshot:$override
if ($override) {
    if ($Action -notin 'Show','Verify','Stamp') { throw 'An allocation always operates on version.json in the integration worktree.' }
    $base = Get-VersionSource $canonical
    if ($source.productVersion -cne $base.productVersion -or $source.releaseStatus -cne 'published') {
        throw 'A publication snapshot may only promote the existing product number.'
    }
}
if ($Action -in 'Next','Prepare','CheckReservation','Complete','Abandon') {
    . (Join-Path $PSScriptRoot 'Version.Allocation.ps1')
    if ($Action -eq 'Next') {
        return [pscustomobject]@{ baseVersion=$source.productVersion; productVersion=(Get-NextProduct $source.productVersion $Bump); releaseStatus='local' }
    }
    return Set-VersionAllocation $Action $Root $ExpectedHead $ExpectedVersion $Bump
}
if ($ExpectedVersion -and $source.productVersion -cne $ExpectedVersion) { throw 'Unexpected product number.' }
if ($ExpectedHead -and !(Test-CommitId $ExpectedHead)) { throw 'Expected a full Git commit hash.' }
if ($Action -eq 'Verify') {
    if (!$ArtifactDirectory) { throw 'Supply -ArtifactDirectory containing the built application.' }
    if ($override) {
        $baseline = $source.latestPublicRelease.baselineCommit
        if ($ExpectedHead -and $ExpectedHead -cne $baseline) { throw 'A publication snapshot must match the reviewed commit.' }
        $ExpectedHead = $baseline
    }
    . (Join-Path $PSScriptRoot 'Version.Artifact.ps1')
    return Confirm-Artifact (Resolve-Path -LiteralPath $ArtifactDirectory).Path $source $ExpectedHead $RequireClean.IsPresent $Configuration $RuntimeIdentifier
}
$gitState = Get-GitBuildState $Root
$numbers = Get-ProductNumbers $source.productVersion
$display = if ($source.releaseStatus -ceq 'published') { Get-PublicDisplayVersion $source.productVersion $source.latestPublicRelease.baselineCommit } else { $source.productVersion }
if ($Action -eq 'Show') {
    return [pscustomobject]@{ schemaVersion=1; productVersion=$source.productVersion; releaseStatus=$source.releaseStatus; displayVersion=$display;
        numericVersion=$numbers.NumericVersion; latestPublicRelease=$source.latestPublicRelease; commit=$gitState.Commit; branch=$gitState.Branch; sourceState=$gitState.SourceState }
}
if (!$OutputDirectory -or !$Configuration) { throw 'Stamp requires -OutputDirectory and -Configuration.' }
Confirm-PublicBuild $source $gitState $Root $override
if (($ExpectedHead -and $gitState.Commit -cne $ExpectedHead) -or ($RequireClean -and $gitState.SourceState -cne 'clean')) {
    throw 'The checkout does not match the requested build provenance.'
}
. (Join-Path $PSScriptRoot 'Version.Changelog.ps1')
$changelog = Get-ReleaseChangelog $Root $source
$stamp = [ordered]@{ schemaVersion=1; productVersion=$source.productVersion; releaseStatus=$source.releaseStatus; displayVersion=$display;
    numericVersion=$numbers.NumericVersion; buildId=[guid]::NewGuid().ToString('N');
    builtAtUtc=[DateTime]::UtcNow.ToString('O',[Globalization.CultureInfo]::InvariantCulture);
    commit=$gitState.Commit; branch=$gitState.Branch; sourceState=$gitState.SourceState; configuration=$Configuration;
    runtimeIdentifier=$RuntimeIdentifier; latestPublicRelease=$source.latestPublicRelease }
$output = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
if ($null -ne $changelog) { Set-VersionTextAtomically (Join-Path $output 'release-changelog.md') $changelog }
Set-VersionTextAtomically (Join-Path $output 'build-manifest.json') ((ConvertTo-Json $stamp -Depth 12) + [Environment]::NewLine)
Set-VersionTextAtomically (Join-Path $output 'sdk-version.txt') $numbers.Version.ToString()
Set-VersionTextAtomically (Join-Path $output 'numeric-version.txt') $numbers.NumericVersion
Set-VersionTextAtomically (Join-Path $output 'display-version.txt') $display
