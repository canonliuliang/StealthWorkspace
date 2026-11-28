#requires -Version 7.0
param([Parameter(Mandatory)][string]$Archive, [Parameter(Mandatory)][string]$AppDirectory, [switch]$Exact)
$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Archive).Path)
try {
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $zip.Entries) {
        if (!$entry.Name) { continue }
        $relative = $entry.FullName.Replace('\','/')
        if (!$names.Add($relative)) { throw 'Duplicate program entry in the archive.' }
        $path = [IO.Path]::GetFullPath((Join-Path $app $entry.FullName))
        if (!$path.StartsWith($app + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid archive entry path.' }
        $stream = $entry.Open()
        try { $expected = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
        if ((Get-FileHash -LiteralPath $path).Hash -cne $expected) { throw "File differs from the archive: $($entry.FullName)" }
    }
    foreach ($name in 'StealthWorkspace.exe','StealthWorkspace.dll','StealthWorkspace.pri','release.json','build-manifest.json','CHANGELOG.md') {
        if (!$names.Contains($name)) { throw "Missing required release file: $name" }
    }
    if ($Exact) {
        foreach ($file in [IO.DirectoryInfo]::new($app).EnumerateFiles('*',[IO.SearchOption]::AllDirectories)) {
            $path = [IO.Path]::GetRelativePath($app,$file.FullName).Replace('\','/')
            if (!$names.Contains($path)) { throw "The package omits a program file: $path" }
        }
    }
} finally { $zip.Dispose() }
