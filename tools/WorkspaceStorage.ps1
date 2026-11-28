<#
.SYNOPSIS
Measure project files or reclaim verified duplicate runtime files from disposable validation output.
.EXAMPLE
pwsh -File tools/WorkspaceStorage.ps1 -Mode Measure -ReportName storage-measure
.EXAMPLE
pwsh -File tools/WorkspaceStorage.ps1 -Mode Plan -ReportName storage-plan
.EXAMPLE
pwsh -File tools/WorkspaceStorage.ps1 -Mode Clean -ReportName storage-clean
.EXAMPLE
pwsh -File tools/WorkspaceStorage.ps1 -Mode Retention -Online
.EXAMPLE
pwsh -File tools/WorkspaceStorage.ps1 -Mode RetentionPlan -ReportName rotate-plan
.EXAMPLE
pwsh -File tools/WorkspaceStorage.ps1 -Mode RetentionClean -ReportName rotate-result
#>
[CmdletBinding()]
param(
    [ValidateSet('Measure','Plan','Clean','Retention','RetentionPlan','RetentionClean')][string]$Mode = 'Plan',
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_-]{0,70}$')][string]$ReportName,
    [switch]$Online
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd([IO.Path]::DirectorySeparatorChar)
$ignoreCase = [StringComparison]::OrdinalIgnoreCase
$comparison = [StringComparer]::OrdinalIgnoreCase
$reportDir = Join-Path $root 'artifacts/rc-governance'
$published = Join-Path $root 'artifacts/published'
$gitRoot = (& git -C $root rev-parse --show-toplevel)
if ($LASTEXITCODE -ne 0 -or ![IO.Path]::GetFullPath($gitRoot).Equals($root,$ignoreCase)) { throw 'The tools directory must belong to this checkout.' }

