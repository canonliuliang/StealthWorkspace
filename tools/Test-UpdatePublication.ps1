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
$worker = 'https://stealth-cloud-sync.stealth-sync-liu.workers.dev/v1/updates/latest.json'
$envCalls = [Collections.Generic.List[string]]::new()
$fixture = @{ badDigest = $false; tag = $tagObject }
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
            return @{ tag_name=$Version; html_url="https://github.com/$repo/releases/tag/$Version"; prerelease=$true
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
$approval = "PUBLISH $Version@$Commit"
Expect-Rejection { & $publish @argsForRelease -Authorization 'incorrect' -PublishToken 'fixed-offline-fixture' } 0 'explicit authorization'
Expect-Rejection { & $publish @argsForRelease -WorkerBaseUrl 'https://fixture.invalid' -Plan } 0 'ValidateSet|参数|validat'
$fixture.tag = '0' * 40
Expect-Rejection { & $publish @argsForRelease -Authorization $approval -PublishToken 'fixed-offline-fixture' } 1 'official GitHub tag differs'
$fixture.tag = $tagObject
$fixture.badDigest = $true
Expect-Rejection { & $publish @argsForRelease -Authorization $approval -PublishToken 'fixed-offline-fixture' } 2 'immutable official release asset'
$fixture.badDigest = $false
$envCalls.Clear()
& $publish @argsForRelease -Authorization $approval -PublishToken 'fixed-offline-fixture' | Out-Null
if ($envCalls.Count -ne 3 -or $envCalls[2] -cne $worker) { throw 'The canonical update was not confirmed exactly once.' }
Write-Output 'PASS offline plan, authorization, destination, annotated tag, immutable assets and fixed-origin promotion.'
