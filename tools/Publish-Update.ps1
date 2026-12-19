#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}\z')][string]$Commit,
    [string]$Authorization,
    [string]$PackageRoot,
    [ValidateSet('https://updates.stealthworkspace.win',IgnoreCase=$false)][string]$WorkerBaseUrl = 'https://updates.stealthworkspace.win',
    [ValidateSet('canonliuliang/StealthWorkspace')][string]$RepoSlug = 'canonliuliang/StealthWorkspace',
    [string]$PublishToken,
    [ValidateNotNullOrEmpty()][string]$D1From,
    [switch]$UseGitHubCli,
    [switch]$Plan,
    [switch]$SkipGitHubUpload,
    [switch]$Prerelease,
    [string]$SourceRoot = (Join-Path $PSScriptRoot '..')
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Version.Common.ps1')
$numbers = Get-ProductNumbers $Version
if ($D1From -and ($Plan -or $PublishToken)) { throw 'D1 promotion cannot use offline mode or a Worker token.' }
if (!$Plan -and $Authorization -cne "PUBLISH $Version@$Commit") {
    throw 'The update feed requires explicit authorization for this version and commit.'
}
$root = (Resolve-Path -LiteralPath $SourceRoot).Path
$ref = "refs/tags/$Version"
$tagType = Invoke-VersionGit $root @('cat-file','-t',$ref)
$tagId = Invoke-VersionGit $root @('rev-parse','--verify',$ref)
$source = Invoke-VersionGit $root @('rev-parse','--verify',"$ref^{commit}")
if ($tagType.Code -ne 0 -or $tagType.Lines[0] -cne 'tag' -or $tagId.Code -ne 0 -or
    $source.Code -ne 0 -or $source.Lines[0] -cne $Commit) {
    throw 'The reviewed commit must match the local annotated release tag.'
}

# GitHub releases and immutable assets are created by the approved publication workflow.
# Older invocations may still pass -SkipGitHubUpload and -Prerelease.
if (!$PackageRoot) { $PackageRoot = Join-Path $root "artifacts/published/$Version" }
$packageDir = (Resolve-Path -LiteralPath $PackageRoot).Path
& "$PSScriptRoot/Test-ReleaseAssets.ps1" -Directory $packageDir -Version $Version -ExpectedCommit $Commit | Out-Null
$assets = [ordered]@{}
$packages = [ordered]@{}
function Measure-Asset([IO.FileInfo]$File) {
    [pscustomobject]@{ Hash = (Get-FileHash -LiteralPath $File.FullName -Algorithm SHA256).Hash.ToLowerInvariant(); Size = $File.Length }
}
$assets['SHA256SUMS.txt'] = Measure-Asset (Get-Item -LiteralPath (Join-Path $packageDir 'SHA256SUMS.txt'))
$releaseUrl = "https://github.com/$RepoSlug/releases"
foreach ($rid in 'win-x64','win-arm64') {
    $zipName = "Stealth-$Version-$rid.zip"
    $zip = @(Get-ChildItem -LiteralPath $packageDir -Recurse -File -Filter $zipName)
    if ($zip.Count -ne 1) { throw "Expected exactly one $zipName." }
    $assets[$zipName] = Measure-Asset $zip[0]
    $entry = [ordered]@{
        url = "$WorkerBaseUrl/v1/updates/download/$rid"
        directUrl = "$releaseUrl/download/$Version/$zipName"
        sha256 = $assets[$zipName].Hash
        sizeBytes = $assets[$zipName].Size
    }
    $setupName = "Stealth-Setup-$Version-$rid.exe"
    $setup = @(Get-ChildItem -LiteralPath $packageDir -Recurse -File -Filter $setupName)
    if ($setup.Count -gt 1) { throw "Expected at most one $setupName." }
    if ($setup.Count -eq 1) {
        $assets[$setupName] = Measure-Asset $setup[0]
        $entry.installerUrl = "$WorkerBaseUrl/v1/updates/installer/$rid"
        $entry.installerUpstreamUrl = "$releaseUrl/download/$Version/$setupName"
        $entry.installerSha256 = $assets[$setupName].Hash
        $entry.installerSizeBytes = $assets[$setupName].Size
    }
    $packages[$rid] = $entry
}

# Read the annotated version's changelog even when publishing from a newer tools checkout.
$changelog = Invoke-VersionGit $root @('show',"$($Commit):CHANGELOG.md")
if ($changelog.Code -ne 0) { throw 'Could not read the reviewed changelog.' }
$notes = [Collections.Generic.List[string]]::new()
$inSection = $false
foreach ($line in $changelog.Lines) {
    if ($line.StartsWith('## ')) {
        if ($inSection) { break }
        $inSection = $line -cmatch ('^##\s+' + [regex]::Escape($Version) + '(?:\s|$|·)')
    } elseif ($inSection -and $line -match '^[-*]\s+(.+)') {
        $notes.Add(($Matches[1] -replace '\[([^\]]+)\]\([^)]+\)', '$1').Replace('**','').Replace([char]96, [char]32).Trim())
    }
}
if (!$inSection) { throw 'The reviewed changelog has no section for this release.' }
$payload = [ordered]@{
    schemaVersion = 1; version = $Version; numericVersion = $numbers.NumericVersion; notes = $notes.ToArray()
    releaseUrl = "$releaseUrl/tag/$Version"; packages = $packages
}
if ($Plan) {
    [pscustomobject]@{ version = $Version; commit = $Commit; assets = $assets; feed = $payload; mode = 'offline' }
    return
}

