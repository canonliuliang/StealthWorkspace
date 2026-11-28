# Shared by the Windows build and the version command. Keep the build path
# compatible with the Windows PowerShell included with Windows.
function ConvertFrom-VersionJson([string]$Text) {
    if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) {
        return ConvertFrom-Json -InputObject $Text -DateKind String -ErrorAction Stop
    }
    $result = ConvertFrom-Json -InputObject $Text -ErrorAction Stop
    # PowerShell Core before 7.5 automatically converts ISO strings to DateTime.
    # Keep their exact spelling for provenance and public-channel comparisons.
    if ($PSVersionTable.PSEdition -eq 'Core') {
        $document = [Text.Json.JsonDocument]::Parse($Text)
        try {
            foreach ($key in 'builtAtUtc','createdUtc') {
                if ($result.PSObject.Properties[$key] -and $result.$key -is [datetime]) { $result.$key = $document.RootElement.GetProperty($key).GetString() }
            }
            if ($result.latestPublicRelease.publishedAtUtc -is [datetime]) {
                $result.latestPublicRelease.publishedAtUtc = $document.RootElement.GetProperty('latestPublicRelease').GetProperty('publishedAtUtc').GetString()
            }
        } finally { $document.Dispose() }
    }
    return $result
}

function Get-ProductNumbers([string]$Value) {
    if ($Value -cnotmatch '^RC(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z') {
        throw "Invalid product number '$Value'. Expected RC<major>.<minor>.<patch> without leading zeros."
    }
    $parts = @($Matches[1], $Matches[2], $Matches[3])
    [int]$major = 0; [int]$minor = 0; [int]$patch = 0
    if (![int]::TryParse($parts[0], [ref]$major) -or ![int]::TryParse($parts[1], [ref]$minor) -or
        ![int]::TryParse($parts[2], [ref]$patch) -or $major -gt 65534 -or $minor -gt 65534) {
        throw "Product number '$Value' exceeds the supported numeric mapping (major/minor 0..65534, patch 0..2147483647); no value was truncated."
    }
    # 65535 is reserved by CLR assembly versioning. Two ordered fields
    # encode the unrestricted decimal carries used by ordinary patch numbers.
    $high = [int][Math]::Floor($patch / 65535)
    [pscustomobject]@{ Major=$major; Minor=$minor; Patch=$patch; Version=[version]"$major.$minor.$patch";
        NumericVersion="$major.$minor.$high.$($patch % 65535)" }
}

function Test-CommitId([string]$Value) {
    return $Value -cmatch '^(?:[a-f0-9]{40}|[a-f0-9]{64})\z'
}

function Get-VersionSource([string]$Path, [switch]$PublicationSnapshot) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Version file missing: $Path" }
    $file = Get-Item -LiteralPath $Path
    if ($file.Length -gt 131072) { throw 'Version file exceeds 128 KiB.' }
    $source = ConvertFrom-VersionJson ([IO.File]::ReadAllText($file.FullName))
    return Confirm-VersionDeclaration $source $PublicationSnapshot.IsPresent
}

# A public edition name belongs to one immutable product tag and reviewed commit.
function Get-PublicProductName([string]$Tag, [string]$Commit) {
    $names = ConvertFrom-Json ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Version.PublicNames.json')))
    $edition = $names.PSObject.Properties[$Tag]
    if ($edition -and $edition.Value.commit -ceq $Commit) { return $edition.Value.name }
    return $Tag
}

function Get-PublicDisplayVersion([string]$Tag, [string]$Commit) {
    $name = Get-PublicProductName $Tag $Commit
    if ($name -cne $Tag) { return $name }
    return "$Tag (Preview)"
}

