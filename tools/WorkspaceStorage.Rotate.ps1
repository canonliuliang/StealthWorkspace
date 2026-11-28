# Only the canonical release folders participate in this opt-in rotation. Callers supply fresh official evidence.
function Get-ExclusiveDigest([string]$Path) {
    $p = Assert-Contained $Path
    $stream = [IO.File]::Open($p,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None)
    try { return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant() }
    finally { $stream.Dispose() }
}
function Confirm-StorageShape([string]$Folder,[string[]]$Names) {
    $p = Assert-Contained $Folder
    foreach ($entry in ([IO.DirectoryInfo]::new($p)).EnumerateFileSystemInfos()) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint -or $entry.Name -cnotin $Names) { throw 'Unexpected directory content.' }
        if (($entry -is [IO.DirectoryInfo]) -ne ($entry.Name -cin 'app','win-arm64','win-x64')) { throw 'Unexpected entry type.' }
    }
    $trackedHere = @(& git -C $root ls-files -- (Relative $p))
    if ($LASTEXITCODE -ne 0 -or $trackedHere.Count) { throw 'Tracked content or unavailable source inventory.' }
}
function Get-CompletedPackageTag([string]$Version) {
    $ref = "refs/tags/$Version"
    $type = & git -C $root cat-file -t $ref 2>$null
    if ($LASTEXITCODE -ne 0 -or $type -cne 'tag') { return }
    $commit = & git -C $root rev-parse --verify "$ref^{}" 2>$null
    if ($LASTEXITCODE -ne 0 -or !(Test-CommitId $commit)) { return }
    $lines = @(& git -C $root for-each-ref '--format=%(contents)' $ref)
    if ($LASTEXITCODE -ne 0 -or $Version -cnotin $lines -or "Source $commit" -cnotin $lines -or
        !($lines -cmatch '^Completed \d{4}-\d{2}-\d{2}T[0-9:.]+Z$') -or !($lines -cmatch '^Passed: [1-9]\d*\s+Failed: 0\s+Skipped: \d+\s*$')) { return }
    $hashes = @{}
    foreach ($line in $lines) {
        if ($line -cmatch ('^SHA256 ([a-fA-F0-9]{64})\s+(Stealth-' + [regex]::Escape($Version) + '-win-(?:arm64|x64)\.zip)$')) {
            if ($hashes.ContainsKey($Matches[2])) { return }
            $hashes[$Matches[2]] = $Matches[1].ToLowerInvariant()
        }
    }
    if ($hashes.Count) { return [pscustomobject]@{commit=$commit;hashes=$hashes} }
}
function Confirm-StorageIdle([string]$Folder) {
    $prefix = (Assert-Contained $Folder) + [IO.Path]::DirectorySeparatorChar
    foreach ($proc in @(Get-CimInstance Win32_Process -Filter "Name='StealthWorkspace.exe' OR Name='dotnet.exe'")) {
        if ($proc.Name -ieq 'StealthWorkspace.exe') {
            if (!$proc.ExecutablePath -or $proc.ExecutablePath.StartsWith($prefix,$ignoreCase)) { throw 'Application is running or its location is unknown.' }
        } elseif ($proc.CommandLine -match '(?i)(?:^|[\s"\\/])StealthWorkspace\.dll(?:["\s]|$)') {
            if ($proc.CommandLine.IndexOf($prefix,$ignoreCase) -ge 0 -or $proc.CommandLine -notmatch '(?i)[a-z]:[\\/][^"]*StealthWorkspace\.dll') { throw 'A hosted application may be in use.' }
        }
    }
}
function Get-PackageContents([string]$Archive) {
    $entries = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $folders = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $zip = [IO.Compression.ZipFile]::OpenRead((Assert-Contained $Archive))
    try {
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName.Replace('\','/')
            if ($name -match '(^/|:|(^|/)\.{1,2}(/|$)|//)' -or ($entry.ExternalAttributes -band [int][IO.FileAttributes]::ReparsePoint) -or
                (($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000 -or
                $name -match '(^|/)(\.git|\.storage-keep|WorkspaceData|MediaVault|StealthVault_Store|User Data|Default|BrowserSessions|BrowserAccounts|DownloadStaging|Stealth_WebProfile[^/]*|IsolatedDownloads[^/]*|system_catalog\.dat[^/]*|rotate\.dat[^/]*|remove\.dat[^/]*|settings\.dat[^/]*|app\.log[^/]*|crash\.log)(/|$)|\.(svault|svbackup|swbackup|swtransfer|pfx|key|dmp)$') { throw 'Private or unsafe archive entry.' }
            for ($p=$name.LastIndexOf('/'); $p -gt 0; $p=$name.LastIndexOf('/',$p-1)) { [void]$folders.Add($name.Substring(0,$p)) }
            if ($name.EndsWith('/')) { continue }
            $contentStream = $entry.Open()
            try { $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($contentStream)).ToLowerInvariant() } finally { $contentStream.Dispose() }
            $entries.Add($name,[pscustomobject]@{bytes=$entry.Length;sha=$digest})
        }
    } finally { $zip.Dispose() }
    foreach ($name in 'StealthWorkspace.exe','StealthWorkspace.dll','StealthWorkspace.deps.json','StealthWorkspace.runtimeconfig.json') {
        if (!$entries.ContainsKey($name) -or $entries[$name].bytes -lt 1) { throw 'Incomplete runtime archive.' }
    }
    return [pscustomobject]@{files=$entries;folders=$folders}
}
function Get-VerifiedAppFiles([string]$Folder,$Contents,[bool]$Resuming,[switch]$RemoveEmpty) {
    $entries=$Contents.files
    $files = [Collections.Generic.List[object]]::new()
    $visited = [Collections.Generic.List[string]]::new()
    $queue = [Collections.Generic.Stack[string]]::new()
    if ([IO.Directory]::Exists($Folder)) { $queue.Push((Assert-Contained $Folder)) }
    while ($queue.Count) {
        $directory=$queue.Pop();$visited.Add($directory)
        foreach ($entry in ([IO.DirectoryInfo]::new($directory)).EnumerateFileSystemInfos()) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked app entry.' }
            $name = [IO.Path]::GetRelativePath($Folder,$entry.FullName).Replace('\','/')
            if ($entry -is [IO.DirectoryInfo]) {
                if (!$Contents.folders.Contains($name)) { throw 'Unexpected app directory.' }
                $queue.Push($entry.FullName); continue
            }
            if (!$Entries.ContainsKey($name) -or $Entries[$name].bytes -ne $entry.Length -or (Get-ExclusiveDigest $entry.FullName) -cne $Entries[$name].sha) { throw 'Unknown, changed or in-use app file.' }
            $entry | Add-Member -NotePropertyName StorageDigest -NotePropertyValue $Entries[$name].sha
            $files.Add($entry)
        }
    }
    if (!$Resuming -and $files.Count -ne $Entries.Count) { throw 'Extracted package is incomplete.' }
    if ($RemoveEmpty) {
        if ($files.Count) { throw 'The extracted package acquired additional files.' }
        foreach ($directory in @($visited | Sort-Object Length -Descending)) { [IO.Directory]::Delete((Assert-Contained $directory),$false) }
    }
    return $files.ToArray()
}
function Get-PackageReceipt([string]$Group) {
    $id = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Group)))
    return (Assert-Contained (Join-Path $reportDir "rotation-$id.receipt"))
}
function Retire-VerifiedFiles($Result,[string]$Group,[string]$Stamp,$Files,[bool]$Apply,[string]$AppFolder,$Contents) {
    if (!$Files.Count) { return }
    $row=[ordered]@{path=$Group;files=0;logicalBytes=[long]0}; $Result.packages.Add($row)
    if ($Apply) {
        [void][IO.Directory]::CreateDirectory((Assert-Contained $reportDir))
        $marker = Get-PackageReceipt $Group
        if (![IO.File]::Exists($marker)) {
            $writer=[IO.StreamWriter]::new([IO.File]::Open($marker,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None))
            try { $writer.Write($Stamp) } finally { $writer.Dispose() }
        } elseif ([IO.File]::ReadAllText($marker) -cne $Stamp) { throw 'Previous record identifies a different package.' }
    }
    $guard=$null
    try {
    if ($Apply -and $AppFolder) {
        $exe=Assert-Contained (Join-Path $AppFolder 'StealthWorkspace.exe')
        # Prevent a dormant historical application being started while its verified dependencies are being reclaimed.
        if ([IO.File]::Exists($exe)) { $guard=[IO.File]::Open($exe,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None) }
        $container=$Files[-1]
        $Files=@($Files | Where-Object { $_.FullName -ne $exe -and $_.FullName -ne $container.FullName }) + @($Files | Where-Object FullName -eq $exe) + $container
    }
    foreach ($file in $Files) {
        $path = Assert-Contained $file.FullName
        $actual = [IO.FileInfo]::new($path)
        if (!$actual.Exists -or $actual.Length -ne $file.Length -or $actual.LastWriteTimeUtc -ne $file.LastWriteTimeUtc) { throw 'Package changed during rotation.' }
        if ($Apply) {
            if ($guard -and $path -eq $exe) { $guard.Dispose(); $guard=$null }
            if ($AppFolder -and $path -eq $container.FullName) { $null=Get-VerifiedAppFiles $AppFolder $Contents $true -RemoveEmpty }
            if ((Get-ExclusiveDigest $path) -cne $file.StorageDigest) { throw 'Package content changed or is busy.' }
            [IO.File]::Delete($path)
        }
        $row.files++; $row.logicalBytes += $file.Length; $Result.files++; $Result.logicalBytes += $file.Length
    }
    } finally { if ($guard) { $guard.Dispose() } }
}
function Test-ResumedRotation([string]$Group,[string]$Stamp) {
    $path = Get-PackageReceipt $Group
    return [IO.File]::Exists($path) -and ([IO.File]::ReadAllText($path) -ceq $Stamp)
}
function Invoke-StorageRotation($Catalog,$PublicStatus,$LatestLocal,[bool]$Apply) {
    $result=[ordered]@{status='ready';files=0;logicalBytes=[long]0;packages=[Collections.Generic.List[object]]::new();held=[Collections.Generic.List[string]]::new()}
    if (!$Catalog -or $PublicStatus.Count -ne 6 -or @($PublicStatus | Where-Object { !$_.verified }).Count) {
        $result.status='blocked'; $result.held.Add('The current three official release pairs and their six local recovery copies must be verified.'); return $result
    }
    $lock=$null;$retainedLocalHandles=[Collections.Generic.List[IO.FileStream]]::new()
    if ($Apply) {
        [void][IO.Directory]::CreateDirectory((Assert-Contained $reportDir))
        try { $lock=[IO.File]::Open((Assert-Contained (Join-Path $reportDir 'rotation.lock')),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None) }
        catch { $result.status='blocked';$result.held.Add('Another rotation is active.'); return $result }
    }
    try {
        foreach ($folder in Get-ChildItem -LiteralPath $published -Directory -Force) {
            if ($folder.Name -cin $Catalog.latest.tag) { continue }
            if (!$Catalog.records.ContainsKey($folder.Name)) { $result.held.Add('An older folder has no verifiable official recovery source.'); continue }
            $record=$Catalog.records[$folder.Name];$group=Relative $folder.FullName
            if ([datetimeoffset]$record.publishedAt -ge [datetimeoffset]$Catalog.latest[-1].publishedAt) { continue }
            try {
                $names=@($record.assets.Keys); Confirm-StorageShape $folder.FullName ($names + 'SHA256SUMS.txt')
                Confirm-StorageIdle $folder.FullName
                $stamp=($names | Sort-Object | ForEach-Object { $record.assets[$_] }) -join ':'
                $resume=Test-ResumedRotation $group $stamp
                $sidecar=Assert-Contained (Join-Path $folder.FullName 'SHA256SUMS.txt'); $lines=@([IO.File]::ReadAllLines($sidecar) | Where-Object { $_.Trim() })
                if ($lines.Count -ne 2) { throw 'Invalid local recovery list.' }
                $files=@(foreach ($name in $names) {
                    $digest=$record.assets[$name]; if (@($lines -match ('^'+$digest+'\s+\*?'+[regex]::Escape($name)+'\s*$')).Count -ne 1) { throw 'Recovery list mismatch.' }
                    $archive=Assert-Contained (Join-Path $folder.FullName $name)
                    if ($resume -and ![IO.File]::Exists($archive)) { continue }
                    $file=[IO.FileInfo]::new($archive)
                    if (!$file.Exists -or $file.Length -ne $record.sizes[$name] -or (Get-ExclusiveDigest $archive) -ne $digest) { throw 'Unrecoverable or busy archive.' }
                    $null=Get-PackageContents $archive
                    $file | Add-Member -NotePropertyName StorageDigest -NotePropertyValue $digest
                    $file
                })
                Retire-VerifiedFiles $result $group $stamp $files $Apply
            } catch { $result.held.Add("$group retained or interrupted: $($_.Exception.Message)") }
        }
        if ($LatestLocal.Count -ne 2 -or $LatestLocal['win-arm64'] -cne $LatestLocal['win-x64']) {
            $result.held.Add('Local rotation requires a newer completed package for both architectures.'); return $result
        }
        $newest=$LatestLocal['win-arm64']; $newTag=Get-CompletedPackageTag $newest
        foreach ($rid in 'win-arm64','win-x64') {
            $pkg=Get-LocalPackage (Join-Path $localRoot $newest) $newest $rid
            if (!$newTag -or !$pkg.verified -or $newTag.commit -cne $pkg.commit -or $newTag.hashes[$pkg.name] -cne $pkg.sha256) { $result.held.Add('The retained local pair lacks completed archive attestations.'); return $result }
            try {
                $path=Assert-Contained (Join-Path (Join-Path $localRoot "$newest/$rid") $pkg.name)
                $pin=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read);$retainedLocalHandles.Add($pin)
                if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($pin)) -ne $pkg.sha256) { throw 'Changed archive.' }
                $null=Get-PackageContents $path
            } catch { $result.held.Add('The retained local pair could not be opened and pinned.'); return $result }
        }
        foreach ($folder in Get-ChildItem -LiteralPath $localRoot -Directory -Force) {
            try { $v=Get-ProductNumbers $folder.Name; if ($v.Version -ge (Get-ProductNumbers $newest).Version) { continue }; Confirm-StorageShape $folder.FullName @('win-arm64','win-x64') } catch { continue }
            $tag=Get-CompletedPackageTag $folder.Name
            foreach ($rid in 'win-arm64','win-x64') {
                $dir=Join-Path $folder.FullName $rid
                if (![IO.Directory]::Exists($dir)) { continue }
                $group=Relative $dir
                try {
                    $name="Stealth-$($folder.Name)-$rid.zip"; $archive=Assert-Contained (Join-Path $dir $name)
                    Confirm-StorageShape $dir @('app','core-tests.txt','SHA256SUMS.txt',$name)
                    if (!$tag -or !$tag.hashes.ContainsKey($name)) { throw 'No completed tag attestation for this architecture.' }
                    $stamp=$tag.hashes[$name];$resume=Test-ResumedRotation $group $stamp
                    if ($resume -and ![IO.File]::Exists($archive)) { continue }
                    $pkg=Get-LocalPackage $folder.FullName $folder.Name $rid
                    if (!$pkg.verified -or $pkg.commit -cne $tag.commit -or $pkg.sha256 -cne $stamp) { throw 'Local archive differs from the completed tag.' }
                    Confirm-StorageIdle $dir
                    if ((Get-ExclusiveDigest $archive) -cne $stamp) { throw 'Archive is busy or has changed.' }
                    $entries=Get-PackageContents $archive;$appFolder=Join-Path $dir 'app'
                    $files=@(Get-VerifiedAppFiles $appFolder $entries $resume)
                    # The attested ZIP is last so an interruption always leaves the witness for retry.
                    $finalArchive=[IO.FileInfo]::new($archive);$finalArchive | Add-Member -NotePropertyName StorageDigest -NotePropertyValue $stamp
                    $files+=$finalArchive; Retire-VerifiedFiles $result $group $stamp $files $Apply $appFolder $entries
                } catch { $result.held.Add("$group retained or interrupted: $($_.Exception.Message)") }
            }
        }
    } finally { foreach ($pin in $retainedLocalHandles) { $pin.Dispose() }; if ($lock) { $lock.Dispose() } }
    return $result
}
