#requires -Version 7.0
param(
    [Parameter(Mandatory)][ValidatePattern('^RC(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$')][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}$')][string]$Commit,
    [Parameter(Mandatory,ParameterSetName='Publish')][string]$Authorization,
    [Parameter(Mandatory,ParameterSetName='Repair')][switch]$RepairVerified,
    [string]$SourceRoot = (Join-Path $PSScriptRoot '..'),
    [string]$InstallRoot = $SourceRoot
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $SourceRoot).Path
$installRoot = (Resolve-Path -LiteralPath $InstallRoot).Path
$policy = Get-Content -LiteralPath (Join-Path $root 'version.json') -Raw | ConvertFrom-Json
$head = git -C $root rev-parse HEAD
$changes = @(git -C $root status --porcelain --untracked-files=normal)
$retryState = $policy.releaseStatus -ceq 'published' -and $policy.latestPublicRelease.baselineCommit -ceq $Commit
if ((!$RepairVerified -and $Authorization -cne "PUBLISH $Version@$Commit") -or ($RepairVerified -and (!$retryState -or $changes.Count))) {
    throw 'Approval must identify the reviewed release. Repair requires an already completed public ledger.'
}
if ($policy.productVersion -cne $Version -or (git -C $root rev-parse "refs/tags/$Version^{commit}") -cne $Commit -or
    (!$retryState -and ($head -cne $Commit -or $changes.Count)) -or
    ($retryState -and ($changes | Where-Object { $_ -notmatch '^ M (version\.json|CHANGELOG\.md)$' }))) { throw 'Use the reviewed worktree, with no pending product changes.' }
$run = Join-Path $installRoot ('artifacts/publications/' + $Version + '/' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$argsForRelease = @('--version',$Version,'--commit',$Commit)
function Invoke-Publication([string[]]$Arguments) {
    $priorSource = $env:STEALTH_REVIEWED_ROOT
    $priorInstall = $env:STEALTH_INSTALL_ROOT
    try {
        $env:STEALTH_REVIEWED_ROOT = $root
        $env:STEALTH_INSTALL_ROOT = $installRoot
        & node (Join-Path $PSScriptRoot 'publication.mjs') @Arguments
        if ($LASTEXITCODE) { throw 'The public channel or installed build verification did not pass. See the per-channel report.' }
    } finally {
        $env:STEALTH_REVIEWED_ROOT = $priorSource
        $env:STEALTH_INSTALL_ROOT = $priorInstall
    }
}
$report = Join-Path $run 'channels.json'
Invoke-Publication (@('verify') + $argsForRelease + @('--output',$report))
$rid = 'win-' + [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$cache = Join-Path $installRoot "artifacts/published/$Version"
[void][IO.Directory]::CreateDirectory($cache)
$remote = "https://github.com/canonliuliang/StealthWorkspace/releases/download/$Version"
$observed = (Get-Content -LiteralPath $report -Raw | ConvertFrom-Json).archiveSha256
$archives = @("Stealth-$Version-win-arm64.zip","Stealth-$Version-win-x64.zip")
$sumLines = @($archives | ForEach-Object { $observed.$_ + '  ' + $_ })
function Test-RemoteBytes([string]$Path,[string]$Name) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    if ($Name.EndsWith('.zip')) { return (Get-FileHash -LiteralPath $Path).Hash.ToLowerInvariant() -ceq $observed.$Name }
    $lines = @(Get-Content -LiteralPath $Path)
    return $lines.Count -eq $sumLines.Count -and !(Compare-Object $sumLines $lines -CaseSensitive)
}
foreach ($name in $archives + 'SHA256SUMS.txt') {
    $path = Join-Path $cache $name
    if (Test-RemoteBytes $path $name) { continue }
    $partial = Join-Path $run ($name + '.partial')
    Invoke-WebRequest -Uri "$remote/$name" -OutFile $partial
    if (!(Test-RemoteBytes $partial $name)) { throw "Incomplete public download: $name" }
    if ([IO.File]::Exists($path)) { [IO.File]::Replace($partial, $path, (Join-Path $run ($name + '.previous'))) }
    else { [IO.File]::Move($partial, $path) }
}
& (Join-Path $PSScriptRoot 'Test-ReleaseAssets.ps1') -Directory $cache -Version $Version -ExpectedCommit $Commit
$needsInstall = $true
if ($retryState) {
    try { & "$PSScriptRoot/Confirm-PublicInstall.ps1" -Version $Version -Commit $Commit -Observation $report -InstallRoot $installRoot; $needsInstall = $false }
    catch { Write-Output 'Restoring the reviewed public program files from the verified archive.' }
}
if ($needsInstall) {
    $snapshot = Join-Path $run 'snapshot.json'
    Invoke-Publication (@('snapshot') + $argsForRelease + @('--output',$snapshot))
    $candidate = Join-Path $run 'candidate'
    [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $cache "Stealth-$Version-$rid.zip"), $candidate)
    try {
        & (Join-Path $PSScriptRoot 'Version.ps1') -Action Verify -Root $root -ArtifactDirectory $candidate -ExpectedHead $Commit -RequireClean -VersionFile $snapshot | Out-Null
        & (Join-Path $PSScriptRoot 'Update-Local.ps1') -CandidateDirectory $candidate -WorkspaceRoot $installRoot -SkipShortcuts
    } finally {
        $actual = (Resolve-Path -LiteralPath $candidate).Path
        if ([IO.Path]::GetDirectoryName($actual) -ne $run -or (Split-Path $actual -Leaf) -ne 'candidate' -or
            ((Get-Item -LiteralPath $actual).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-ChildItem -LiteralPath $actual -Force -Recurse -Attributes ReparsePoint | Select-Object -First 1)) { throw 'Unexpected staging path was retained.' }
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
if ($RepairVerified) {
    & "$PSScriptRoot/Confirm-PublicInstall.ps1" -Version $Version -Commit $Commit -Observation $report -InstallRoot $installRoot
    return
}
Invoke-Publication (@('record') + $argsForRelease + @('--authorization',$Authorization,'--output',$report))
git -C $root diff --quiet HEAD -- version.json CHANGELOG.md
if ($LASTEXITCODE -eq 1) {
    git -C $root commit --only -m "Record verified publication of $Version" -- version.json CHANGELOG.md
    if ($LASTEXITCODE) { throw 'The publication record is verified. Retry the local metadata commit.' }
} elseif ($LASTEXITCODE) { throw 'Cannot compare publication metadata to Git.' }
Write-Output "Installed public release verified and recorded locally. Channel evidence: $report"