function Confirm-VersionDeclaration($source, [bool]$PublicationSnapshot) {
    if ($source.schemaVersion -ne 1 -or $source.releaseStatus -cnotin 'local','published') { throw 'Invalid version schema or releaseStatus.' }
    $null = Get-ProductNumbers $source.productVersion
    $release = $source.latestPublicRelease
    if ($null -eq $release) {
        if ($source.releaseStatus -ceq 'published') { throw 'A published product requires a public release record.' }
        return $source
    }
    $canonicalPublic = $release.productVersion
    $publicName = Get-PublicProductName $release.tag $release.baselineCommit
    if ($publicName -cne $release.tag -and $publicName -cne $release.productVersion) { throw 'The release name differs from the approved edition.' }
    if ($publicName -ceq $release.productVersion) { $canonicalPublic = $release.tag }
    if ($canonicalPublic -cnotmatch '^[a-zA-Z0-9][a-zA-Z0-9.-]{0,95}\z' -or
        $release.tag -cnotmatch '^[a-zA-Z0-9][a-zA-Z0-9./_-]{0,160}\z' -or !(Test-CommitId $release.baselineCommit)) {
        throw 'The public release record requires a product number, tag and full baseline commit.'
    }
    [DateTimeOffset]$instant = [DateTimeOffset]::MinValue
    if ($release.publishedAtUtc -isnot [string] -or $release.publishedAtUtc -cnotmatch '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?Z\z' -or
        ![DateTimeOffset]::TryParse($release.publishedAtUtc, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$instant)) { throw 'Invalid public release timestamp; use UTC ISO 8601.' }
    if ($canonicalPublic -cmatch '^RC') {
        $publicNumbers = Get-ProductNumbers $canonicalPublic
        $current = Get-ProductNumbers $source.productVersion
        if ($publicNumbers.Version -gt $current.Version) { throw 'The local product number precedes its public release.' }
        if ($source.releaseStatus -ceq 'local' -and $canonicalPublic -ceq $source.productVersion) {
            throw 'A local product must advance past the latest published RC.'
        }
    }
    $currentPublic = $source.releaseStatus -ceq 'published'
    if ($currentPublic -and $source.productVersion -cne $canonicalPublic) { throw 'Published state and latest public product number differ.' }
    if ($currentPublic -and $source.productVersion -cne $release.tag) { throw 'A published RC requires its matching release tag.' }
    foreach ($key in 'github','official','personal','news','feed') {
        if (!$release.channels.$key) { throw "Missing release channel: $key" }
    }
    foreach ($key in $release.channels.PSObject.Properties.Name) {
        $channel = $release.channels.$key
        [uri]$url = $null
        if (!$channel -or $channel.status -cnotin 'verified','pending','out-of-date' -or
            ![uri]::TryCreate([string]$channel.url, [UriKind]::Absolute, [ref]$url) -or $url.Scheme -ne 'https' -or $url.UserInfo) {
            throw "Missing or invalid release channel: $key"
        }
        if ($currentPublic -and (!$PublicationSnapshot -or $key -ceq 'github') -and $channel.status -cne 'verified') {
            throw "Published state requires verification of channel: $key"
        }
    }
    return $source
}

function Invoke-VersionGit([string]$Root, [string[]]$Arguments) {
    $exe = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$exe) { return [pscustomobject]@{ Code=127; Lines=@() } }
    $start = [Diagnostics.ProcessStartInfo]::new($exe.Source)
    $start.WorkingDirectory = $Root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $argsForGit = @('--no-optional-locks','-c','core.quotepath=false') + $Arguments
    if ($start.PSObject.Properties['ArgumentList']) {
        foreach ($arg in $argsForGit) { $start.ArgumentList.Add($arg) }
    } else {
        # Windows PowerShell uses .NET Framework. Quote argv for CreateProcess,
        # including backslashes before a quote or the end of an argument.
        $quoted = foreach ($arg in $argsForGit) {
            '"' + (($arg -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"'
        }
        $start.Arguments = $quoted -join ' '
    }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $null = $errors.GetAwaiter().GetResult()
        $raw = $output.GetAwaiter().GetResult().TrimEnd([char]13,[char]10)
        $lines = @(if ($raw) { $raw -split '\r?\n' })
        return [pscustomobject]@{ Code=$process.ExitCode; Lines=$lines }
    } finally { $process.Dispose() }
}

