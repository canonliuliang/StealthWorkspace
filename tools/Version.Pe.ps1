# Parse Win32 RT_VERSION directly. Unix FileVersionInfo only reads managed
# assembly metadata and cannot establish the native Windows apphost identity.
function Read-PeEmbeddedBytes($Pe, $Metadata, [string]$Name, [int]$MaxLength) {
    $entries = @($Metadata.ManifestResources | ForEach-Object { $Metadata.GetManifestResource($_) } |
        Where-Object { $Metadata.GetString($_.Name) -ceq $Name -and $_.Implementation.IsNil })
    if ($entries.Count -ne 1) { throw "Missing or duplicate embedded resource: $Name" }
    $directory = $Pe.PEHeaders.CorHeader.ResourcesDirectory
    $section = $Pe.GetSectionData($directory.RelativeVirtualAddress)
    $offset = [int]$entries[0].Offset
    if ($offset -lt 0 -or [long]$offset + 4 -gt $directory.Size) { throw "Invalid embedded resource offset: $Name" }
    [byte[]]$prefix = $section.GetContent($offset,4)
    $length = [BitConverter]::ToInt32($prefix,0)
    if ($length -lt 1 -or $length -gt $MaxLength -or [long]$offset + 4 + $length -gt $directory.Size) { throw "Invalid embedded resource length: $Name" }
    return ,([byte[]]$section.GetContent($offset + 4, $length))
}

function Get-PeDirectoryEntries([byte[]]$Data, [int]$Offset) {
    if ($Offset -lt 0 -or $Offset + 16 -gt $Data.Length) { throw 'Invalid PE resource directory.' }
    $count = [BitConverter]::ToUInt16($Data, $Offset + 12) + [int][BitConverter]::ToUInt16($Data, $Offset + 14)
    if ($count -gt 4096 -or $Offset + 16 + 8 * $count -gt $Data.Length) { throw 'Invalid PE resource directory entries.' }
    for ($i = 0; $i -lt $count; $i++) {
        $at = $Offset + 16 + 8 * $i
        $id = [BitConverter]::ToUInt32($Data, $at)
        $pointer = [BitConverter]::ToUInt32($Data, $at + 4)
        [pscustomobject]@{ Id=$id; Directory=($pointer -ge 2147483648); Offset=[int]($pointer -band 2147483647) }
    }
}

function Get-VersionBlock([byte[]]$Data, [int]$Start, [int]$Limit) {
    if ($Start -lt 0 -or $Start + 6 -gt $Limit -or $Limit -gt $Data.Length) { throw 'Invalid Windows version block.' }
    $end = $Start + [BitConverter]::ToUInt16($Data, $Start)
    if ($end -lt $Start + 8 -or $end -gt $Limit) { throw 'Invalid Windows version block length.' }
    $chars = $Start + 6
    while ($chars + 2 -le $end -and [BitConverter]::ToUInt16($Data, $chars) -ne 0) { $chars += 2 }
    if ($chars + 2 -gt $end) { throw 'Unterminated Windows version resource name.' }
    $key = [Text.Encoding]::Unicode.GetString($Data, $Start + 6, $chars - $Start - 6)
    $value = ($chars + 5) -band -4
    $bytes = [int][BitConverter]::ToUInt16($Data, $Start + 2)
    if ([BitConverter]::ToUInt16($Data, $Start + 4) -eq 1) { $bytes *= 2 }
    if ($bytes -gt 0 -and $value + $bytes -gt $end) { throw 'Invalid Windows version value length.' }
    [pscustomobject]@{ Key=$key; Value=$value; Bytes=$bytes; Children=(($value + $bytes + 3) -band -4); End=$end }
}

function Get-VersionChildren([byte[]]$Data, $Parent) {
    $pos = $Parent.Children
    while ($pos -lt $Parent.End) {
        $child = Get-VersionBlock $Data $pos $Parent.End
        $child
        $pos = ($child.End + 3) -band -4
    }
}

function Read-PeWindowsVersion($Pe) {
    $directory = $Pe.PEHeaders.PEHeader.ResourceTableDirectory
    if ($directory.Size -lt 16 -or $directory.Size -gt 8388608) { throw 'Missing or invalid native PE resource table.' }
    [byte[]]$table = $Pe.GetSectionData($directory.RelativeVirtualAddress).GetContent(0, $directory.Size)
    $type = @(Get-PeDirectoryEntries $table 0 | Where-Object { $_.Id -eq 16 -and $_.Directory })
    if ($type.Count -ne 1) { throw 'Missing or ambiguous Windows version resource.' }
    $seen = 0
    foreach ($name in (Get-PeDirectoryEntries $table $type[0].Offset)) {
        if (!$name.Directory) { throw 'Invalid Windows version name directory.' }
        foreach ($lang in (Get-PeDirectoryEntries $table $name.Offset)) {
            $at = $lang.Offset
            if ($lang.Directory -or $at + 16 -gt $table.Length) { throw 'Invalid Windows version data entry.' }
            $rva = [BitConverter]::ToInt32($table, $at)
            $size = [BitConverter]::ToInt32($table, $at + 4)
            if ($rva -lt 0 -or $size -lt 16 -or $size -gt 65535) { throw 'Invalid Windows version data size.' }
            [byte[]]$data = $Pe.GetSectionData($rva).GetContent(0, $size)
            $root = Get-VersionBlock $data 0 $data.Length
            if ($root.Key -cne 'VS_VERSION_INFO' -or $root.Bytes -ne 52 -or [BitConverter]::ToUInt32($data,$root.Value) -ne 4277077181) {
                throw 'Invalid Windows fixed file information.'
            }
            $high = [BitConverter]::ToUInt32($data, $root.Value + 8)
            $low = [BitConverter]::ToUInt32($data, $root.Value + 12)
            $fixed = '{0}.{1}.{2}.{3}' -f ($high -shr 16), ($high -band 65535), ($low -shr 16), ($low -band 65535)
            foreach ($info in (Get-VersionChildren $data $root | Where-Object Key -CEQ StringFileInfo)) {
                foreach ($translation in (Get-VersionChildren $data $info)) {
                    $values = @{}
                    foreach ($field in (Get-VersionChildren $data $translation)) {
                        if ($field.Key -cnotin 'ProductVersion','FileVersion') { continue }
                        if ($values.ContainsKey($field.Key) -or $field.Bytes -lt 2 -or ($field.Bytes % 2)) { throw 'Invalid Windows version string.' }
                        $values[$field.Key] = [Text.Encoding]::Unicode.GetString($data,$field.Value,$field.Bytes).TrimEnd([char]0)
                    }
                    if (!$values.ProductVersion -or !$values.FileVersion) { throw 'Windows product or file version is missing.' }
                    [pscustomobject]@{ ProductVersion=$values.ProductVersion; FileVersion=$values.FileVersion; FixedFileVersion=$fixed }
                    $seen++
                }
            }
        }
    }
    if (!$seen) { throw 'Missing Windows version strings.' }
}
