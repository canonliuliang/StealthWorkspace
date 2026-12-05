param(
    [Parameter(Mandatory)][ValidateSet('win-x64', 'win-arm64')][string]$Runtime,
    [string]$AppDirectory,
    [string]$Version,
    [string]$OutputDirectory,
    [string]$IsccPath,
    [string]$SourceRoot = (Join-Path $PSScriptRoot '..')
)
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path -LiteralPath $SourceRoot).Path
$versionJsonPath = Join-Path $repoRoot 'version.json'
$policy = Get-Content -LiteralPath $versionJsonPath -Raw | ConvertFrom-Json
if (!$Version) { $Version = $policy.productVersion }

if (!$AppDirectory) {
    $folder = if ($policy.releaseStatus -eq 'published') { 'release-builds' } else { 'local-builds' }
    $AppDirectory = Join-Path $repoRoot "artifacts/$folder/$Version/$Runtime/app"
}
$appRoot = (Resolve-Path -LiteralPath $AppDirectory).Path
foreach ($required in 'StealthWorkspace.exe', 'StealthWorkspace.dll', 'Assets\AppIcon.ico') {
    if (!(Test-Path -LiteralPath (Join-Path $appRoot $required) -PathType Leaf)) {
        throw "Incomplete published app directory ($appRoot): missing $required"
    }
}

$numericVersion = $null
$buildManifest = Join-Path $appRoot 'build-manifest.json'
if (Test-Path -LiteralPath $buildManifest -PathType Leaf) {
    $manifest = Get-Content -LiteralPath $buildManifest -Raw | ConvertFrom-Json
    if ($manifest.productVersion -and $manifest.productVersion -cne $Version) {
        throw "App directory version ($($manifest.productVersion)) does not match requested version ($Version)."
    }
    if ($manifest.runtimeIdentifier -and $manifest.runtimeIdentifier -cne $Runtime) {
        throw "App directory runtime ($($manifest.runtimeIdentifier)) does not match requested runtime ($Runtime)."
    }
    $numericVersion = $manifest.numericVersion
}
if (!$numericVersion) {
    if ($Version -match '^RC(\d+)\.(\d+)\.(\d+)$') {
        $numericVersion = "0.$($Matches[1]).$($Matches[2]).$($Matches[3])"
    } elseif ($Version -match '^v?(\d+)\.(\d+)\.(\d+)$') {
        $numericVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3]).0"
    } else {
        $numericVersion = '0.3.4.0'
    }
}

if (!$OutputDirectory) {
    $OutputDirectory = Split-Path -Path $appRoot -Parent
}
$outDir = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName

if (!$IsccPath) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    )
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            $IsccPath = $candidate
            break
        }
    }
    if (!$IsccPath) {
        $cmd = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
        if ($cmd) { $IsccPath = $cmd.Source }
    }
}
if (!$IsccPath -or !(Test-Path -LiteralPath $IsccPath -PathType Leaf)) {
    throw 'Inno Setup 6 compiler (ISCC.exe) not found. Install via: winget install JRSoftware.InnoSetup --scope user'
}

$issPath = Join-Path $repoRoot 'installer\StealthSetup.iss'
if (!(Test-Path -LiteralPath $issPath -PathType Leaf)) {
    throw "Installer script missing: $issPath"
}

$arch = if ($Runtime -eq 'win-arm64') { 'arm64' } else { 'x64' }
$baseName = "Stealth-Setup-$Version-$Runtime"
$expectedExe = Join-Path $outDir "$baseName.exe"

Write-Output "Compiling Inno Setup installer: $baseName.exe (arch=$arch, version=$Version/$numericVersion)"
& $IsccPath `
    "/DAppVersion=$Version" `
    "/DAppNumericVersion=$numericVersion" `
    "/DAppArch=$arch" `
    "/DSourceDir=$appRoot" `
    "/DOutputDir=$outDir" `
    "/DOutputBaseFilename=$baseName" `
    $issPath
if ($LASTEXITCODE -ne 0) {
    throw "ISCC.exe failed with exit code $LASTEXITCODE"
}
if (!(Test-Path -LiteralPath $expectedExe -PathType Leaf)) {
    throw "Installer output missing after ISCC succeeded: $expectedExe"
}

$hash = (Get-FileHash -LiteralPath $expectedExe -Algorithm SHA256).Hash.ToLowerInvariant()
$shaFile = "$expectedExe.sha256"
"$hash  $([IO.Path]::GetFileName($expectedExe))" | Set-Content -LiteralPath $shaFile -Encoding ascii

$sizeMb = [Math]::Round((Get-Item -LiteralPath $expectedExe).Length / 1MB, 2)
Write-Output "Installer: $expectedExe ($sizeMb MB)"
Write-Output "SHA256:    $hash"
Write-Output "Checksum:  $shaFile"
