function Get-NextProduct([string]$Product, [string]$Bump) {
    $v = Get-ProductNumbers $Product
    $next = switch ($Bump) {
        'Major' { "RC$([long]$v.Major + 1).0.0" }
        'Minor' { "RC$($v.Major).$([long]$v.Minor + 1).0" }
        'Patch' { "RC$($v.Major).$($v.Minor).$([long]$v.Patch + 1)" }
        default { throw 'Choose Major, Minor or Patch.' }
    }
    $null = Get-ProductNumbers $next
    return $next
}

function Set-VersionAllocation([string]$Action, [string]$Root, [string]$ExpectedHead, [string]$ExpectedVersion, [string]$Bump) {
    if (!(Test-CommitId $ExpectedHead) -or !$ExpectedVersion) { throw 'Supply the full -ExpectedHead and -ExpectedVersion captured before integration.' }
    $null = Get-ProductNumbers $ExpectedVersion
    $common = Invoke-VersionGit $Root @('rev-parse','--path-format=absolute','--git-common-dir')
    if ($common.Code -ne 0 -or !$common.Lines.Count) { throw 'Allocation requires a Git worktree.' }
    $gitDir = [IO.Path]::GetFullPath($common.Lines[0])
    $reservation = Join-Path $gitDir 'stealth-version-reservation.json'
    $lockPath = Join-Path $gitDir 'stealth-version.lock'
    try { $lock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
    catch [IO.IOException] { throw 'Another integration command holds the repository version lock. Read the baseline again before retrying.' }
    try {
        $state = Get-GitBuildState $Root
        if ($state.Commit -cne $ExpectedHead -or !$state.Branch) { throw 'Integration HEAD changed, is detached, or cannot be verified. Refresh the baseline.' }
        $path = Join-Path $Root 'version.json'
        $source = Get-VersionSource $path
        $claim = if ([IO.File]::Exists($reservation)) { ConvertFrom-VersionJson ([IO.File]::ReadAllText($reservation)) } else { $null }
        if ($Action -eq 'Prepare') {
            if ($claim) { throw "An unfinished integration already reserved $($claim.targetVersion) in '$($claim.worktree)'. Finish or abandon that allocation first." }
            if ($source.productVersion -cne $ExpectedVersion) { throw 'The working version no longer matches the expected baseline.' }
            $changed = Invoke-VersionGit $Root @('status','--porcelain=v1','--','version.json')
            if ($changed.Code -ne 0 -or $changed.Lines.Count) { throw 'version.json already contains changes. Resolve the existing allocation first.' }
            $tags = Invoke-VersionGit $Root @('tag','--list','RC*')
            if ($tags.Code -ne 0) { throw 'Unable to read local version tags.' }
            $completed = @($tags.Lines | Where-Object { $_ -cmatch '^RC[0-9]+\.[0-9]+\.[0-9]+\z' } |
                Sort-Object { (Get-ProductNumbers $_).Version } -Descending)
            if (!$completed.Count -or $completed[0] -cne $ExpectedVersion) { throw 'Integration must start from the highest completed local RC tag.' }
            $tagRef = "refs/tags/$ExpectedVersion"
            $ancestor = Invoke-VersionGit $Root @('merge-base','--is-ancestor',$tagRef,$ExpectedHead)
            if ($ancestor.Code -ne 0) { throw 'The latest completed local version is missing from this integration history.' }
            $next = Get-NextProduct $ExpectedVersion $Bump
            $old = [IO.File]::ReadAllText($path)
            $source.productVersion = $next
            $source.releaseStatus = 'local'
            $updated = (ConvertTo-Json $source -Depth 12) + [Environment]::NewLine
            $claim = [ordered]@{ targetVersion=$next; baseVersion=$ExpectedVersion; baseHead=$ExpectedHead; branch=$state.Branch;
                worktree=$Root; previousJson=$old; preparedJson=$updated }
            # Reserve before touching the worktree. A crash between operations
            # remains recoverable through Abandon without discarding user edits.
            Set-VersionTextAtomically $reservation ((ConvertTo-Json $claim -Depth 8) + [Environment]::NewLine)
            Set-VersionTextAtomically $path $updated
            return [pscustomobject]@{ productVersion=$next; releaseStatus='local'; baseCommit=$ExpectedHead; reservation='prepared' }
        }

        $tag = Invoke-VersionGit $Root @('rev-parse','--quiet','--verify',("refs/tags/{0}^{{commit}}" -f $ExpectedVersion))
        if ($Action -in 'CheckReservation','Complete') {
            if ($source.productVersion -cne $ExpectedVersion -or $state.SourceState -cne 'clean') { throw 'Completion requires the matching clean, committed version.' }
            $type = Invoke-VersionGit $Root @('cat-file','-t',"refs/tags/$ExpectedVersion")
            if ($type.Code -eq 0) {
                if ($tag.Code -ne 0 -or $tag.Lines[0] -cne $ExpectedHead -or $type.Lines[0] -cne 'tag') { throw 'The existing local RC tag is not an annotated tag for the requested commit.' }
            } elseif ($Action -eq 'Complete') { throw 'Completion requires the existing annotated local RC tag.' }
        }
        if (!$claim) {
            # Bootstrap and retries after a completed transaction own no reservation.
            if (($Action -in 'CheckReservation','Complete') -and
                ($tag.Code -eq 0 -or ($Action -eq 'CheckReservation' -and $ExpectedVersion -ceq 'RC1.0.0'))) {
                $result = if ($Action -eq 'CheckReservation') { 'verified' } else { 'complete' }
                return [pscustomobject]@{ productVersion=$ExpectedVersion; commit=$ExpectedHead; reservation=$result }
            }
            throw 'There is no active version allocation.'
        }
        if ($claim.worktree -ne $Root -or $claim.branch -cne $state.Branch -or $claim.targetVersion -cne $ExpectedVersion) {
            throw 'This worktree, branch or target version does not own the active allocation.'
        }
        if ($Action -in 'CheckReservation','Complete') {
            $parent = Invoke-VersionGit $Root @('merge-base','--is-ancestor',$claim.baseHead,$ExpectedHead)
            if ($parent.Code -ne 0) { throw 'The tagged result does not descend from the reserved integration base.' }
            if ($Action -eq 'CheckReservation') { return [pscustomobject]@{ productVersion=$ExpectedVersion; commit=$ExpectedHead; reservation='verified' } }
        } else {
            if ($tag.Code -eq 0 -or $claim.baseHead -cne $ExpectedHead) { throw 'A tagged or committed allocation cannot be abandoned.' }
            $index = Invoke-VersionGit $Root @('diff','--cached','--quiet','--','version.json')
            if ($index.Code -ne 0) { throw 'Unstage version.json before abandoning the allocation.' }
            $current = [IO.File]::ReadAllText($path)
            if ($current -ceq $claim.preparedJson) { Set-VersionTextAtomically $path $claim.previousJson }
            elseif ($current -cne $claim.previousJson) { throw 'version.json changed after reservation; it was left intact.' }
        }
        [IO.File]::Delete($reservation)
        return [pscustomobject]@{ productVersion=$ExpectedVersion; commit=$ExpectedHead; reservation=$Action.ToLowerInvariant() }
    } finally { $lock.Dispose() }
}
