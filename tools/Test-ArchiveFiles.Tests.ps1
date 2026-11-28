#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$temp = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd([IO.Path]::DirectorySeparatorChar)
$root = [IO.Directory]::CreateDirectory((Join-Path $temp ('stealth-local-archive-' + [guid]::NewGuid().ToString('N')))).FullName
try {
    $app = [IO.Directory]::CreateDirectory((Join-Path $root 'app')).FullName
    $names = @('StealthWorkspace.exe','StealthWorkspace.dll','StealthWorkspace.pri','release.json','build-manifest.json','CHANGELOG.md','library.dll')
    foreach ($name in $names) { [IO.File]::WriteAllText((Join-Path $app $name),$name) }
    function New-TestArchive([string]$Path, [string[]]$Entries) {
        $archive = [IO.Compression.ZipFile]::Open($Path,'Create')
        try { foreach ($item in $Entries) { [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,(Join-Path $app $item),$item) } }
        finally { $archive.Dispose() }
    }
    $zip = Join-Path $root 'sample.zip'
    New-TestArchive $zip $names
    & "$PSScriptRoot/Test-ArchiveFiles.ps1" -Archive $zip -AppDirectory $app -Exact
    [IO.File]::WriteAllText((Join-Path $app 'extra-user-file'),'fixture')
    & "$PSScriptRoot/Test-ArchiveFiles.ps1" -Archive $zip -AppDirectory $app
    foreach ($scenario in 'extra','empty','missing','duplicate','changed') {
        $test = Join-Path $root ($scenario + '.zip')
        $entries = switch ($scenario) {
            empty { @() }
            missing { $names | Where-Object { $_ -ne 'StealthWorkspace.dll' } }
            duplicate { $names + $names[0] }
            default { $names }
        }
        New-TestArchive $test $entries
        if ($scenario -eq 'changed') { [IO.File]::WriteAllText((Join-Path $app $names[0]),'changed') }
        $rejected = $false
        try { & "$PSScriptRoot/Test-ArchiveFiles.ps1" -Archive $test -AppDirectory $app -Exact:($scenario -eq 'extra') } catch { $rejected = $true }
        if (!$rejected) { throw "Accepted invalid archive: $scenario" }
        Write-Output "PASS $scenario"
    }
} finally {
    $real = (Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($real) -ne $temp -or [IO.Path]::GetFileName($real) -notmatch '^stealth-local-archive-[0-9a-f]{32}$' -or
        ((Get-Item -LiteralPath $real).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $real -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) { throw 'Unexpected test path retained.' }
    Remove-Item -LiteralPath $real -Recurse -Force
}