function Assert-Contained([string]$FullPath) {
    $full = [IO.Path]::GetFullPath($FullPath)
    if (!$full.StartsWith($root + [IO.Path]::DirectorySeparatorChar,$ignoreCase)) { throw 'Target is outside this checkout.' }
    $relative = [IO.Path]::GetRelativePath($root,$full)
    $part = $root
    foreach ($component in @('') + ($relative -split '[/\\]')) {
        if ($component) { $part = [IO.Path]::Combine($part,$component) }
        if (([IO.File]::Exists($part) -or [IO.Directory]::Exists($part)) -and
            ([IO.File]::GetAttributes($part) -band [IO.FileAttributes]::ReparsePoint)) { throw "Reparse path excluded: $relative" }
    }
    return $full
}
function Relative([string]$FullPath) { return [IO.Path]::GetRelativePath($root,$FullPath).Replace('\','/') }
function Write-Result($Value) {
    $json = $Value | ConvertTo-Json -Depth 12
    if ($ReportName) {
        $path = Assert-Contained (Join-Path $reportDir ($ReportName + '.json'))
        [void][IO.Directory]::CreateDirectory($reportDir)
        # Replacing the directory entry avoids modifying a file through an existing hard link.
        $temp = Join-Path $reportDir ([guid]::NewGuid().ToString('N') + '.tmp')
        try {
            [IO.File]::WriteAllText($temp,$json,[Text.UTF8Encoding]::new($false))
            [IO.File]::Move($temp,$path,$true)
        } finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
        Write-Output ("Report: " + (Relative $path))
    } else { Write-Output $json }
}
if ($Mode -eq 'Measure') {
    $data = & node (Join-Path $PSScriptRoot 'workspace-storage-measure.mjs') $root
    if ($LASTEXITCODE -ne 0) { throw 'The metadata scan failed.' }
    Write-Result ($data -join [Environment]::NewLine | ConvertFrom-Json)
    return
}

$openArchives = [Collections.Generic.List[IO.FileStream]]::new()
try {
$rotate = $Mode -in 'RetentionPlan','RetentionClean'
$catalog = $null
$retentionSource = 'Checked-in historical snapshot. Newer or unverified releases remain protected.'
$known = @(Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'storage-public-baseline.json') | ConvertFrom-Json -AsHashtable)
if ($Online -or $rotate) {
    . (Join-Path $PSScriptRoot 'WorkspaceStorage.Public.ps1')
    try {
        $canonicalDirs = if ([IO.Directory]::Exists($published)) { (Get-ChildItem -LiteralPath (Assert-Contained $published) -Directory -Force).Name } else { @() }
        $catalog = Get-StorageReleaseCatalog $canonicalDirs
        $declared = (Get-Content -LiteralPath (Join-Path $root 'version.json') -Raw | ConvertFrom-Json).latestPublicRelease
        if ($declared -and ([datetimeoffset]$catalog.latest[0].publishedAt -lt [datetimeoffset]$declared.publishedAtUtc -or
            ([datetimeoffset]$catalog.latest[0].publishedAt -eq [datetimeoffset]$declared.publishedAtUtc -and $catalog.latest[0].tag -cne $declared.tag))) { throw 'Official inventory predates the local public release record.' }
        $known = @($catalog.latest)
        $retentionSource = 'Current official GitHub releases, publication timestamps, checksums and reachable two-architecture assets.'
    } catch { $catalog=$null; Write-Warning 'Official release order or recovery assets unavailable. Canonical archives will be preserved.' }
}

$publicStatus = [Collections.Generic.List[object]]::new()
$witnesses = [Collections.Generic.Dictionary[string,string]]::new($comparison)
$availablePackages = [Collections.Generic.List[string]]::new()
foreach ($release in $known) {
    $folder = Assert-Contained (Join-Path $published $release.tag)
    $manifestPath = Assert-Contained (Join-Path $folder 'SHA256SUMS.txt')
    $lines = if ([IO.File]::Exists($manifestPath)) { [IO.File]::ReadAllLines($manifestPath) } else { @() }
    foreach ($asset in $release.assets.GetEnumerator()) {
        if ($asset.Key -notmatch '^Stealth-[A-Za-z0-9.-]+-win-(arm64|x64)\.zip$' -or $asset.Value -notmatch '^[a-f0-9]{64}$') { throw 'Invalid archive inventory.' }
        $package = Assert-Contained (Join-Path $folder $asset.Key)
        $lineMatch = @($lines | Where-Object { $_ -match ('^' + $asset.Value + '\s+\*?' + [regex]::Escape($asset.Key) + '\s*$') }).Count -eq 1
        $valid = $false
        if ($lineMatch -and [IO.File]::Exists($package)) {
            # Keep verified recovery copies pinned while redundant files are removed.
            $pin = [IO.File]::Open($package,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
            try {
                $valid = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($pin)) -eq $asset.Value
                if ($valid) { $openArchives.Add($pin); $pin = $null }
            } finally { if ($pin) { $pin.Dispose() } }
        }
        $publicStatus.Add([ordered]@{tag=$release.tag;publishedAt=$release.publishedAt;name=$asset.Key;expectedSHA256=$asset.Value;verified=$valid})
        if ($valid) { $witnesses.Add($asset.Key,$asset.Value); $availablePackages.Add($package) }
    }
}
function Read-ArchiveJson($Zip,[string]$Name) {
    $entry = $Zip.GetEntry($Name)
    if (!$entry -or $entry.Length -gt 131072) { throw 'Invalid archive metadata.' }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { return (ConvertFrom-VersionJson $reader.ReadToEnd()) } finally { $reader.Dispose() }
}
function Get-LocalPackage([string]$Folder,[string]$Version,[string]$Runtime) {
    $name = "Stealth-$Version-$Runtime.zip"
    $result = [ordered]@{version=$Version;runtime=$Runtime;name=$name;verified=$false;reason='Incomplete package.'}
    try {
        $dir = Assert-Contained (Join-Path $Folder $Runtime)
        $archive = Assert-Contained (Join-Path $dir $name)
        $manifest = Assert-Contained (Join-Path $dir 'SHA256SUMS.txt')
        $tests = Assert-Contained (Join-Path $dir 'core-tests.txt')
        if (![IO.File]::Exists($archive) -or ![IO.File]::Exists($manifest) -or ![IO.File]::Exists($tests)) { return $result }
        $line = [IO.File]::ReadAllText($manifest).Trim()
        if ($line -notmatch ('^([a-f0-9]{64})\s+\*?' + [regex]::Escape($name) + '$')) { return $result }
        $requiredHash = $Matches[1]
        if (!(Select-String -LiteralPath $tests -Pattern '^Passed: [1-9]\d*\s+Failed: 0\s+Skipped: \d+\s*$' -Quiet)) { return $result }
        $stream = [IO.File]::Open($archive,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try {
            if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) -ne $requiredHash) { return $result }
            $stream.Position = 0
            $zip = [IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Read,$true)
            try {
                $build = Read-ArchiveJson $zip 'build-manifest.json'
                $release = Read-ArchiveJson $zip 'release.json'
                if (!$zip.GetEntry('StealthWorkspace.exe') -or !$zip.GetEntry('StealthWorkspace.dll') -or
                    $build.productVersion -cne $Version -or $build.runtimeIdentifier -cne $Runtime -or
                    $build.sourceState -cne 'clean' -or $build.releaseStatus -cne 'local' -or !(Test-CommitId $build.commit) -or
                    $build.buildId -cnotmatch '^[0-9a-f]{32}$' -or $release.version -cne $Version -or
                    $release.runtime -cne $Runtime -or $release.channel -cne 'local' -or
                    $release.commit -cne $build.commit -or $release.buildId -cne $build.buildId) { return $result }
                $result.verified = $true
                $result.reason = 'Verified archive checksum, provenance and passing core-test record.'
                $result.commit = $build.commit
                $result.sha256 = $requiredHash
            } finally { $zip.Dispose() }
        } finally { $stream.Dispose() }
    } catch { $result.reason = 'Unreadable or incomplete package; retained.' }
    return $result
}
. (Join-Path $PSScriptRoot 'Version.Common.ps1')
$localRoot = Assert-Contained (Join-Path $root 'artifacts/local-builds')
$localPackages = [Collections.Generic.List[object]]::new()
$latestByRuntime = [ordered]@{}
$latestLocal = $null
if ([IO.Directory]::Exists($localRoot)) {
    $localVersions = foreach ($folder in (Get-ChildItem -LiteralPath $localRoot -Directory -Force)) {
        if ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        try { $number = Get-ProductNumbers $folder.Name } catch { continue }
        [pscustomobject]@{folder=$folder;number=$number.Version}
    }
    foreach ($local in @($localVersions | Sort-Object number -Descending)) {
        foreach ($runtime in 'win-arm64','win-x64') {
            if ($latestByRuntime.Contains($runtime)) { continue }
            $package = Get-LocalPackage $local.folder.FullName $local.folder.Name $runtime
            $localPackages.Add($package)
            if ($package.verified) {
                $latestByRuntime[$runtime] = $package.version
                if (!$latestLocal) { $latestLocal = $package.version }
            }
        }
        if ($latestByRuntime.Count -eq 2) { break }
    }
}
$protected = @('all Git metadata, source checkouts and tracked files','all installed bin/ and current obj/ output',
    'artifacts/published/ and artifacts/local-builds/','current validation evidence, photography and all nonallowlisted directories',
    'private data, browser profiles, native packages and any unknown file contents','all external directories and reparse points')
$retention = [ordered]@{basis=$retentionSource;recentPublic=$publicStatus;latestLocal=$latestLocal;latestLocalByRuntime=$latestByRuntime;localPackageChecks=$localPackages;
    protected=$protected; policy='Normal cleanup preserves canonical archives. Explicit rotation requires live official release evidence, both architectures of the three newest releases, and an independently recoverable older package.'}
if ($Mode -eq 'Retention') { Write-Result $retention; return }
if ($rotate) {
    . (Join-Path $PSScriptRoot 'WorkspaceStorage.Rotate.ps1')
    $result = Invoke-StorageRotation $catalog $publicStatus $latestByRuntime ($Mode -eq 'RetentionClean')
    Write-Result ([ordered]@{mode=$Mode;retention=$retention;rotation=$result})
    return
}
if (!$availablePackages.Count) { throw 'No previously verified public packages are available. No cleanup can proceed.' }

# These historical fixtures have known owners. New disposable validation builds may use the two cache directories.
# Nothing under the install tree, a current release, a checkout or another agent's photography session belongs here.
$allowed = @('validation-cache','build-cache','user-feedback-20261121-124125','desktop-repair-20261121-114254',
    'r161-validation','r16-validation','r161-perf','menu-review-20261121','releases','favorites-panel',
    'cleaner-r161-feedback','browser-repair-20261121-114845','repair-bookmark-folders','repair-cleaner-20261121','repair-media-snapshot')
$protectedDirectory = '^(\.git|\.svn|\.hg|node_modules|published|local-builds|rc-governance|source(?:-.+)?|src|worktrees?|checkout|website|.+\.WebView2|WebView2|EBWebView|Default|User Data|Profile \d+|WorkspaceData|StealthVault_Store|MediaVault|BrowserSessions|BrowserAccounts|Stealth_WebProfile.*|IsolatedDownloads.*|DownloadStaging|Downloads|Cookies|History|Local Storage|Session Storage|IndexedDB)$'
$witnessEntries = [Collections.Generic.Dictionary[string,object]]::new($comparison)
foreach ($archive in $availablePackages) {
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        if (!$zip.GetEntry('StealthWorkspace.dll') -or !$zip.GetEntry('StealthWorkspace.exe')) { throw 'Invalid archived application layout.' }
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName.Replace('\','/')
            if ($name -notmatch '^(?:[a-z]{2,3}(?:[-_][a-z0-9]+)*/)?[a-z0-9_.+-]+\.(dll|exe|winmd|mui|pri)$') { continue }
            $key = $name + '|' + $entry.Length
            if (!$witnessEntries.ContainsKey($key)) { $witnessEntries[$key] = [Collections.Generic.HashSet[string]]::new($comparison) }
            $stream = $entry.Open()
            try { [void]$witnessEntries[$key].Add([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))) }
            finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
}

$tracked = [Collections.Generic.HashSet[string]]::new($comparison)
$trackedList = (& git -c core.quotepath=false -C $root ls-files -z) -join ''
if ($LASTEXITCODE -ne 0) { throw 'Cannot establish tracked source paths.' }
foreach ($name in $trackedList.Split([char]0,[StringSplitOptions]::RemoveEmptyEntries)) { [void]$tracked.Add($name) }
$checkoutRoots = @(& git -C $root worktree list --porcelain | Where-Object { $_ -like 'worktree *' } |
    ForEach-Object { [IO.Path]::GetFullPath($_.Substring(9)) } | Where-Object { !$_.Equals($root,$ignoreCase) })
if ($LASTEXITCODE -ne 0) { throw 'Cannot establish active worktrees.' }
$activeApps = [Collections.Generic.HashSet[string]]::new($comparison)
function Read-ActiveApps {
    $activeApps.Clear()
    foreach ($process in @(Get-CimInstance Win32_Process -Filter "Name = 'StealthWorkspace.exe'")) {
        if (!$process.ExecutablePath) { throw 'An application process has an unknown executable path.' }
        [void]$activeApps.Add([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($process.ExecutablePath)))
    }
}
Read-ActiveApps
$records = [Collections.Generic.Dictionary[string,object]]::new($comparison)
$skipped = @{sources=0;reparse=0;activeOrRecent=0;privateOrUnknown=0;changedOrBusy=0}
$cutoff = [DateTime]::UtcNow.AddDays(-3)
function Record-File([IO.FileInfo]$File,[string]$Group,[string]$Kind) {
    if ($tracked.Contains((Relative $File.FullName))) { return }
    $bytes = $File.Length
    if ($Mode -eq 'Clean') {
        try {
            $resolved = Assert-Contained $File.FullName
            $state = [IO.FileInfo]::new($resolved)
            if (!$state.Exists -or $state.Length -ne $bytes -or $state.LastWriteTimeUtc -ne $File.LastWriteTimeUtc) { $skipped.changedOrBusy++; return }
            [IO.File]::Delete($resolved)
        } catch { $skipped.changedOrBusy++; return }
    }
    if (!$records.ContainsKey($Group)) { $records[$Group] = [ordered]@{path=$Group;runtimeFiles=0;runtimeBytes=[long]0;archiveFiles=0;archiveBytes=[long]0} }
    $row=$records[$Group]
    if ($Kind -eq 'archive') { $row.archiveFiles++; $row.archiveBytes += $bytes }
    else { $row.runtimeFiles++; $row.runtimeBytes += $bytes }
}
function Inspect-Binary([IO.FileInfo]$File,[string]$Inside,[string]$Group) {
    # Leave the application identity in place for provenance and safe retries after interruption.
    if ($Inside -in 'StealthWorkspace.exe','StealthWorkspace.dll','StealthWorkspace.pri') { return }
    $key = $Inside + '|' + $File.Length
    if (!$witnessEntries.ContainsKey($key)) { return }
    if ($File.LastWriteTimeUtc -gt $cutoff) { $skipped.activeOrRecent++; return }
    try { $digest=(Get-FileHash -LiteralPath $File.FullName).Hash } catch { $skipped.changedOrBusy++; return }
    if ($witnessEntries[$key].Contains($digest)) { Record-File $File $Group 'runtime' }
}
function Inspect-App([IO.DirectoryInfo]$Dir,[IO.FileSystemInfo[]]$Entries) {
    if ($Mode -eq 'Clean') { Read-ActiveApps }
    if ($activeApps.Contains($Dir.FullName) -or [IO.File]::GetLastWriteTimeUtc((Join-Path $Dir.FullName 'StealthWorkspace.dll')) -gt $cutoff) {
        $skipped.activeOrRecent++; return
    }
    $group = Relative $Dir.FullName
    foreach ($item in $Entries) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { $skipped.reparse++; continue }
        if ($item -is [IO.FileInfo]) { Inspect-Binary $item $item.Name $group; continue }
        if ($item.Name -notmatch '^[a-z]{2,3}(?:[-_][a-z0-9]+)*$') { continue }
        foreach ($file in $item.EnumerateFiles()) {
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { $skipped.reparse++; continue }
            Inspect-Binary $file ($item.Name + '/' + $file.Name) $group
        }
    }
}
function Inspect-Directory([IO.DirectoryInfo]$Dir) {
    if ($Dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { $skipped.reparse++; return }
    if ($Dir.Name -match $protectedDirectory) { $skipped.privateOrUnknown++; return }
    if ($checkoutRoots -contains $Dir.FullName) { $skipped.sources++; return }
    try { $entries = @($Dir.EnumerateFileSystemInfos()) } catch { $skipped.changedOrBusy++; return }
    $names = [Collections.Generic.HashSet[string]]::new($comparison)
    foreach ($item in $entries) {
        if ($item.Name -eq '.git' -or $item.Name -eq '.storage-keep' -or $item.Extension -in '.csproj','.sln','.slnx') { $skipped.sources++; return }
        if (!($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $item -is [IO.FileInfo]) { [void]$names.Add($item.Name) }
    }
    if ($names.Contains('StealthWorkspace.exe') -and $names.Contains('StealthWorkspace.dll') -and
        $names.Contains('StealthWorkspace.deps.json') -and $names.Contains('StealthWorkspace.runtimeconfig.json')) {
        Inspect-App $Dir $entries
        return
    }
    foreach ($item in $entries) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { $skipped.reparse++; continue }
        if ($item -is [IO.DirectoryInfo]) { Inspect-Directory $item; continue }
        if (!$witnesses.ContainsKey($item.Name) -or $item.LastWriteTimeUtc -gt $cutoff) { continue }
        try { $digest = (Get-FileHash -LiteralPath $item.FullName).Hash } catch { $skipped.changedOrBusy++; continue }
        if ($digest -eq $witnesses[$item.Name]) { Record-File $item (Relative $Dir.FullName) 'archive' }
    }
}
$started = [DateTime]::UtcNow
foreach ($bucket in $allowed) {
    $path = Assert-Contained (Join-Path $root ('artifacts/' + $bucket))
    if ([IO.Directory]::Exists($path)) { Inspect-Directory ([IO.DirectoryInfo]::new($path)) }
}
$rows = @($records.Values | Sort-Object path)
$totalFiles = [long]0
$totalBytes = [long]0
foreach ($record in $rows) {
    $totalFiles += $record.runtimeFiles + $record.archiveFiles
    $totalBytes += $record.runtimeBytes + $record.archiveBytes
}
Write-Result ([ordered]@{mode=$Mode;startedUtc=$started;finishedUtc=[DateTime]::UtcNow;retention=$retention;skipped=$skipped;
    files=$totalFiles; logicalBytes=$totalBytes;groups=$rows})
} finally {
    foreach ($archiveHandle in $openArchives) { $archiveHandle.Dispose() }
}
