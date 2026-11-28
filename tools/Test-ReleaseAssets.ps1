param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Za-z][0-9A-Za-z.-]{0,63}$')][string]$Version,
    [string]$ReferenceDirectory,
    [ValidatePattern('^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$')][string]$ExpectedCommit
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Version.Common.ps1')
. (Join-Path $PSScriptRoot 'Version.Pe.ps1')
. (Join-Path $PSScriptRoot 'Version.Changelog.ps1')
$strictUtf8 = [Text.UTF8Encoding]::new($false, $true)
if ($ExpectedCommit) { $ExpectedCommit = $ExpectedCommit.ToLowerInvariant() }

function Read-PackageBytes($Entry, [int]$Limit) {
    if (!$Entry -or $Entry.Length -lt 1 -or $Entry.Length -gt $Limit) { throw 'Missing or invalid package file size.' }
    $inputStream = $Entry.Open()
    try {
        [byte[]]$bytes = [byte[]]::new([int]$Entry.Length)
        $position = 0
        while ($position -lt $bytes.Length) {
            $read = $inputStream.Read($bytes, $position, $bytes.Length - $position)
            if ($read -le 0) { throw 'Incomplete package file.' }
            $position += $read
        }
        if ($inputStream.ReadByte() -ne -1) { throw 'Package file exceeds declared length.' }
        return ,$bytes
    } finally { $inputStream.Dispose() }
}

function Test-PackageBinary($entry, [string]$machine, [switch]$CheckAssembly, [byte[]]$ManifestBytes, [byte[]]$NotesBytes) {
    $image = [IO.MemoryStream]::new((Read-PackageBytes $entry 67108864), $false)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($image)
        try {
            $headers = $pe.PEHeaders
            if ($headers.CoffHeader.Machine.ToString() -cne $machine -or $headers.PEHeader.Magic.ToString() -cne 'PE32Plus') {
                throw "$($entry.FullName) is not a 64-bit $machine Windows image"
            }
            $isDll = ($headers.CoffHeader.Characteristics -band [Reflection.PortableExecutable.Characteristics]::Dll) -ne 0
            if (($CheckAssembly -and !$headers.CorHeader) -or (!$CheckAssembly -and ($isDll -or $headers.CorHeader))) { throw "Incorrect PE application type: $($entry.FullName)" }
            $win = @(Read-PeWindowsVersion $pe)
            $fileVersion = $win[0].FileVersion
            foreach ($record in $win) {
                $product = if ($ManifestBytes) { $publicDisplay } elseif ($ExpectedCommit) { "$Version+$ExpectedCommit" } else { $record.ProductVersion.Split('+')[0] }
                if ((!$ExpectedCommit -and !$ManifestBytes -and $product -cne $Version) -or
                    (($ExpectedCommit -or $ManifestBytes) -and $record.ProductVersion -cne $product) -or
                    $record.FileVersion -cne $fileVersion -or $record.FixedFileVersion -cne $fileVersion -or
                    ($ManifestBytes -and $fileVersion -cne $numbers.NumericVersion)) {
                    throw 'Windows native version differs from the expected version or commit.'
                }
            }
            if (!$CheckAssembly) { return $fileVersion }
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $assembly = $metadata.GetAssemblyDefinition()
            if ($metadata.GetString($assembly.Name) -cne 'StealthWorkspace') { throw 'Incorrect managed application assembly' }
            if ($ManifestBytes) {
                if ($assembly.Version.ToString() -cne $numbers.NumericVersion) { throw 'Assembly numeric version differs from the published declaration.' }
                $embedded = Read-PeEmbeddedBytes $pe $metadata 'StealthWorkspace.BuildManifest.json' 131072
                if ([Convert]::ToBase64String($embedded) -cne [Convert]::ToBase64String($ManifestBytes)) { throw 'Published manifest differs from the actual application.' }
                $notes = Read-PeEmbeddedBytes $pe $metadata 'StealthWorkspace.About.Changelog' 2097152
                if ([Convert]::ToBase64String($notes) -cne [Convert]::ToBase64String($NotesBytes)) { throw 'Published changelog differs from the actual application.' }
            }
            foreach ($handle in $assembly.GetCustomAttributes()) {
                $attribute = $metadata.GetCustomAttribute($handle)
                if ($attribute.Constructor.Kind -ne 'MemberReference') { continue }
                $constructor = $metadata.GetMemberReference([Reflection.Metadata.MemberReferenceHandle]$attribute.Constructor)
                if ($constructor.Parent.Kind -ne 'TypeReference') { continue }
                $type = $metadata.GetTypeReference([Reflection.Metadata.TypeReferenceHandle]$constructor.Parent)
                if ($metadata.GetString($type.Namespace) -cne 'System.Reflection' -or
                    $metadata.GetString($type.Name) -cne 'AssemblyInformationalVersionAttribute') { continue }
                $value = $metadata.GetBlobReader($attribute.Value)
                if ($value.ReadUInt16() -ne 1) { throw 'Invalid assembly version attribute' }
                $actual = $value.ReadSerializedString()
                $identityMatches = if ($ManifestBytes) { $actual -ceq $publicDisplay } else {
                    $actual.Split('+')[0] -ceq $Version -and (!$ExpectedCommit -or $actual -ieq "$Version+$ExpectedCommit")
                }
                if (!$identityMatches) {
                    throw "Managed assembly identity '$actual' differs from the expected version or commit"
                }
                return $fileVersion
            }
            throw 'The managed application is missing its informational version'
        } finally { $pe.Dispose() }
    } finally { $image.Dispose() }
}

