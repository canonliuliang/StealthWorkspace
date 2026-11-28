# Run in PowerShell 7. Only the disposable fixture repository receives tags or commits.
[CmdletBinding()]param([switch]$WithPackageArchives)
$ErrorActionPreference = 'Stop'
$cli = Join-Path $PSScriptRoot 'Version.ps1'
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$utf8 = [Text.UTF8Encoding]::new($false)
$scratch = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) ("StealthVersion-" + [guid]::NewGuid().ToString('N'))))
$repo = Join-Path $scratch '测试 primary'
$second = Join-Path $scratch '并行 worktree'
$snapshot = Join-Path $scratch 'public-state.json'
$sourcePath = Join-Path $repo 'version.json'
$rid = 'win-' + [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant()
function Check([bool]$Result, [string]$Message) { if (!$Result) { throw $Message } }
function MustFail([scriptblock]$Operation, [string]$Expected) {
    try { $null = & $Operation } catch { if ($_.Exception.Message -notmatch $Expected) { throw }; return }
    throw "Expected failure: $Expected"
}
function SetFixture([string]$Path, $Data) { [IO.File]::WriteAllText($Path, (ConvertTo-Json $Data -Depth 12), $utf8) }
function GitFixture([string[]]$Arguments) {
    $result = & git -C $repo -c user.name='Version Fixture' -c user.email='fixture@invalid.example' -c commit.gpgSign=false -c tag.gpgSign=false @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Fixture git failed: $($Arguments[0])" }
    return $result
}
function BuildFixture([string[]]$Arguments) {
    $output = @(& dotnet @Arguments)
    if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
}
function StartPrepare([string]$Worktree, [string]$Head) {
    $info = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    foreach ($arg in '-NoProfile','-NonInteractive','-File',$cli,'-Action','Prepare','-Root',$Worktree,
        '-Bump','Patch','-ExpectedHead',$Head,'-ExpectedVersion','RC1.12.99') { $info.ArgumentList.Add($arg) }
    return [Diagnostics.Process]::Start($info)
}

try {
    [void][IO.Directory]::CreateDirectory($repo)
    $source = Get-Content (Join-Path $project 'version.json') -Raw | ConvertFrom-Json -DateKind String
    $source.productVersion = 'RC1.12.99'; $source.releaseStatus = 'local'; $source.latestPublicRelease = $null
    SetFixture $sourcePath $source
    $unknown = & $cli -Action Show -Root $repo
    Check ($unknown.sourceState -ceq 'unknown' -and $null -eq $unknown.commit) 'Source export fabricated a commit.'
    $hostShell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
    $noGit = Join-Path $scratch 'unstamped-source'
    & $hostShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $cli -Action Stamp -Root $repo -OutputDirectory $noGit -Configuration Debug
    Check ($LASTEXITCODE -eq 0) 'The Windows build could not stamp an export without a Git repository.'
    $export = Get-Content (Join-Path $noGit 'build-manifest.json') -Raw | ConvertFrom-Json
    Check ($export.sourceState -ceq 'unknown' -and $null -eq $export.commit -and $null -eq $export.branch) 'The exported source was incorrectly attributed.'
    Check ((& $cli -Action Next -Root $repo -Bump Patch).productVersion -ceq 'RC1.12.100') 'Incorrect decimal patch carry.'
    foreach ($pair in @(@('RC1.12.65534','1.12.0.65534'),@('RC1.12.65535','1.12.1.0'),@('RC65534.65534.2147483647','65534.65534.32768.32767'))) {
        $source.productVersion = $pair[0]; SetFixture $sourcePath $source
        Check ((& $cli -Root $repo).numericVersion -ceq $pair[1]) 'Windows version mapping collided or overflowed.'
    }
    $source.productVersion = 'RC65535.1.0'; SetFixture $sourcePath $source
    MustFail { & $cli -Root $repo } 'exceeds the supported'
    $source.productVersion = 'RC1.12.99'; SetFixture $sourcePath $source
    Write-Output 'PASS decimal version ordering, Windows numeric boundaries and missing Git provenance'

    Copy-Item -LiteralPath (Join-Path $project 'Services/AppInfo.cs') -Destination (Join-Path $repo 'AppInfo.cs')
    [IO.File]::WriteAllText((Join-Path $repo '.gitignore'), "bin/`nobj/`n", $utf8)
    [IO.File]::WriteAllText((Join-Path $repo 'Program.cs'), 'Console.WriteLine(StealthWorkspace.Services.AppInfo.DisplayVersion + "|" + StealthWorkspace.Services.AppInfo.BuildId + "|" + StealthWorkspace.Services.AppInfo.Commit);', $utf8)
    $notes = "## RC1.13.0`r`n`r`n<!-- release-status:RC1.13.0 -->`r`n未公开发布。`r`nA product change.`r`n## RC1.12.99`r`n<!-- release-status:RC1.12.99 -->`r`n未公开发布。`r`nHistorical notes.`r`n"
    [IO.File]::WriteAllText((Join-Path $repo 'CHANGELOG.md'), $notes, $utf8)
    [IO.File]::WriteAllText((Join-Path $repo 'NuGet.Config'), '<configuration><packageSources><clear/></packageSources></configuration>', $utf8)
    $target = [Security.SecurityElement]::Escape((Join-Path $project 'build/Stealth.Version.targets'))
    $proj = Join-Path $repo 'StealthWorkspace.csproj'
    [IO.File]::WriteAllText($proj, @"
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>
<OutputType>Exe</OutputType><AssemblyName>StealthWorkspace</AssemblyName><ImplicitUsings>enable</ImplicitUsings>
<Nullable>enable</Nullable><SelfContained>false</SelfContained><RuntimeIdentifier>$rid</RuntimeIdentifier></PropertyGroup>
<Import Project="$target"/></Project>
"@, $utf8)
    $null = GitFixture @('init','-q','-b','integration')
    $null = GitFixture @('add','.')
    $null = GitFixture @('commit','-q','-m','fixture baseline')
    $head = GitFixture @('rev-parse','HEAD')
    MustFail { & $cli -Action CheckReservation -Root $repo -ExpectedHead $head -ExpectedVersion 'RC1.12.99' } 'no active version allocation'
    $null = GitFixture @('tag','-a','RC1.12.99','-m','fixture baseline')
    $bootstrap = & $cli -Action Complete -Root $repo -ExpectedHead $head -ExpectedVersion 'RC1.12.99'
    Check ($bootstrap.commit -ceq $head -and $bootstrap.reservation -ceq 'complete') 'A checked bootstrap tag cannot be finalized.'
    $null = GitFixture @('worktree','add','-q','-b','parallel',$second,'HEAD')
    $processes = @((StartPrepare $repo $head), (StartPrepare $second $head))
    try {
        foreach ($p in $processes) { if (!$p.WaitForExit(30000)) { throw 'Version allocation timed out.' } }
        Check (@($processes | Where-Object ExitCode -eq 0).Count -eq 1) 'Concurrent worktrees both allocated or both failed.'
        $winner = if ($processes[0].ExitCode -eq 0) { $repo } else { $second }
    } finally { foreach ($p in $processes) { $p.Dispose() } }
    & git -C $winner add -- version.json
    MustFail { & $cli -Action Abandon -Root $winner -ExpectedHead $head -ExpectedVersion 'RC1.12.100' } 'Unstage version.json'
    & git -C $winner restore --staged -- version.json
    $null = & $cli -Action Abandon -Root $winner -ExpectedHead $head -ExpectedVersion 'RC1.12.100'
    Check ((& $cli -Root $winner).productVersion -ceq 'RC1.12.99') 'An abandoned allocation was not restored.'
    $null = & $cli -Action Prepare -Root $repo -Bump Minor -ExpectedHead $head -ExpectedVersion 'RC1.12.99'
    MustFail { & $cli -Action Complete -Root $repo -ExpectedHead $head -ExpectedVersion RC1.13.0 } 'Completion requires'
    $null = GitFixture @('add','version.json')
    $null = GitFixture @('commit','-q','-m','complete fixture update')
    $approved = GitFixture @('rev-parse','HEAD')
    $checked = & $cli -Action CheckReservation -Root $repo -ExpectedHead $approved -ExpectedVersion RC1.13.0
    Check ($checked.reservation -ceq 'verified') 'The prepared release was not authorized to receive its tag.'
    $null = & $hostShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $cli -Action CheckReservation -Root $repo -ExpectedHead $approved -ExpectedVersion RC1.13.0
    Check ($LASTEXITCODE -eq 0) 'Windows PowerShell did not find the reservation under a Unicode worktree path.'
    $null = GitFixture @('tag','-a','RC1.13.0','-m','audited fixture update',$approved)
    $null = & $cli -Action Complete -Root $repo -ExpectedHead $approved -ExpectedVersion RC1.13.0
    MustFail { & $cli -Action Prepare -Root $second -ExpectedHead $head -ExpectedVersion RC1.12.99 } 'highest completed'
    Write-Output 'PASS simultaneous worktrees, conflict rejection, abandon, immutable-tag finalization and stale integration base'

    BuildFixture @('build',$proj,'-c','Release','--nologo','-v:q')
    $app = Join-Path $repo "bin/Release/net10.0/$rid"
    $identity = & $cli -Action Verify -Root $repo -ArtifactDirectory $app -ExpectedHead $approved -RequireClean -Configuration Release -Runtime $rid
    Check ([IO.File]::ReadAllText((Join-Path $app 'CHANGELOG.md')) -ceq $notes) 'The local changelog was altered.'
    $deps = Get-Content (Join-Path $app 'StealthWorkspace.deps.json') -Raw | ConvertFrom-Json
    Check ($null -ne $deps.libraries.'StealthWorkspace/1.13.0') 'The SDK dependency manifest has a stale application version.'
    $actual = & (Join-Path $app 'StealthWorkspace.exe')
    Check ($actual -ceq "RC1.13.0|$($identity.buildId)|$approved") 'The running AppInfo read different metadata.'
    $swapped = [IO.Directory]::CreateDirectory((Join-Path $scratch 'wrong launcher')).FullName
    foreach ($file in 'StealthWorkspace.dll','build-manifest.json') { Copy-Item -LiteralPath (Join-Path $app $file) -Destination $swapped }
    Copy-Item -LiteralPath (Join-Path $app 'StealthWorkspace.dll') -Destination (Join-Path $swapped 'StealthWorkspace.exe')
    MustFail { & $cli -Action Verify -Root $repo -ArtifactDirectory $swapped } 'not a native executable'
    BuildFixture @('build',$proj,'--no-restore','-c','Release','--nologo','-v:q')
    $rebuilt = & $cli -Action Verify -Root $repo -ArtifactDirectory $app -ExpectedHead $approved -RequireClean
    Check ($rebuilt.buildId -cne $identity.buildId -and $rebuilt.productVersion -ceq $identity.productVersion) 'Rebuild changed the product or repeated a build ID.'
    $pub = Join-Path $scratch 'publish'
    BuildFixture @('publish',$proj,'--no-build','--no-restore','-c','Release','-o',$pub,'--nologo','-v:q')
    Check ((& $cli -Action Verify -Root $repo -ArtifactDirectory $pub).buildId -ceq $rebuilt.buildId) 'Publish without compilation restamped the binary.'
    $side = Join-Path $pub 'build-manifest.json'
    [IO.File]::AppendAllText($side, ' ', $utf8)
    MustFail { & $cli -Action Verify -Root $repo -ArtifactDirectory $pub } 'differs from the embedded'
    Write-Output 'PASS running artifact, native and managed metadata, embedded/sidecar equality, unique rebuild IDs, no-build publish and tamper rejection'

    $public = Get-Content $sourcePath -Raw | ConvertFrom-Json -DateKind String
    $public.releaseStatus = 'published'
    $channels = [ordered]@{}
    foreach ($name in 'github','official','personal','news','feed') {
        $channels[$name] = [ordered]@{ status=$(if ($name -eq 'github') { 'verified' } else { 'pending' }); url="https://invalid.example/$name" }
    }
    $public.latestPublicRelease = [ordered]@{ productVersion=$public.productVersion; tag=$public.productVersion; publishedAtUtc='2025-01-01T00:00:00Z';
        baselineCommit=$approved; channels=$channels }
    SetFixture $snapshot $public
    $missingTags = Join-Path $scratch 'checkout without release tags'
    & git clone -q --local --no-tags $repo $missingTags
    if ($LASTEXITCODE) { throw 'Failed to create the local untagged fixture clone.' }
    MustFail { & $cli -Action Stamp -Root $missingTags -VersionFile $snapshot -Configuration Release -OutputDirectory $scratch } 'annotated release tag must point to the reviewed commit'
    & git -C $missingTags -c user.name=Fixture -c user.email=fixture@invalid.example -c tag.gpgSign=false tag -a $public.productVersion -m 'unreviewed fixture tag' $head
    if ($LASTEXITCODE) { throw 'Failed to create the fixture tag.' }
    MustFail { & $cli -Action Stamp -Root $missingTags -VersionFile $snapshot -Configuration Release -OutputDirectory $scratch } 'annotated release tag must point to the reviewed commit'
    BuildFixture @('build',$proj,'--no-restore','-c','Release',"-p:StealthVersionFile=$snapshot",'--nologo','-v:q')
    $published = & $cli -Action Verify -Root $repo -ArtifactDirectory $app -VersionFile $snapshot -ExpectedHead $approved -RequireClean
    $publishedNotes = [regex]::new('未公开发布。').Replace($notes,'已公开发布 · 2025-01-01T00:00:00Z · GitHub RC1.13.0',1)
    Check ([IO.File]::ReadAllText((Join-Path $app 'CHANGELOG.md')) -ceq $publishedNotes) 'Published release notes still report a local build or changed historical text.'
    Check ($published.displayVersion -ceq 'RC1.13.0 (Preview)' -and $published.commit -ceq $approved) 'Status promotion changed the reviewed product.'
    if ($WithPackageArchives) {
        # Exercise the future public path with two small local SDK apphosts.
        # Real executable and assembly bytes are used. No public release exists.
        $archives = [IO.Directory]::CreateDirectory((Join-Path $scratch 'test-archives')).FullName
        foreach ($targetRid in 'win-x64','win-arm64') {
            $platform = if ($targetRid -ceq 'win-x64') { 'x64' } else { 'ARM64' }
            BuildFixture @('build',$proj,'-c','Release','-r',$targetRid,"-p:PlatformTarget=$platform","-p:StealthVersionFile=$snapshot",'--nologo','-v:q')
            $bin = Join-Path $repo "bin/Release/net10.0/$targetRid"
            $built = & $cli -Action Verify -Root $repo -VersionFile $snapshot -ArtifactDirectory $bin -ExpectedHead $approved -RequireClean -RuntimeIdentifier $targetRid
            SetFixture (Join-Path $bin 'release.json') ([ordered]@{version=$built.productVersion;runtime=$targetRid;createdUtc=$built.builtAtUtc;signed=$false;channel='published';commit=$approved;buildId=$built.buildId})
            foreach ($name in 'StealthWorkspace.pri','PRIVACY.md','START-HERE.md') { [IO.File]::WriteAllText((Join-Path $bin $name),'Synthetic packaging fixture.', $utf8) }
            $archivePath = Join-Path $archives "Stealth-$($built.productVersion)-$targetRid.zip"
            $archive = [IO.Compression.ZipFile]::Open($archivePath,'Create')
            try {
                foreach ($name in 'StealthWorkspace.exe','StealthWorkspace.dll','build-manifest.json','CHANGELOG.md','release.json','StealthWorkspace.pri','PRIVACY.md','START-HERE.md') {
                    $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,(Join-Path $bin $name),$name)
                }
            } finally { $archive.Dispose() }
        }
        $sums = Get-ChildItem -LiteralPath $archives -Filter '*.zip' | ForEach-Object { (Get-FileHash $_.FullName).Hash.ToLowerInvariant() + '  ' + $_.Name }
        [IO.File]::WriteAllLines((Join-Path $archives 'SHA256SUMS.txt'), [string[]]$sums, $utf8)
        & (Join-Path $PSScriptRoot 'Test-ReleaseAssetFixtures.ps1') -Directory $archives -Version $public.productVersion -ExpectedCommit $approved
        Write-Output 'PASS local x64 and ARM64 publication simulation using genuine apphosts and assemblies'
    }
    [IO.File]::WriteAllText((Join-Path $repo 'unreviewed.txt'), 'synthetic', $utf8)
    MustFail { & $cli -Action Stamp -Root $repo -VersionFile $snapshot -Configuration Release -OutputDirectory $scratch } 'clean Git checkout'
    SetFixture $sourcePath $public
    MustFail { & $cli -Root $repo } 'requires verification of channel'
    foreach ($channel in $channels.Values) { $channel.status = 'verified' }
    $channels['extra'] = @{status='pending';url='https://invalid.example/extra'}
    SetFixture $sourcePath $public
    MustFail { & $cli -Root $repo } 'requires verification of channel: extra'
    $channels['extra'].status = 'verified'
    SetFixture $sourcePath $public
    [IO.File]::Delete((Join-Path $repo 'unreviewed.txt'))
    $null = GitFixture @('add','version.json')
    $null = GitFixture @('commit','-q','-m','fixture verified channels')
    $null = & $cli -Action Stamp -Root $repo -Configuration Release -OutputDirectory $scratch
    MustFail { & $cli -Action Stamp -Root $repo -VersionFile $snapshot -Configuration Release -OutputDirectory $scratch } 'exact reviewed commit'
    [IO.File]::WriteAllText((Join-Path $repo 'unreviewed.txt'), 'synthetic change', $utf8)
    $null = GitFixture @('add','unreviewed.txt')
    $null = GitFixture @('commit','-q','-m','fixture change outside the approved release')
    MustFail { & $cli -Action Stamp -Root $repo -Configuration Release -OutputDirectory $scratch } 'Product source differs'
    Write-Output 'PASS exact public snapshot, every channel verified, metadata-only public commits and rejection of dirty or unreviewed product code'
} finally {
    $allowed = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
    if ($scratch.StartsWith($allowed, [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($scratch) -match '^StealthVersion-[0-9a-f]{32}$' -and (Test-Path -LiteralPath $scratch)) {
        Remove-Item -LiteralPath $scratch -Recurse -Force
    }
}
