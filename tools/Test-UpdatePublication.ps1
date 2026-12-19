#requires -Version 7.0
# Offline contract regression using existing public archives. No network cmdlets or credentials are used.
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Commit,
    [Parameter(Mandatory)][string]$PackageRoot
)
$ErrorActionPreference = 'Stop'
$publish = Join-Path $PSScriptRoot 'Publish-Update.ps1'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$argsForRelease = @{ Version = $Version; Commit = $Commit; PackageRoot = $PackageRoot; SourceRoot = $root }
$tagObject = git -C $root rev-parse "refs/tags/$Version"
if ($LASTEXITCODE) { throw 'The fixture needs an existing annotated tag.' }
$repo = 'canonliuliang/StealthWorkspace'
$uriBase = "https://api.github.com/repos/$repo"
$origin = 'https://updates.stealthworkspace.win'
$worker = "$origin/v1/updates/latest.json"
$envCalls = [Collections.Generic.List[string]]::new()
$fixture = @{ badDigest = $false; tag = $tagObject; promoted = $false; proof = $true }
function Invoke-RestMethod($Uri, $Method, $Headers, $ContentType, $Body, $MaximumRedirection) {
    $envCalls.Add([string]$Uri)
    if ($null -eq $MaximumRedirection -or $MaximumRedirection -ne 0) { throw 'Unexpected redirect policy.' }
    switch -CaseSensitive ($Uri) {
        "$uriBase/git/ref/tags/$Version" {
            if ($Headers) { throw 'Unexpected request credentials.' }
            return @{ ref="refs/tags/$Version"; object=@{ type='tag'; sha=$fixture.tag } }
        }
        "$uriBase/releases/tags/$Version" {
            if ($Headers) { throw 'Unexpected request credentials.' }
            $assets = foreach ($name in $expectedPlan.assets.Keys) {
                $asset = $expectedPlan.assets[$name]
                $hash = if ($fixture.badDigest) { '0' * 64 } else { $asset.Hash }
                @{ name=$name; digest="sha256:$hash"; size=$asset.Size; state='uploaded'
                   browser_download_url="https://github.com/$repo/releases/download/$Version/$name" }
            }
            return @{ tag_name=$Version; html_url="https://github.com/$repo/releases/tag/$Version"; prerelease=(!$fixture.promoted)
                      name="Stealth $Version (Preview)"; body=$(if($fixture.proof){"<!-- reviewed-source: $Commit -->"}else{"missing"})
                      draft=$false; published_at='2026-01-02T03:04:05Z'; assets=@($assets) }
        }
        $worker {
            $payload = [Text.Encoding]::UTF8.GetString($Body) | ConvertFrom-Json
            if ($Method -cne 'Put' -or $Headers.Authorization -cne 'Bearer fixed-offline-fixture' -or
                $payload.version -cne $Version -or $payload.packages.'win-arm64'.sha256 -cne $expectedPlan.feed.packages.'win-arm64'.sha256) {
                throw 'Unexpected update feed request.'
            }
            return @{ ok=$true; version=$Version }
        }
        default { throw 'Unexpected outbound request.' }
    }
}
function Expect-Rejection([scriptblock]$Action, [int]$ExpectedReads, [string]$Pattern) {
    $envCalls.Clear()
    try { & $Action | Out-Null }
    catch {
        if ($_.Exception.Message -notmatch $Pattern -or $envCalls.Count -ne $ExpectedReads -or $envCalls.Contains($worker)) { throw }
        return
    }
    throw 'Expected rejection.'
}
$expectedPlan = & $publish @argsForRelease -Plan
if ($envCalls.Count -ne 0 -or $expectedPlan.mode -cne 'offline' -or $expectedPlan.assets.Count -lt 3) { throw 'Invalid offline plan.' }
foreach ($rid in 'win-x64','win-arm64') {
    $entry = $expectedPlan.feed.packages.$rid
    if ($entry.url -cne "$origin/v1/updates/download/$rid" -or
        $entry.directUrl -cne "https://github.com/$repo/releases/download/$Version/Stealth-$Version-$rid.zip" -or
        ($entry.installerUrl -and ($entry.installerUrl -cne "$origin/v1/updates/installer/$rid" -or
        $entry.installerSizeBytes -ne $expectedPlan.assets["Stealth-Setup-$Version-$rid.exe"].Size))) {
        throw 'Unexpected update destination or installer size.'
    }
}
$approval = "PUBLISH $Version@$Commit"
Expect-Rejection { & $publish @argsForRelease -Authorization 'incorrect' -PublishToken 'fixed-offline-fixture' } 0 'explicit authorization'
Expect-Rejection { & $publish @argsForRelease -WorkerBaseUrl 'https://fixture.invalid' -Plan } 0 'ValidateSet|参数|validat'
Expect-Rejection { & $publish @argsForRelease -WorkerBaseUrl 'https://stealth-cloud-sync.stealth-sync-liu.workers.dev' -Plan } 0 'ValidateSet|参数|validat'
Expect-Rejection { & $publish @argsForRelease -WorkerBaseUrl 'https://sync.stealthworkspace.win' -Plan } 0 'ValidateSet|参数|validat'
Expect-Rejection { & $publish @argsForRelease -D1From empty -Plan } 0 'cannot use offline'
Expect-Rejection { & $publish @argsForRelease -D1From empty -Authorization 'incorrect' } 0 'explicit authorization'
$fixture.tag = '0' * 40
Expect-Rejection { & $publish @argsForRelease -Authorization $approval -PublishToken 'fixed-offline-fixture' } 1 'official GitHub tag differs'
$fixture.tag = $tagObject
$fixture.badDigest = $true
Expect-Rejection { & $publish @argsForRelease -Authorization $approval -PublishToken 'fixed-offline-fixture' } 2 'immutable official release asset'
Expect-Rejection { & $publish @argsForRelease -Authorization $approval -D1From empty } 2 'immutable official release asset'
$fixture.badDigest = $false
$envCalls.Clear()
$fixture.promoted = $true
$fixture.proof = $false
Expect-Rejection { & $publish @argsForRelease -Authorization $approval -D1From empty } 2 'Complete the approved GitHub publication'
$fixture.proof = $true
$envCalls.Clear()
$first = & $publish @argsForRelease -Authorization $approval -D1From empty
if ($envCalls.Count -ne 2 -or $envCalls.Contains($worker) -or $first.mode -cne 'd1' -or
    !$first.sql.StartsWith('INSERT INTO app_releases(') -or !$first.sql.Contains('ON CONFLICT(channel) DO NOTHING RETURNING')) {
    throw 'First deployment could overwrite the existing release or contact a live Worker.'
}
$priorFile = [IO.Path]::GetTempFileName()
try {
    $first.feed | ConvertTo-Json -Depth 8 -Compress | Set-Content -LiteralPath $priorFile -Encoding utf8
    Expect-Rejection { & $publish @argsForRelease -Authorization $approval -D1From $priorFile } 2 'requires a newer version'
    $first.feed.version = 'RC0.0.0'
    $first.feed.notes = @("It's a fixture")
    $first.feed | ConvertTo-Json -Depth 8 -Compress | Set-Content -LiteralPath $priorFile -Encoding utf8
    $envCalls.Clear()
    $next = & $publish @argsForRelease -Authorization $approval -D1From $priorFile
    if ($envCalls.Count -ne 2 -or $envCalls.Contains($worker) -or !$next.sql.StartsWith('UPDATE app_releases SET ') -or
        !$next.sql.Contains("WHERE channel='latest' AND version='RC0.0.0' AND manifest_json=") -or
        !$next.sql.Contains("It''s a fixture")) { throw 'D1 promotion did not bind the exact prior release.' }
    $first.feed.packages.'win-arm64'.url = 'https://sync.stealthworkspace.win/v1/updates/download/win-arm64'
    $first.feed | ConvertTo-Json -Depth 8 -Compress | Set-Content -LiteralPath $priorFile -Encoding utf8
    Expect-Rejection { & $publish @argsForRelease -Authorization $approval -D1From $priorFile } 2 'Unexpected previous update origin'
} finally { Remove-Item -LiteralPath $priorFile }
$envCalls.Clear()
& $publish @argsForRelease -Authorization $approval -PublishToken 'fixed-offline-fixture' | Out-Null
if ($envCalls.Count -ne 3 -or $envCalls[2] -cne $worker) { throw 'The canonical update was not confirmed exactly once.' }
Write-Output 'PASS offline plan, authorization, new origin, annotated tag, immutable assets, guarded D1 and authenticated Worker promotion.'
