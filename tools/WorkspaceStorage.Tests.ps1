#requires -Version 7.0
$ErrorActionPreference='Stop'
# This synthetic repository lives inside the workspace and has no remote. Production commands never accept a fake catalog.
. (Join-Path $PSScriptRoot 'WorkspaceStorage.ps1') -Mode Retention > $null
. (Join-Path $PSScriptRoot 'WorkspaceStorage.Rotate.ps1')
$root=Assert-Contained (Join-Path $reportDir ('rotation-fixtures/'+[guid]::NewGuid().ToString('N')))
[void][IO.Directory]::CreateDirectory($root)
$reportDir=Join-Path $root 'artifacts/rc-governance';$published=Join-Path $root 'artifacts/published';$localRoot=Join-Path $root 'artifacts/local-builds'
& git -C $root init -q
& git -C $root -c user.name=fixture -c user.email=fixture@localhost commit -q --allow-empty -m fixture
if ($LASTEXITCODE) { throw 'Cannot initialize isolated storage fixture.' }
$commit=& git -C $root rev-parse HEAD
$checks=[Collections.Generic.List[string]]::new()
function Check([bool]$Ok,[string]$Description) { if (!$Ok) { throw $Description };$checks.Add($Description) }
function Add-SyntheticPackage([string]$Version,[string]$Rid,[string]$Directory,[bool]$Local) {
    [void][IO.Directory]::CreateDirectory($Directory)
    $name="Stealth-$Version-$Rid.zip";$path=Join-Path $Directory $name
    $id=[guid]::NewGuid().ToString('N')
    $texts=[ordered]@{'StealthWorkspace.exe'='synthetic entry';'StealthWorkspace.dll'='synthetic library';'StealthWorkspace.deps.json'='{}';'StealthWorkspace.runtimeconfig.json'='{}'}
    if ($Local) {
        $app=Join-Path $Directory 'app';[void][IO.Directory]::CreateDirectory($app)
        $texts['build-manifest.json']=(@{productVersion=$Version;runtimeIdentifier=$Rid;sourceState='clean';releaseStatus='local';commit=$commit;buildId=$id}|ConvertTo-Json -Compress)
        $texts['release.json']=(@{version=$Version;runtime=$Rid;channel='local';commit=$commit;buildId=$id}|ConvertTo-Json -Compress)
    }
    $z=[IO.Compression.ZipFile]::Open($path,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($kv in $texts.GetEnumerator()) {
            $bytes=[Text.Encoding]::UTF8.GetBytes($kv.Value);$stream=$z.CreateEntry($kv.Key).Open()
            try { $stream.Write($bytes) } finally { $stream.Dispose() }
            if ($Local) { [IO.File]::WriteAllBytes((Join-Path $app $kv.Key),$bytes) }
        }
    } finally { $z.Dispose() }
    $sha=(Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant()
    if ($Local) { [IO.File]::WriteAllText((Join-Path $Directory 'SHA256SUMS.txt'),"$sha  $name");[IO.File]::WriteAllText((Join-Path $Directory 'core-tests.txt'),'Passed: 3  Failed: 0  Skipped: 0') }
    return [pscustomobject]@{name=$name;sha=$sha;size=([IO.FileInfo]::new($path)).Length;path=$path}
}
$new='RC1.0.1';$old='RC1.0.0';$unknown='RC0.9.0';$legacy='RC0.8.0';$rids=@('win-arm64','win-x64');$local=@{}
foreach ($version in $old,$new,$unknown) {
    $tagText=@($version,"Source $commit",'Completed 2026-11-28T00:00:00Z','Passed: 3  Failed: 0  Skipped: 0')
    foreach ($rid in $rids) {
        $pkg=Add-SyntheticPackage $version $rid (Join-Path $localRoot "$version/$rid") $true
        $local["$version/$rid"]=$pkg;$tagText+="SHA256 $($pkg.sha)  $($pkg.name)"
    }
    if ($version -ne $unknown) {
        & git -C $root -c user.name=fixture -c user.email=fixture@localhost tag -a $version $commit -m ($tagText -join "`n")
        if ($LASTEXITCODE) { throw 'Cannot tag isolated package.' }
    }
}
$oldPublic=Join-Path $published "v$legacy";$hashes=[ordered]@{};$sizes=[ordered]@{};$side=@()
foreach ($rid in $rids) { $pkg=Add-SyntheticPackage $legacy $rid $oldPublic $false;$hashes[$pkg.name]=$pkg.sha;$sizes[$pkg.name]=$pkg.size;$side+="$($pkg.sha)  $($pkg.name)" }
[IO.File]::WriteAllLines((Join-Path $oldPublic 'SHA256SUMS.txt'),$side)
$catalog=[pscustomobject]@{latest=@([pscustomobject]@{tag='new-a';publishedAt='2026-11-28T06:00:00Z'},[pscustomobject]@{tag='new-b';publishedAt='2026-11-28T05:00:00Z'},[pscustomobject]@{tag='new-c';publishedAt='2026-11-28T04:00:00Z'});records=@{}}
$catalog.records["v$legacy"]=[pscustomobject]@{assets=$hashes;sizes=$sizes;publishedAt='2026-11-20T00:00:00Z'}
$publicChecks=@(1..6|ForEach-Object {[pscustomobject]@{verified=$true}});$latest=@{'win-arm64'=$new;'win-x64'=$new}
function Rotate([bool]$Apply) { return (Invoke-StorageRotation $catalog $publicChecks $latest $Apply) }
$plan=Rotate $false
Check ($plan.files -eq 16 -and [IO.File]::Exists($local["$old/win-x64"].path)) 'Dry-run verifies 2 public ZIPs, 2 completed local ZIPs and 12 matching extracted files without removing any.'
Check (!(Test-Path -LiteralPath $reportDir)) 'Dry-run creates no disk state.'
Check ((Invoke-StorageRotation $null $publicChecks $latest $true).files -eq 0) 'Offline order cannot rotate canonical assets.'
$publicChecks[1].verified=$false;Check ((Rotate $true).files -eq 0) 'A missing protected archive blocks rotation.';$publicChecks[1].verified=$true
$note=Join-Path $oldPublic 'personal-note.txt';[IO.File]::WriteAllText($note,'fixture')
$extra=Join-Path $localRoot "$old/win-x64/app/custom-file";[IO.File]::WriteAllText($extra,'fixture')
$arm=$local["$old/win-arm64"].path;$busy=[IO.File]::Open($arm,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None)
try { Check ((Rotate $false).files -eq 0) 'Extra public or app files, a busy ZIP and missing completion tags protect all affected packages.' } finally { $busy.Dispose() }
$result=Rotate $true
Check ($result.files -eq 7 -and ![IO.File]::Exists($arm) -and [IO.File]::Exists($extra) -and [IO.File]::Exists($note)) 'An eligible architecture rotates independently and user-added files survive.'
Check ([IO.File]::Exists($local["$new/win-arm64"].path) -and [IO.File]::Exists($local["$new/win-x64"].path) -and [IO.File]::Exists($local["$unknown/win-arm64"].path)) 'Both latest architectures and an unattested old package survive.'
[IO.File]::Delete((Assert-Contained $extra));[IO.File]::Delete((Assert-Contained $note))
$x64=$local["$old/win-x64"].path;$original=[IO.File]::ReadAllBytes($x64);[IO.File]::WriteAllBytes($x64,($original+[byte]41))
Check ((Rotate $false).files -eq 2) 'A changed signed local ZIP survives, and its verified public counterpart remains eligible.'
[IO.File]::WriteAllBytes($x64,$original)
$library=Join-Path $localRoot "$old/win-x64/app/StealthWorkspace.dll";$copy=[IO.File]::ReadAllBytes($library);[IO.File]::WriteAllText($library,'tampered')
Check ((Rotate $false).files -eq 2) 'A changed extracted DLL prevents local package rotation.';[IO.File]::WriteAllBytes($library,$copy)
$result=Rotate $true;Check ($result.files -eq 9 -and [IO.File]::Exists((Join-Path $oldPublic 'SHA256SUMS.txt'))) 'Only verified package contents are removed and the public recovery manifest survives.'
Check ((Rotate $false).files -eq 0 -and (Rotate $true).files -eq 0) 'Planning and cleanup are idempotent after rotation.'
$older='RC0.7.0';$folder=Join-Path $published "v$older";$hashes=[ordered]@{};$sizes=[ordered]@{};$side=@()
foreach ($rid in $rids) { $pkg=Add-SyntheticPackage $older $rid $folder $false;$hashes[$pkg.name]=$pkg.sha;$sizes[$pkg.name]=$pkg.size;$side+="$($pkg.sha)  $($pkg.name)" }
[IO.File]::WriteAllLines((Join-Path $folder 'SHA256SUMS.txt'),$side)
$catalog.records["v$older"]=[pscustomobject]@{assets=$hashes;sizes=$sizes;publishedAt='2026-11-10T00:00:00Z'}
Check ((Rotate $false).files -eq 2) 'The complete public pair qualifies before a simulated process interruption.'
$stamp=($hashes.Keys|Sort-Object|ForEach-Object {$hashes[$_]}) -join ':'
[IO.File]::WriteAllText((Get-PackageReceipt (Relative $folder)),$stamp)
[IO.File]::Delete((Assert-Contained $pkg.path))
Check ((Rotate $true).files -eq 1 -and (Rotate $true).files -eq 0) 'A verified receipt resumes the surviving archive and subsequent runs are idempotent.'
"Storage rotation fixtures passed: $($checks.Count)"
