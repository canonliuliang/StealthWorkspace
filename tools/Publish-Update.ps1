#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}\z')][string]$Commit,
    [string]$Authorization,
    [string]$PackageRoot,
    [ValidateSet('https://stealth-cloud-sync.stealth-sync-liu.workers.dev')][string]$WorkerBaseUrl = 'https://stealth-cloud-sync.stealth-sync-liu.workers.dev',
    [ValidateSet('canonliuliang/StealthWorkspace')][string]$RepoSlug = 'canonliuliang/StealthWorkspace',
    [string]$PublishToken,
    [switch]$Plan,
    [switch]$SkipGitHubUpload,
    [switch]$Prerelease,
    [string]$SourceRoot = (Join-Path $PSScriptRoot '..')
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Version.Common.ps1')
$numbers = Get-ProductNumbers $Version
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
    version = $Version; numericVersion = $numbers.NumericVersion; notes = $notes.ToArray()
    releaseUrl = "$releaseUrl/tag/$Version"; packages = $packages
}
if ($Plan) {
    [pscustomobject]@{ version = $Version; commit = $Commit; assets = $assets; feed = $payload; mode = 'offline' }
    return
}

$api = "https://api.github.com/repos/$RepoSlug"
$tag = Invoke-RestMethod -Uri "$api/git/ref/tags/$Version" -MaximumRedirection 0
if ($tag.ref -cne $ref -or $tag.object.type -cne 'tag' -or $tag.object.sha -cne $tagId.Lines[0]) {
    throw 'The official GitHub tag differs from the reviewed annotated tag.'
}
$release = Invoke-RestMethod -Uri "$api/releases/tags/$Version" -MaximumRedirection 0
if ($release.tag_name -cne $Version -or $release.html_url -cne $payload.releaseUrl -or
    $release.draft -ne $false -or $release.prerelease -ne $true -or !$release.published_at) {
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
# Resolve the credential only after local and public provenance checks. Never send it on redirects.
if ([string]::IsNullOrWhiteSpace($PublishToken)) { $PublishToken = $env:STEALTH_UPDATE_PUBLISH_TOKEN }
if ([string]::IsNullOrWhiteSpace($PublishToken)) {
    $tokenPath = Join-Path $env:LOCALAPPDATA 'StealthWorkspace\update-publish-token.dpapi'
    if (Test-Path -LiteralPath $tokenPath -PathType Leaf) {
        $plain = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($tokenPath), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
        try { $PublishToken = [Text.Encoding]::UTF8.GetString($plain).Trim() }
        finally { [Array]::Clear($plain, 0, $plain.Length) }
    }
}
if ([string]::IsNullOrWhiteSpace($PublishToken)) { throw 'The official update feed publish credential is unavailable.' }
$body = [Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Depth 8))
try {
    $response = Invoke-RestMethod -Method Put -Uri "$WorkerBaseUrl/v1/updates/latest.json" -MaximumRedirection 0 -Headers @{ Authorization = "Bearer $PublishToken" } -ContentType 'application/json; charset=utf-8' -Body $body
} finally { $PublishToken = $null }
if ($response.ok -ne $true -or $response.version -cne $Version) { throw 'The official update feed did not confirm this version.' }
Write-Output "Published update feed for $Version at $Commit."
