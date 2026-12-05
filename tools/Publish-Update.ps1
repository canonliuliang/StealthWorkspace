#requires -Version 7.0
param(
    [Parameter(Mandatory)][ValidatePattern('^RC(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')][string]$Version,
    [string]$PackageRoot,
    [string]$WorkerBaseUrl = 'https://stealth-cloud-sync.stealth-sync-liu.workers.dev',
    [string]$RepoSlug = 'canonliuliang/StealthWorkspace',
    [string]$PublishToken = $env:STEALTH_UPDATE_PUBLISH_TOKEN,
    [switch]$SkipGitHubUpload,
    [switch]$Prerelease,
    [string]$SourceRoot = (Join-Path $PSScriptRoot '..')
)
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path -LiteralPath $SourceRoot).Path
$WorkerBaseUrl = $WorkerBaseUrl.TrimEnd('/')

if (!$PackageRoot) {
    $relDir = Join-Path $repoRoot "artifacts/release-builds/$Version"
    $locDir = Join-Path $repoRoot "artifacts/local-builds/$Version"
    $PackageRoot = if (Test-Path -LiteralPath $relDir -PathType Container) { $relDir } else { $locDir }
}
$pkgRoot = (Resolve-Path -LiteralPath $PackageRoot).Path

# Load DPAPI-protected per-user publish token if not supplied via parameter or env var
if ([string]::IsNullOrWhiteSpace($PublishToken)) {
    $tokenPath = Join-Path $env:LOCALAPPDATA 'StealthWorkspace\update-publish-token.dpapi'
    if (Test-Path -LiteralPath $tokenPath -PathType Leaf) {
        Add-Type -AssemblyName System.Security
        $protected = [IO.File]::ReadAllBytes($tokenPath)
        $plain = [Security.Cryptography.ProtectedData]::Unprotect($protected, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
        $PublishToken = [Text.Encoding]::UTF8.GetString($plain).Trim()
    }
}
if ([string]::IsNullOrWhiteSpace($PublishToken)) {
    throw 'Missing publish token. Pass -PublishToken, set $env:STEALTH_UPDATE_PUBLISH_TOKEN, or store DPAPI token at %LOCALAPPDATA%\StealthWorkspace\update-publish-token.dpapi.'
}

# Parse release notes for $Version from CHANGELOG.md
$changelogPath = Join-Path $repoRoot 'CHANGELOG.md'
$notes = [Collections.Generic.List[string]]::new()
$inSection = $false
foreach ($raw in Get-Content -LiteralPath $changelogPath) {
    $line = $raw.Trim()
    if ($line.StartsWith('## ')) {
        if ($inSection) { break }
        $heading = $line.Substring(3).TrimStart('[', '*', ' ')
        if ($heading -match ("^" + [regex]::Escape($Version) + "(?:\s|$|·)")) {
            $inSection = $true
        }
        continue
    }
    if ($inSection -and ($line.StartsWith('- ') -or $line.StartsWith('* '))) {
        $cleaned = ($line.Substring(2) -replace '\[([^\]]+)\]\([^)]+\)', '$1').Replace('**', '').Replace('`', '').Trim()
        if ($cleaned.Length -gt 0) { $notes.Add($cleaned) }
    }
}

$packages = [ordered]@{}
$uploadFiles = [Collections.Generic.List[string]]::new()
$shaLines = [Collections.Generic.List[string]]::new()
$numericVersion = $null

foreach ($rid in @('win-x64', 'win-arm64')) {
    $ridDir = Join-Path $pkgRoot $rid
    $zipName = "Stealth-$Version-$rid.zip"
    $zipPath = Join-Path $ridDir $zipName
    if (!(Test-Path -LiteralPath $zipPath -PathType Leaf)) {
        throw "Missing package archive for ${rid}: $zipPath"
    }
    $zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $zipSize = (Get-Item -LiteralPath $zipPath).Length
    $uploadFiles.Add($zipPath)
    $shaLines.Add("$zipHash  $zipName")

    $manifestPath = Join-Path $ridDir 'app\build-manifest.json'
    if (!$numericVersion -and (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        $bm = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        $numericVersion = $bm.numericVersion
    }

    $ghZipUrl = "https://github.com/$RepoSlug/releases/download/$Version/$zipName"
    $entry = [ordered]@{
        url       = "$WorkerBaseUrl/v1/updates/download/$rid"
        directUrl = $ghZipUrl
        sha256    = $zipHash
        sizeBytes = $zipSize
    }

    $setupName = "Stealth-Setup-$Version-$rid.exe"
    $setupPath = Join-Path $ridDir $setupName
    if (Test-Path -LiteralPath $setupPath -PathType Leaf) {
        $setupHash = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $uploadFiles.Add($setupPath)
        $shaLines.Add("$setupHash  $setupName")
        $entry.installerUrl = "$WorkerBaseUrl/v1/updates/installer/$rid"
        $entry.installerUpstreamUrl = "https://github.com/$RepoSlug/releases/download/$Version/$setupName"
        $entry.installerSha256 = $setupHash
    }

    $packages[$rid] = $entry
}

$combinedSumsPath = Join-Path $pkgRoot 'SHA256SUMS.txt'
$shaLines | Set-Content -LiteralPath $combinedSumsPath -Encoding ascii
$uploadFiles.Add($combinedSumsPath)

if (!$SkipGitHubUpload) {
    $gh = Get-Command 'gh' -ErrorAction SilentlyContinue
    if (!$gh) { throw 'GitHub CLI (gh) is required to upload release assets. Install gh or pass -SkipGitHubUpload after uploading assets manually.' }

    $notesFile = [IO.Path]::GetTempFileName()
    try {
        ($notes | ForEach-Object { "- $_" }) | Set-Content -LiteralPath $notesFile -Encoding utf8
        $existing = & gh release view $Version --repo $RepoSlug 2>$null
        if ($LASTEXITCODE -eq 0) {
            Write-Output "Updating existing GitHub Release $Version..."
            & gh release upload $Version @uploadFiles --repo $RepoSlug --clobber
            if ($LASTEXITCODE -ne 0) { throw 'gh release upload failed.' }
        } else {
            Write-Output "Creating GitHub Release $Version..."
            $createArgs = @('release', 'create', $Version) + $uploadFiles + @('--repo', $RepoSlug, '--title', "Stealth $Version", '--notes-file', $notesFile)
            if ($Prerelease) { $createArgs += '--prerelease' }
            & gh @createArgs
            if ($LASTEXITCODE -ne 0) { throw 'gh release create failed.' }
        }
    } finally {
        Remove-Item -LiteralPath $notesFile -ErrorAction SilentlyContinue
    }
}

$manifestPayload = [ordered]@{
    version        = $Version
    numericVersion = $numericVersion
    publishedAtUtc = [DateTime]::UtcNow.ToString('o')
    notes          = @($notes)
    releaseUrl     = "https://github.com/$RepoSlug/releases/tag/$Version"
    packages       = $packages
}

$bodyJson = $manifestPayload | ConvertTo-Json -Depth 8
$resp = Invoke-RestMethod -Method Put `
    -Uri "$WorkerBaseUrl/v1/updates/latest.json" `
    -Headers @{ Authorization = "Bearer $PublishToken" } `
    -ContentType 'application/json; charset=utf-8' `
    -Body ([Text.Encoding]::UTF8.GetBytes($bodyJson))

Write-Output "Published update feed to $WorkerBaseUrl/v1/updates/latest.json -> version=$($resp.version)"
