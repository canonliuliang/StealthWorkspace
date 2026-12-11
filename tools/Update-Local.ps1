param(
    [string]$CandidateDirectory,
    [string]$PublishDirectory,
    [string]$WorkspaceRoot = (Join-Path $PSScriptRoot '..'),
    [switch]$SkipShortcuts
)
$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path -LiteralPath $WorkspaceRoot).Path
$architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
if (!$PublishDirectory) {
    $PublishDirectory = Join-Path $projectRoot "bin\Release\net10.0-windows10.0.26100.0\win-$architecture\publish"
}
$runRoot = Join-Path $projectRoot ('artifacts\local-update-' + [guid]::NewGuid().ToString('N'))
if (!$CandidateDirectory) {
    $policy = Get-Content -LiteralPath (Join-Path $projectRoot 'version.json') -Raw | ConvertFrom-Json
    if ($policy.releaseStatus -eq 'published') {
        & (Join-Path $PSScriptRoot 'Sync-PublicVersion.ps1') -Version $policy.productVersion -Commit $policy.latestPublicRelease.baselineCommit -RepairVerified
        return
    }
    $package = Join-Path $projectRoot "artifacts/local-builds/$($policy.productVersion)/win-$architecture"
    & (Join-Path $PSScriptRoot 'Build-Release.ps1') -Runtime "win-$architecture" -OutputDirectory $package
    $CandidateDirectory = Join-Path $package 'app'
}
$candidateRoot = (Resolve-Path -LiteralPath $CandidateDirectory).Path.TrimEnd('\')
$publishRoot = [IO.Path]::GetFullPath($PublishDirectory).TrimEnd('\')
$workspacePrefix = $projectRoot.TrimEnd('\') + '\'
$installedApp = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'StealthWorkspace\App'
if (!$candidateRoot.StartsWith($workspacePrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Candidate must be inside the project.' }
if (!$publishRoot.StartsWith($workspacePrefix, [StringComparison]::OrdinalIgnoreCase) -and
    ($publishRoot -ne $installedApp -or !(Test-Path -LiteralPath (Join-Path $installedApp 'StealthWorkspace.exe') -PathType Leaf))) {
    throw 'Select a project directory or the existing standard per-user installation.'
}
function Assert-PlainProgramPath([string]$Path) {
    for ($ancestor = $Path; $ancestor; $ancestor = [IO.Path]::GetDirectoryName($ancestor)) {
        $entry = Get-Item -LiteralPath $ancestor -Force -ErrorAction SilentlyContinue
        if ($entry -and ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Redirected release path: $ancestor" }
    }
}
function Install-ProgramFile([string]$Source, [string]$Target) {
    Assert-PlainProgramPath $Target
    $temporary = Join-Path ([IO.Path]::GetDirectoryName($Target)) ('.swap-' + [guid]::NewGuid().ToString('N'))
    $output = [IO.File]::Open($temporary, 'CreateNew', 'Write', 'None')
    try {
        try {
            $inputFile = [IO.File]::OpenRead($Source)
            try { $inputFile.CopyTo($output) } finally { $inputFile.Dispose() }
        } finally { $output.Dispose() }
        [IO.File]::Move($temporary, $Target, $true)
    } finally { [IO.File]::Delete($temporary) }
}
foreach ($path in @($candidateRoot, $publishRoot)) {
    Assert-PlainProgramPath $path
}
if ($candidateRoot.Equals($publishRoot, [StringComparison]::OrdinalIgnoreCase) -or
    $candidateRoot.StartsWith($publishRoot + '\', [StringComparison]::OrdinalIgnoreCase) -or
    $publishRoot.StartsWith($candidateRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Candidate and installed directories must be separate.' }

# Use the app's production single-instance lease. A second launch during the
# copy must not load a mixture of old and new DLLs. Diagnostic instances have
# distinct leases, as defined in Services/SingleInstance.cs.
$createdLease = $false
if ('System.Threading.NamedWaitHandleOptions' -as [type]) {
    $scope = [Threading.NamedWaitHandleOptions]::new()
    $scope.CurrentUserOnly = $scope.CurrentSessionOnly = $true
    $updateLease = [Threading.Mutex]::new($true, 'Local\StealthWorkspace.Instance.v1', $scope, [ref]$createdLease)
} else {
    $userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl = [Security.AccessControl.MutexSecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner($userSid)
    $acl.AddAccessRule([Security.AccessControl.MutexAccessRule]::new($userSid, 'FullControl', 'Allow'))
    $updateLease = [Threading.Mutex]::new($true, 'Local\StealthWorkspace.Instance.v1', [ref]$createdLease, $acl)
}
if (!$createdLease) {
    $updateLease.Dispose()
    throw 'The app is running or another update owns its lease. Close the installed window normally before updating.'
}
try {
$exe = Join-Path $publishRoot 'StealthWorkspace.exe'
if (Get-Process -Name StealthWorkspace -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
    throw 'The installed app is still running. Close its window normally before updating; this script never terminates a browser session.'
}
foreach ($required in @('StealthWorkspace.exe', 'StealthWorkspace.dll', 'StealthWorkspace.deps.json',
    'StealthWorkspace.runtimeconfig.json', 'StealthWorkspace.pri', 'Assets\AppIcon.ico', 'Assets\AppIcon.png')) {
    if (!(Test-Path -LiteralPath (Join-Path $candidateRoot $required) -PathType Leaf)) { throw "Incomplete candidate: $required" }
}
$supportsAbout = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $candidateRoot 'StealthWorkspace.dll'))).Contains('StealthWorkspace.PackageStartup.About.v1')
& (Join-Path $PSScriptRoot 'Test-PackageStartup.ps1') -AppDirectory $candidateRoot -OutputDirectory (Join-Path $runRoot 'before-update') -CheckAbout:$supportsAbout

# Copy only the candidate's program files. Never mirror, clean, move or remove
# the installed folder, which can contain the user's portable WorkspaceData.
$files = @(Get-ChildItem -LiteralPath $candidateRoot -File -Recurse -Force | Sort-Object FullName)
$entries = foreach ($file in $files) {
    $relative = $file.FullName.Substring($candidateRoot.Length + 1)
    if ($relative -match '(^|[\\/])(WorkspaceData|MediaVault|BrowserSessions|BrowserAccounts|IsolatedDownloads[^\\/]*|Stealth_WebProfile_[^\\/]*|StealthVault_Store)([\\/]|$)' -or
        $relative -match '(^|[\\/])(system_catalog\.dat|settings\.dat|remove\.dat|rotate\.dat|unlock-state\.dat|cloud_sync\.dat|app\.log|crash\.log)(\.|$)' -or
        $file.Extension -in '.svault','.swbackup','.swtransfer','.svbackup','.dmp','.key','.pfx') { throw "Candidate contains private data: $relative" }
    $target = [IO.Path]::GetFullPath((Join-Path $publishRoot $relative))
    if (!$target.StartsWith($publishRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid release file path.' }
    # Check every existing ancestor, not just the top-level destination.
    foreach ($start in @($file.FullName, $target)) {
        Assert-PlainProgramPath $start
    }
    [pscustomobject]@{ Relative = $relative; Source = $file.FullName; Target = $target;
        SHA256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash; Existed = (Test-Path -LiteralPath $target -PathType Leaf);
        PreviousSHA256 = $(if (Test-Path -LiteralPath $target -PathType Leaf) { (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash } else { $null }) }
}

$entries = @($entries | Where-Object { !$_.Existed -or $_.SHA256 -ne $_.PreviousSHA256 })
$backupRoot = Join-Path $projectRoot ('artifacts\release-backups\' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
$backupAncestor = $backupRoot
while ($backupAncestor.StartsWith($workspacePrefix, [StringComparison]::OrdinalIgnoreCase)) {
    if ((Test-Path -LiteralPath $backupAncestor) -and ((Get-Item -LiteralPath $backupAncestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Backup path traverses a junction or symbolic link: $backupAncestor"
    }
    $backupAncestor = [IO.Path]::GetDirectoryName($backupAncestor)
}
New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
foreach ($entry in $entries | Where-Object Existed) {
    $backup = Join-Path $backupRoot $entry.Relative
    New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($backup)) -Force | Out-Null
    Copy-Item -LiteralPath $entry.Target -Destination $backup
    if ((Get-FileHash -LiteralPath $backup -Algorithm SHA256).Hash -ne $entry.PreviousSHA256) { throw "Backup verification failed: $($entry.Relative)" }
}
$entries | Select-Object Relative, SHA256, PreviousSHA256, Existed | ConvertTo-Json -Depth 3 |
    Set-Content -LiteralPath (Join-Path $backupRoot 'update-manifest.json') -Encoding utf8

$written = [Collections.Generic.List[object]]::new()
try {
    foreach ($entry in $entries) {
        New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($entry.Target)) -Force | Out-Null
        $written.Add($entry) # include a partially failed copy in rollback
        Install-ProgramFile $entry.Source $entry.Target
        if ((Get-FileHash -LiteralPath $entry.Target -Algorithm SHA256).Hash -ne $entry.SHA256) { throw "Copy verification failed: $($entry.Relative)" }
    }
    & (Join-Path $PSScriptRoot 'Test-PackageStartup.ps1') -AppDirectory $publishRoot -OutputDirectory (Join-Path $runRoot 'after-update') -CheckAbout:$supportsAbout
} catch {
    $failure = $_
    $rollbackFailures = [Collections.Generic.List[string]]::new()
    foreach ($entry in $written) {
        try {
            if ($entry.Existed) {
                if ((Test-Path -LiteralPath $entry.Target -PathType Leaf) -and
                    (Get-FileHash -LiteralPath $entry.Target -Algorithm SHA256).Hash -eq $entry.PreviousSHA256) { continue }
                Install-ProgramFile (Join-Path $backupRoot $entry.Relative) $entry.Target
                if ((Get-FileHash -LiteralPath $entry.Target -Algorithm SHA256).Hash -ne $entry.PreviousSHA256) { throw 'Restored file hash differs.' }
            } elseif (Test-Path -LiteralPath $entry.Target -PathType Leaf) {
                # Only remove a new program file attempted by this transaction.
                # No directory deletion and no user-data path can enter this list.
                Remove-Item -LiteralPath $entry.Target -Force
            }
        } catch { $rollbackFailures.Add($entry.Relative + ': ' + $_.Exception.Message) }
    }
    if ($rollbackFailures.Count) { throw "Update and rollback failed. Keep the app closed; restore program files from $backupRoot. $failure Rollback: $($rollbackFailures -join ' | ')" }
    throw "Update failed; overwritten program files restored from $backupRoot. $failure"
}
if (!$SkipShortcuts) { & (Join-Path $PSScriptRoot 'Install-Shortcuts.ps1') -PublishDirectory $publishRoot }
[pscustomobject]@{ InstalledDirectory = $publishRoot; BackupDirectory = $backupRoot; VerifiedProgramFiles = $files.Count; ChangedProgramFiles = $entries.Count; PreservedDataDirectory = (Join-Path $publishRoot 'WorkspaceData') }
} finally {
    $updateLease.ReleaseMutex()
    $updateLease.Dispose()
}
