param(
    [Parameter(Mandatory)][ValidateSet('win-x64','win-arm64')][string]$Runtime,
    [string]$Version,
    [string]$OutputDirectory,
    [string]$VersionFile,
    [string]$SourceRoot = (Join-Path $PSScriptRoot '..'),
    [ValidatePattern('^[0-9a-f]{40}$')][string]$ExpectedCommit
)
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path -LiteralPath $SourceRoot).Path
$coordination = [IO.Directory]::CreateDirectory((Join-Path $repoRoot 'artifacts')).FullName
try { $lease = [IO.File]::Open((Join-Path $coordination '.package-build.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
catch [IO.IOException] { throw 'A package build already owns this worktree. Reuse its verified result or run this build in a separate worktree.' }
try {
    $declaration = if ($VersionFile) { (Resolve-Path -LiteralPath $VersionFile).Path } else { Join-Path $repoRoot 'version.json' }
    $policy = Get-Content -LiteralPath $declaration -Raw | ConvertFrom-Json
    if ($Version -and $Version -cne $policy.productVersion) { throw 'Requested version differs from version.json.' }
    $Version = $policy.productVersion
    $head = (git -C $repoRoot rev-parse --verify HEAD).Trim()
    if ($LASTEXITCODE -or ($ExpectedCommit -and $ExpectedCommit -cne $head)) { throw 'The checkout does not match the requested source commit.' }
    if (git -C $repoRoot status --porcelain --untracked-files=normal) { throw 'Commit the reviewed sources before creating a versioned package. Normal dotnet builds can use the working tree.' }
    if (!$OutputDirectory) {
        $folder = if ($policy.releaseStatus -eq 'published') { 'release-builds' } else { 'local-builds' }
        $OutputDirectory = Join-Path $repoRoot "artifacts/$folder/$Version/$Runtime"
    }
    $releaseRoot = [IO.Path]::GetFullPath($OutputDirectory)
    $versionArgs = @{ Action = 'Verify'; Root = $repoRoot; Configuration = 'Release'; RequireClean = $true; RuntimeIdentifier = $Runtime; ExpectedHead = $head }
    if ($VersionFile) { $versionArgs.VersionFile = $declaration }
    if (Test-Path -LiteralPath $releaseRoot) {
        $existing = Join-Path $releaseRoot 'app'
        & "$PSScriptRoot/Version.ps1" @versionArgs -ArtifactDirectory $existing | Out-Null
        $record = Get-Content -LiteralPath (Join-Path $existing 'build-manifest.json') -Raw | ConvertFrom-Json
        $zip = Join-Path $releaseRoot "Stealth-$Version-$Runtime.zip"
        $checksum = (Get-FileHash -LiteralPath $zip).Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($zip)
        if ($record.commit -cne $head -or $record.sourceState -cne 'clean' -or $record.runtimeIdentifier -cne $Runtime -or
            (Get-Content -LiteralPath (Join-Path $releaseRoot 'SHA256SUMS.txt') -Raw).Trim() -cne $checksum -or
            !(Select-String -LiteralPath (Join-Path $releaseRoot 'core-tests.txt') -Pattern '^Passed: [1-9]\d*\s+Failed: 0\s+Skipped: \d+\s*$' -Quiet)) {
            throw 'The existing package does not match this completed build.'
        }
        Write-Output "Verified existing package: $zip"
        & "$PSScriptRoot/Test-ArchiveFiles.ps1" -Archive $zip -AppDirectory $existing -Exact
        return
    }
    $outputParent = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($releaseRoot)).FullName
    $stage = Join-Path $outputParent ('.pack-' + [guid]::NewGuid().ToString('N'))
    $appRoot = Join-Path $stage 'app'
    try {
        New-Item -ItemType Directory -Path $appRoot -Force | Out-Null
        $platform = if ($Runtime -eq 'win-arm64') { 'ARM64' } else { 'x64' }
        $projectFile = Join-Path $repoRoot 'StealthWorkspace.csproj'
        $publishOptions = @('-r', $Runtime, "-p:Platform=$platform", '--self-contained', 'true', '-p:ContinuousIntegrationBuild=true', '-p:DebugType=none', '-p:DebugSymbols=false', '--nologo')
        $publishOptions += "-p:_VersionCommand=$PSScriptRoot/Version.ps1"
        if ($VersionFile) { $publishOptions += "-p:StealthVersionFile=$declaration" }
        & dotnet publish $projectFile -c Release @publishOptions -o $appRoot
        if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
        & "$PSScriptRoot/Version.ps1" @versionArgs -ArtifactDirectory $appRoot | Out-Null
        $record = Get-Content -LiteralPath (Join-Path $appRoot 'build-manifest.json') -Raw | ConvertFrom-Json
        if ($record.commit -cne $head -or $record.sourceState -cne 'clean' -or $record.runtimeIdentifier -cne $Runtime) { throw 'Package provenance is incomplete.' }
        foreach ($required in 'StealthWorkspace.exe','StealthWorkspace.dll','StealthWorkspace.deps.json','StealthWorkspace.runtimeconfig.json','StealthWorkspace.pri','Assets/AppIcon.ico') {
            if (!(Test-Path -LiteralPath (Join-Path $appRoot $required) -PathType Leaf)) { throw "Missing runtime file: $required" }
        }
        $forbidden = Get-ChildItem -LiteralPath $appRoot -Recurse -Force | Where-Object {
            $_.Name -match '^(WorkspaceData|MediaVault|IsolatedDownloads.*|DownloadStaging|BrowserSessions|BrowserAccounts|Stealth_WebProfile.*|StealthVault_Store|system_catalog\.dat.*|rotate\.dat.*|remove\.dat.*|settings\.dat.*|cloud_sync\.dat.*|unlock-state\.dat.*|app\.log.*|crash\.log|\.migrated|\.legacy-import-disabled.*|\.legacy-migration-.*)$' -or $_.Extension -in '.svault','.svbackup','.swbackup','.swtransfer','.pfx','.key','.dmp'
        }
        if ($forbidden) { throw 'Publish output contains private data or signing material; packaging stopped.' }
        # Compile the same optimized sources and RID with a headless entry point.
        # Only appRoot is distributed. The verifier has separate publish and intermediate outputs.
        $validationRoot = Join-Path $repoRoot "bin/CoreValidation/$Runtime/publish"
        & dotnet publish $projectFile -c CoreValidation @publishOptions -o $validationRoot
        if ($LASTEXITCODE -ne 0) { throw 'Core validation publish failed.' }
        & (Join-Path $PSScriptRoot 'Test-Core.ps1') -PublishDirectory $validationRoot -OutputPath (Join-Path $stage 'core-tests.txt')
        Copy-Item -LiteralPath (Join-Path $repoRoot 'tools/Install-Shortcuts.ps1') -Destination $appRoot
        Copy-Item -LiteralPath (Join-Path $repoRoot 'docs/INSTALL.md') -Destination (Join-Path $appRoot 'START-HERE.md')
        Copy-Item -LiteralPath (Join-Path $repoRoot 'docs/PRIVACY.md') -Destination (Join-Path $appRoot 'PRIVACY.md')
        if (!(Test-Path -LiteralPath (Join-Path $appRoot 'CHANGELOG.md') -PathType Leaf)) { throw 'Generated version-specific changelog is missing.' }
        Copy-Item -LiteralPath (Join-Path $repoRoot 'THIRD-PARTY-NOTICES.md') -Destination $appRoot
        if (Test-Path -LiteralPath (Join-Path $repoRoot 'WINDOWS-LINKING-EXCEPTION.txt')) {
            foreach ($guide in 'WEBSITE-GROUPS.md','MEDIA-FOLDERS.md') {
                Copy-Item -LiteralPath (Join-Path $repoRoot "docs/$guide") -Destination $appRoot
            }
            foreach ($name in 'LICENSE','WINDOWS-LINKING-EXCEPTION.txt') {
                if (!(Test-Path -LiteralPath (Join-Path $appRoot $name))) { throw "Missing project license file: $name" }
            }
            $packageLegal = [IO.Directory]::CreateDirectory((Join-Path $appRoot 'docs')).FullName
            Copy-Item -LiteralPath (Join-Path $repoRoot 'docs/LICENSING.md') -Destination $packageLegal
            foreach ($notice in 'Assets/AppIcon.README.md','website/BRAND-ASSETS.md') {
                $destination = Join-Path $appRoot $notice
                $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
                Copy-Item -LiteralPath (Join-Path $repoRoot $notice) -Destination $destination
            }
            Copy-Item -LiteralPath $declaration -Destination (Join-Path $appRoot 'BUILD-VERSION.json')
            @("Stealth $Version", "Git commit $head", "Corresponding source: https://github.com/canonliuliang/StealthWorkspace/archive/$head.zip",
                "Build with global.json and the architecture lock file. See VERSIONING.md and tools/Build-Release.ps1 in the source.",
                "This package's BUILD-VERSION.json is the version snapshot used for compilation. See docs/LICENSING.md for dependency sources and terms.") |
                Set-Content -LiteralPath (Join-Path $appRoot 'SOURCE.txt') -Encoding utf8
        }
        # Carry the actual license/notice files for resolved packages, including the
        # self-contained .NET runtime, rather than only linking to mutable web pages.
        $licenseRoot = Join-Path $appRoot 'licenses'
        New-Item -ItemType Directory -Path $licenseRoot -Force | Out-Null
        $assets = Get-Content (Join-Path $repoRoot 'obj/project.assets.json') -Raw | ConvertFrom-Json
        $deps = Get-Content (Join-Path $appRoot 'StealthWorkspace.deps.json') -Raw | ConvertFrom-Json
        if (Test-Path -LiteralPath (Join-Path $repoRoot 'WINDOWS-LINKING-EXCEPTION.txt')) {
            foreach ($name in 'Microsoft-DotNet-Library-License.htm','Microsoft-Windows-SDK-License.rtf') {
                Copy-Item -LiteralPath (Join-Path $repoRoot "licenses/$name") -Destination $licenseRoot -ErrorAction Stop
            }
            $projection = @($deps.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'runtimepack.Microsoft.Windows.SDK.NET.Ref/*' })
            if ($projection.Count -ne 1) { throw 'Cannot identify the Windows SDK projection used by this build.' }
            $key = $projection[0].Substring('runtimepack.'.Length).ToLowerInvariant()
            $vendor = $assets.packageFolders.PSObject.Properties.Name | ForEach-Object { Join-Path $_ $key } |
                Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
            if (!$vendor) { throw "Windows SDK reference package missing: $key" }
            foreach ($name in 'Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll') {
                $sources = @(Get-ChildItem -LiteralPath (Join-Path $vendor 'lib') -Filter $name -File -Recurse)
                $actualHash = (Get-FileHash -LiteralPath (Join-Path $appRoot $name)).Hash
                $vendorHashes = @($sources | ForEach-Object { (Get-FileHash -LiteralPath $_.FullName).Hash })
                if ($actualHash -notin $vendorHashes) { throw "Modified Windows SDK redistributable: $name" }
            }
        }
        $packageKeys = @($assets.libraries.PSObject.Properties.Name) + @($deps.libraries.PSObject.Properties.Name)
        foreach ($key in ($packageKeys | Sort-Object -Unique)) {
            $packageKey = $key.ToLowerInvariant().Replace('runtimepack.','')
            if ($packageKey -notmatch '^[a-z0-9_.-]+/[a-z0-9_.+-]+$') { continue }
            foreach ($cache in $assets.packageFolders.PSObject.Properties.Name) {
                $packageRoot = Join-Path $cache $packageKey
                if (!(Test-Path -LiteralPath $packageRoot -PathType Container)) { continue }
                $notices = @(Get-ChildItem -LiteralPath $packageRoot -File | Where-Object { $_.Name -match '^((sdk_)?licen[cs]e|notice|third[-_. ]?party[-_. ]?notices?)(\.|$)' })
                if ($notices.Count -eq 0) { continue }
                $destination = Join-Path $licenseRoot ($packageKey.Replace('/','-'))
                New-Item -ItemType Directory -Path $destination -Force | Out-Null
                foreach ($notice in $notices) { Copy-Item -LiteralPath $notice.FullName -Destination $destination }
                break
            }
        }
        if (!(Get-ChildItem -LiteralPath $licenseRoot -Directory | Where-Object Name -Like 'microsoft.netcore.app.runtime*')) { throw 'Self-contained .NET runtime license is missing.' }
        if ((Test-Path -LiteralPath (Join-Path $appRoot 'onnxruntime.dll')) -and
            !(Get-ChildItem -Path (Join-Path $licenseRoot 'microsoft.windows.ai.machinelearning-*/ThirdPartyNotices.txt') -File)) {
            throw 'The Windows ML third-party notice for the bundled runtime is missing.'
        }
        [ordered]@{version=$record.productVersion;runtime=$Runtime;createdUtc=$record.builtAtUtc;signed=$false;channel=$record.releaseStatus;commit=$head;buildId=$record.buildId} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $appRoot 'release.json') -Encoding utf8
        $zipPath = Join-Path $stage "Stealth-$Version-$Runtime.zip"
        Compress-Archive -Path (Join-Path $appRoot '*') -DestinationPath $zipPath -CompressionLevel Optimal
        $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $([IO.Path]::GetFileName($zipPath))" | Set-Content -LiteralPath (Join-Path $stage 'SHA256SUMS.txt') -Encoding ascii
        if ((git -C $repoRoot rev-parse HEAD) -cne $head -or (git -C $repoRoot status --porcelain --untracked-files=normal)) { throw 'Source changed during packaging.' }
        [IO.Directory]::Move($stage, $releaseRoot)
        Write-Output "Package: $(Join-Path $releaseRoot ([IO.Path]::GetFileName($zipPath)))"
        Write-Output "SHA256: $hash"
    } finally {
        if (Test-Path -LiteralPath $stage) {
            $actual = (Resolve-Path -LiteralPath $stage).Path
            if ([IO.Path]::GetDirectoryName($actual) -ne $outputParent -or [IO.Path]::GetFileName($actual) -notmatch '^\.pack-[0-9a-f]{32}$' -or
                ((Get-Item -LiteralPath $actual -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                (Get-ChildItem -LiteralPath $actual -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) { throw "Retained unexpected staging path: $stage" }
            Remove-Item -LiteralPath $actual -Recurse -Force
        }
    }
} finally { $lease.Dispose() }