$api = "https://api.github.com/repos/$RepoSlug"
function Get-ReleaseRecord([string]$Path) {
    if (!$UseGitHubCli) { return Invoke-RestMethod -Uri "$api/$Path" -MaximumRedirection 0 }
    # Ask the official CLI for public metadata only. Never expose its credentials to the Worker.
    $raw = & gh api --hostname github.com "repos/$RepoSlug/$Path"
    if ($LASTEXITCODE -ne 0) { throw 'GitHub release verification failed.' }
    return ConvertFrom-VersionJson ($raw -join [Environment]::NewLine)
}
$tag = Get-ReleaseRecord "git/ref/tags/$Version"
if ($tag.ref -cne $ref -or $tag.object.type -cne 'tag' -or $tag.object.sha -cne $tagId.Lines[0]) {
    throw 'The official GitHub tag differs from the reviewed annotated tag.'
}
$release = Get-ReleaseRecord "releases/tags/$Version"
if ($release.tag_name -cne $Version -or $release.html_url -cne $payload.releaseUrl -or
    $release.draft -isnot [bool] -or $release.draft -or $release.prerelease -isnot [bool] -or !$release.published_at -or
    !$release.body -or !$release.body.Contains("<!-- reviewed-source: $Commit -->") -or
    (!$release.prerelease -and $release.name -cne "Stealth $Version (Preview)")) {
    throw 'Complete the approved GitHub publication before promoting the update feed.'
}
foreach ($name in $assets.Keys) {
    $remote = @($release.assets | Where-Object name -CEQ $name)
    if ($remote.Count -ne 1 -or $remote[0].state -cne 'uploaded' -or
        $remote[0].browser_download_url -cne "$releaseUrl/download/$Version/$name" -or
        $remote[0].size -ne $assets[$name].Size -or $remote[0].digest -cne "sha256:$($assets[$name].Hash)") {
        throw "The immutable official release asset does not match the local file: $name"
    }
}
$payload.publishedAtUtc = ([DateTimeOffset]($release.published_at)).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
$manifest = $payload | ConvertTo-Json -Depth 8 -Compress
if ([Text.Encoding]::UTF8.GetByteCount($manifest) -gt 65536) { throw 'Update manifest exceeds 64 KiB.' }
if ($D1From) {
    # Emit a single compare-and-set for the authenticated D1 console, never account tables.
    # The input is either the first setup ("empty") or the unmodified GET response of the previous release.
    $value = $manifest.Replace("'", "''")
    if ($D1From -ceq 'empty') {
        $sql = "INSERT INTO app_releases(channel,version,manifest_json,updated_at) VALUES('latest','$Version','$value',unixepoch()) ON CONFLICT(channel) DO NOTHING"
    } else {
        $previous = (Get-Content -Raw -Encoding utf8 -LiteralPath $D1From).Trim()
        $last = ConvertFrom-VersionJson $previous
        $lastVersion = [string]$last.version
        if ((Get-ProductNumbers $lastVersion).Version -ge $numbers.Version) { throw 'D1 promotion requires a newer version.' }
        foreach ($rid in 'win-arm64','win-x64') {
            if ($last.packages.$rid.url -cne "$WorkerBaseUrl/v1/updates/download/$rid" -or
                $last.packages.$rid.sha256 -cnotmatch '^[0-9a-f]{64}\z') { throw 'Unexpected previous update origin or hash.' }
        }
        $comparison = $previous.Replace("'", "''")
        $sql = "UPDATE app_releases SET version='$Version',manifest_json='$value',updated_at=unixepoch() WHERE channel='latest' AND version='$lastVersion' AND manifest_json='$comparison'"
    }
    [pscustomobject]@{ version=$Version; commit=$Commit; mode='d1'; feed=$payload; sql="$sql RETURNING channel,version,updated_at;" }
    return
}
# Never reuse a credential associated with the previous workers.dev origin.
if ([string]::IsNullOrWhiteSpace($PublishToken)) { $PublishToken = $env:STEALTH_UPDATES_WIN_PUBLISH_TOKEN }
if ([string]::IsNullOrWhiteSpace($PublishToken)) {
    $tokenPath = Join-Path $env:LOCALAPPDATA 'StealthWorkspace\update-publish-token.updates.stealthworkspace.win.dpapi'
    if (Test-Path -LiteralPath $tokenPath -PathType Leaf) {
        $plain = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($tokenPath), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
        try { $PublishToken = [Text.Encoding]::UTF8.GetString($plain).Trim() }
        finally { [Array]::Clear($plain, 0, $plain.Length) }
    }
}
if ([string]::IsNullOrWhiteSpace($PublishToken)) { throw 'The official update feed publish credential is unavailable.' }
$body = [Text.Encoding]::UTF8.GetBytes($manifest)
try {
    $response = Invoke-RestMethod -Method Put -Uri "$WorkerBaseUrl/v1/updates/latest.json" -MaximumRedirection 0 -Headers @{ Authorization = "Bearer $PublishToken" } -ContentType 'application/json; charset=utf-8' -Body $body
} finally { $PublishToken = $null }
if ($response.ok -ne $true -or $response.version -cne $Version) { throw 'The official update feed did not confirm this version.' }
Write-Output "Published update feed for $Version at $Commit."