$root = (Resolve-Path -LiteralPath $Directory).Path
$newSeries = $Version.StartsWith('RC', [StringComparison]::Ordinal)
$publicDisplay = Get-PublicDisplayVersion $Version $ExpectedCommit
if ($newSeries) { $numbers = Get-ProductNumbers $Version; if (!$ExpectedCommit) { throw 'Public RC archives require a reviewed source commit.' } }
$priorIdentity = $null
$manifest = @(Get-Content -LiteralPath (Join-Path $root 'SHA256SUMS.txt'))
if ($manifest.Count -ne 2) { throw 'The public checksum manifest must list exactly two archives.' }
foreach ($runtime in 'win-x64', 'win-arm64') {
    $name = "Stealth-$Version-$runtime.zip"
    $matchesForFile = @(Get-ChildItem -LiteralPath $root -Recurse -File -Filter $name)
    if ($matchesForFile.Count -ne 1) { throw "Expected exactly one $name" }
    $path = $matchesForFile[0].FullName
    $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($manifest -cnotcontains "$hash  $name") { throw "Checksum or filename mismatch for $runtime" }
    if ($ReferenceDirectory) {
        $original = @(Get-ChildItem -LiteralPath $ReferenceDirectory -Recurse -File -Filter $name)
        if ($original.Count -ne 1 -or (Get-FileHash -LiteralPath $original[0].FullName).Hash -ne $hash) {
            throw "Downloaded asset differs from its tagged build for $runtime"
        }
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $entryNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $zip.Entries) {
            if (!$entryNames.Add($entry.FullName.Replace('\','/'))) { throw "Duplicate archive entry $($entry.FullName) in $runtime" }
        }
        foreach ($required in 'release.json', 'StealthWorkspace.exe', 'StealthWorkspace.dll', 'StealthWorkspace.pri', 'START-HERE.md', 'PRIVACY.md') {
            $entry = $zip.GetEntry($required)
            if (!$entry -or $entry.Length -le 0) { throw "$runtime missing or empty $required" }
        }
        $machine = if ($runtime -eq 'win-x64') { 'Amd64' } else { 'Arm64' }
        $manifestBytes = $notesBytes = $null
        if ($newSeries) {
            $entry = $zip.GetEntry('build-manifest.json')
            $manifestBytes = Read-PackageBytes $entry 131072
            $identity = ConvertFrom-VersionJson ($strictUtf8.GetString($manifestBytes).TrimStart([char]0xFEFF))
            if (!$ExpectedCommit -or $identity.commit -cne $ExpectedCommit -or $identity.latestPublicRelease.baselineCommit -cne $ExpectedCommit -or
                $identity.productVersion -cne $Version -or $identity.displayVersion -cne $publicDisplay -or $identity.releaseStatus -cne 'published' -or
                $identity.runtimeIdentifier -cne $runtime -or $identity.sourceState -cne 'clean' -or $identity.configuration -cne 'Release' -or
                $identity.buildId -cnotmatch '^[0-9a-f]{32}\z' -or $identity.numericVersion -cne $numbers.NumericVersion -or
                $identity.latestPublicRelease.tag -cne $Version -or $identity.builtAtUtc -cnotmatch 'Z\z') { throw 'Public build differs from the expected version or commit.' }
            $null = Confirm-VersionDeclaration $identity $true
            $notesBytes = Read-PackageBytes ($zip.GetEntry('CHANGELOG.md')) 2097152
            $notes = $strictUtf8.GetString($notesBytes)
            if ((Format-ReleaseChangelog $notes $identity) -cne $notes) { throw 'Published changelog still has a different release status.' }
            if ($priorIdentity) {
                $first = [Text.Json.Nodes.JsonNode]::Parse((ConvertTo-Json $priorIdentity.latestPublicRelease -Depth 12 -Compress))
                $now = [Text.Json.Nodes.JsonNode]::Parse((ConvertTo-Json $identity.latestPublicRelease -Depth 12 -Compress))
                if ($priorIdentity.buildId -ceq $identity.buildId -or ![Text.Json.Nodes.JsonNode]::DeepEquals($first,$now)) { throw 'The two architectures do not identify distinct builds of one public release.' }
            }
            $priorIdentity = $identity
        }
        $native = Test-PackageBinary $zip.GetEntry('StealthWorkspace.exe') $machine -ManifestBytes $manifestBytes
        $managed = Test-PackageBinary $zip.GetEntry('StealthWorkspace.dll') $machine -CheckAssembly -ManifestBytes $manifestBytes -NotesBytes $notesBytes
        if ($native -cne $managed) { throw 'Native and managed Windows file versions differ.' }
        $meta = ConvertFrom-VersionJson ($strictUtf8.GetString((Read-PackageBytes ($zip.GetEntry('release.json')) 131072)).TrimStart([char]0xFEFF))
        $channel = if ($newSeries) { 'published' } else { 'preview' }
        if ($meta.version -cne $Version -or $meta.runtime -cne $runtime -or $meta.channel -cne $channel -or $meta.signed -isnot [bool] -or $meta.signed -or
            ($newSeries -and ($meta.commit -cne $ExpectedCommit -or $meta.buildId -cne $identity.buildId -or
                $meta.createdUtc -cnotmatch 'Z\z' -or [DateTimeOffset]::Parse($meta.createdUtc) -ne [DateTimeOffset]::Parse($identity.builtAtUtc)))) {
            throw "The archive does not match its release identity for $runtime"
        }
    }
    finally { $zip.Dispose() }
    Write-Output "$hash  $name"
}