function Get-GitBuildState([string]$Root) {
    $unknown = [pscustomobject]@{ Commit=$null; Branch=$null; SourceState='unknown' }
    # The repository root has an empty prefix. Avoid rendering its absolute
    # path through Git, the MSBuild console and Windows PowerShell code pages.
    $prefix = Invoke-VersionGit $Root @('rev-parse','--show-prefix')
    if ($prefix.Code -ne 0 -or ($prefix.Lines -join '') -ne '') { return $unknown }
    $head = Invoke-VersionGit $Root @('rev-parse','--verify','HEAD^{commit}')
    if ($head.Code -ne 0 -or !$head.Lines.Count -or !(Test-CommitId $head.Lines[0])) { return $unknown }
    $branch = Invoke-VersionGit $Root @('symbolic-ref','--quiet','--short','HEAD')
    $changes = Invoke-VersionGit $Root @('status','--porcelain=v1','--untracked-files=normal','--ignore-submodules=none')
    $end = Invoke-VersionGit $Root @('rev-parse','--verify','HEAD^{commit}')
    if ($end.Code -ne 0 -or $end.Lines[0] -cne $head.Lines[0]) { throw 'HEAD changed while reading build provenance. Retry after integration finishes.' }
    [pscustomobject]@{ Commit=$head.Lines[0]; Branch=$(if ($branch.Code -eq 0) { $branch.Lines[0] } else { $null });
        SourceState=$(if ($changes.Code -ne 0) { 'unknown' } elseif ($changes.Lines.Count) { 'dirty' } else { 'clean' }) }
}

function Confirm-PublicBuild($Source, $State, [string]$Root, [bool]$Snapshot) {
    if ($Source.releaseStatus -cne 'published') { return }
    if ($State.SourceState -cne 'clean' -or !$State.Commit) { throw 'Public packaging requires a clean Git checkout with a known commit.' }
    $reviewed = $Source.latestPublicRelease.baselineCommit
    $tagRef = "refs/tags/$($Source.productVersion)"
    $kind = Invoke-VersionGit $Root @('cat-file','-t',$tagRef)
    $tagCommit = Invoke-VersionGit $Root @('rev-parse','--quiet','--verify',($tagRef + '^{commit}'))
    if ($kind.Code -ne 0 -or $kind.Lines[0] -cne 'tag' -or $tagCommit.Code -ne 0 -or $tagCommit.Lines[0] -cne $reviewed) {
        throw 'The matching local annotated release tag must point to the reviewed commit.'
    }
    if ($State.Commit -ceq $reviewed) { return }
    if ($Snapshot) { throw 'A publication snapshot must be built from the exact reviewed commit.' }
    $ancestor = Invoke-VersionGit $Root @('merge-base','--is-ancestor',$reviewed,$State.Commit)
    $delta = Invoke-VersionGit $Root @('-c','core.quotepath=false','diff','--name-only','--no-renames',$reviewed,$State.Commit,'--')
    if ($ancestor.Code -ne 0 -or $delta.Code -ne 0) { throw 'Cannot establish ancestry for the public release baseline.' }
    foreach ($path in $delta.Lines) {
        if ($path -cnotin 'version.json','CHANGELOG.md','README.md' -and $path -cnotmatch '^(?:website/|docs/releases/)') {
            throw "Product source differs from the reviewed public release baseline: $path"
        }
    }
}

function Write-VersionText([string]$Path, [string]$Text) {
    $utf8 = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllText($Path, $Text, $utf8)
}

function Set-VersionTextAtomically([string]$Path, [string]$Text) {
    $temp = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        Write-VersionText $temp $Text
        if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temp, $Path, [System.Management.Automation.Language.NullString]::Value) }
        else { [IO.File]::Move($temp, $Path) }
    } finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
}
