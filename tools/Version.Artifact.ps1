# Offline PE inspection. Loading the target assembly would lock it and could
# require the target architecture and Windows App SDK to be installed.
. (Join-Path $PSScriptRoot 'Version.Pe.ps1')
function Read-StealthEmbeddedManifest([string]$Path) {
    if (!('System.Reflection.PortableExecutable.PEReader' -as [type])) { throw 'Artifact verification requires PowerShell 7 (.NET).' }
    $stream = [IO.File]::OpenRead($Path)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $identity = $metadata.GetAssemblyDefinition()
            if ($metadata.GetString($identity.Name) -cne 'StealthWorkspace') { throw 'Incorrect assembly identity.' }
            $bytes = Read-PeEmbeddedBytes $pe $metadata 'StealthWorkspace.BuildManifest.json' 131072
            $data = ConvertFrom-VersionJson ([Text.UTF8Encoding]::new($false, $true).GetString($bytes))
            return [pscustomobject]@{ Data=$data; Bytes=$bytes; AssemblyVersion=$identity.Version.ToString() }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}

function Confirm-Artifact([string]$Directory, $Source, [string]$Head, [bool]$Clean, [string]$Config, [string]$Rid) {
    $dll = Join-Path $Directory 'StealthWorkspace.dll'
    $exe = Join-Path $Directory 'StealthWorkspace.exe'
    $sidecar = Get-Item -LiteralPath (Join-Path $Directory 'build-manifest.json') -ErrorAction Stop
    if ($sidecar.Length -gt 131072) { throw 'Invalid external manifest size.' }
    $embedded = Read-StealthEmbeddedManifest $dll
    if ([Convert]::ToBase64String($embedded.Bytes) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($sidecar.FullName))) {
        throw 'External build manifest differs from the embedded bytes.'
    }
    $data = $embedded.Data
    $numbers = Get-ProductNumbers $Source.productVersion
    $display = if ($Source.releaseStatus -ceq 'published') { Get-PublicDisplayVersion $Source.productVersion $Source.latestPublicRelease.baselineCommit } else { $Source.productVersion }
    if ($data.schemaVersion -ne 1 -or $data.productVersion -cne $Source.productVersion -or
        $data.releaseStatus -cne $Source.releaseStatus -or $data.displayVersion -cne $display -or
        $data.numericVersion -cne $numbers.NumericVersion -or $embedded.AssemblyVersion -cne $numbers.NumericVersion) {
        throw 'Source, build manifest and assembly versions disagree.'
    }
    # Compare the complete public record structurally, including all channels.
    $first = [Text.Json.Nodes.JsonNode]::Parse((ConvertTo-Json -InputObject $data.latestPublicRelease -Depth 12 -Compress))
    $other = [Text.Json.Nodes.JsonNode]::Parse((ConvertTo-Json -InputObject $Source.latestPublicRelease -Depth 12 -Compress))
    if (![Text.Json.Nodes.JsonNode]::DeepEquals($first, $other)) { throw 'Artifact has a different public release record.' }
    [DateTimeOffset]$time = [DateTimeOffset]::MinValue
    if ($data.buildId -cnotmatch '^[0-9a-f]{32}\z' -or $data.builtAtUtc -cnotmatch 'Z\z' -or
        ![DateTimeOffset]::TryParse($data.builtAtUtc, [ref]$time) -or !$data.configuration -or
        $data.sourceState -cnotin 'clean','dirty','unknown' -or
        ($null -ne $data.commit -and !(Test-CommitId $data.commit)) -or
        ($data.sourceState -cne 'unknown' -and !$data.commit)) { throw 'Artifact contains incomplete build provenance.' }
    if (($Head -and $data.commit -cne $Head) -or ($Clean -and $data.sourceState -cne 'clean') -or
        ($Config -and $data.configuration -cne $Config) -or ($Rid -and $data.runtimeIdentifier -cne $Rid)) {
        throw 'Artifact provenance does not meet the requested build constraints.'
    }
    if ($data.releaseStatus -ceq 'published' -and $data.sourceState -cne 'clean') { throw 'Published artifact lacks a clean source identity.' }
    foreach ($image in $dll, $exe) {
        $stream = [IO.File]::OpenRead($image)
        try {
            $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
            try {
                if ($image -ceq $exe) {
                    if ($pe.PEHeaders.CorHeader -or ($pe.PEHeaders.CoffHeader.Characteristics -band [Reflection.PortableExecutable.Characteristics]::Dll)) {
                        throw 'The application launcher is not a native executable.'
                    }
                    $machine = @{ 'win-arm64'='Arm64'; 'win-x64'='Amd64'; 'win-x86'='I386' }[[string]$data.runtimeIdentifier]
                    if ($machine -and $pe.PEHeaders.CoffHeader.Machine.ToString() -cne $machine) { throw 'Application machine differs from the build manifest.' }
                }
                foreach ($info in (Read-PeWindowsVersion $pe)) {
                    if ($info.ProductVersion -cne $display -or $info.FileVersion -cne $numbers.NumericVersion -or $info.FixedFileVersion -cne $numbers.NumericVersion) {
                        throw "Windows product or file version disagrees with the embedded manifest: $image"
                    }
                }
            } finally { $pe.Dispose() }
        } finally { $stream.Dispose() }
    }
    return $data
}
