# Read-only official release evidence. The public release page is also available when the REST API is rate limited.
function Get-PublicationDates {
    $homeUrl = 'https://github.com/canonliuliang/StealthWorkspace'
    $headers = @{ 'User-Agent'='StealthWorkspace-storage'; 'Cache-Control'='no-cache' }
    $dates = [Collections.Generic.Dictionary[string,datetimeoffset]]::new([StringComparer]::Ordinal)
    try {
        for ($page=1; $page -le 100; $page++) {
            $rows = Invoke-RestMethod -Headers $headers -Uri "https://api.github.com/repos/canonliuliang/StealthWorkspace/releases?per_page=100&page=$page" -TimeoutSec 15
            foreach ($row in @($rows)) {
                if ($row.draft -or !$row.published_at) { continue }
                if ($row.tag_name -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]+$') { throw 'Unsupported release tag.' }
                $dates.Add($row.tag_name,[datetimeoffset]$row.published_at)
            }
            if ($rows.Count -lt 100) { return $dates }
        }
        throw 'Incomplete REST pagination.'
    } catch { $dates.Clear() }
    $tagPattern='(?i)href="(?:https://github\.com)?/canonliuliang/StealthWorkspace/releases/tag/([^"?#]+)"'
    for ($page=1; $page -le 100; $page++) {
        $listing = (Invoke-WebRequest -Headers $headers -Uri "$homeUrl/releases?page=$page" -TimeoutSec 15).Content
        if ($listing -notmatch '(?is)<title>Releases[^<]*StealthWorkspace[^<]*</title>') { throw 'Unrecognized GitHub releases index.' }
        $tags = @([regex]::Matches($listing,$tagPattern) | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
        if (!$tags.Count) { return $dates }
        $previousCount = $dates.Count
        foreach ($tag in $tags) {
            if ($dates.ContainsKey($tag)) { continue }
            if ($tag -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]+$') { throw 'Unsupported public release tag.' }
            $html = (Invoke-WebRequest -Headers $headers -Uri "$homeUrl/releases/tag/$tag" -TimeoutSec 15).Content
            $match = [regex]::Match($html,'(?is)released this\s*<relative-time\b[^>]*\bdatetime="([0-9T:.-]+Z)"')
            if (!$match.Success) { throw 'Cannot establish the public release timestamp.' }
            $dates.Add($tag,[datetimeoffset]$match.Groups[1].Value)
        }
        if ($dates.Count -eq $previousCount) { throw 'GitHub release pagination repeated.' }
    }
    throw 'Incomplete public release pagination.'
}

function Get-AvailableRelease([string]$Tag,[datetimeoffset]$PublishedAt) {
    $base = "https://github.com/canonliuliang/StealthWorkspace/releases/download/$Tag"
    try { $response = Invoke-RestMethod -Uri "$base/SHA256SUMS.txt" -TimeoutSec 15 } catch {
        if ([int]$_.Exception.Response.StatusCode -in 404,410) { throw [IO.InvalidDataException]::new('The published release has no recovery manifest.') }; throw
    }
    $text = if ($response -is [byte[]]) { [Text.Encoding]::UTF8.GetString($response) } else { [string]$response }
    $lines = @($text -split '\r?\n' | Where-Object { $_.Trim() })
    $version = $Tag -creplace '^v',''
    $hashes = [ordered]@{}; $sizes = [ordered]@{}
    foreach ($runtime in 'win-arm64','win-x64') {
        $name = "Stealth-$version-$runtime.zip"
        $pattern = '^([a-f0-9]{64})\s+\*?' + [regex]::Escape($name) + '\s*$'
        $rows = @($lines | Where-Object { $_ -match $pattern })
        if ($rows.Count -ne 1 -or $rows[0] -notmatch $pattern) { throw [IO.InvalidDataException]::new('Incomplete public release checksums.') }
        $hashes[$name] = $Matches[1].ToLowerInvariant()
        try { $head = Invoke-WebRequest -Method Head -Uri "$base/$name" -TimeoutSec 15 } catch {
            if ([int]$_.Exception.Response.StatusCode -in 404,410) { throw [IO.InvalidDataException]::new('A published architecture is missing.') }; throw
        }
        $size = [long](@($head.Headers['Content-Length'])[0])
        if ($head.StatusCode -ne 200 -or $size -le 0) { throw 'Public archive is currently unavailable.' }
        $sizes[$name] = $size
    }
    return [pscustomobject]@{tag=$Tag;publishedAt=$PublishedAt.UtcDateTime.ToString('o');assets=$hashes;sizes=$sizes}
}

function Get-StorageReleaseCatalog([string[]]$LocalCanonicalTags) {
    $dates = Get-PublicationDates
    $order = @($dates.GetEnumerator() | Sort-Object Value -Descending)
    if ($order.Count -lt 3) { throw 'Fewer than three official public releases could be established.' }
    $latest = [Collections.Generic.List[object]]::new()
    $records = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($entry in $order) {
        $isLatest = $latest.Count -lt 3
        if (!$isLatest -and $entry.Key -cnotin $LocalCanonicalTags) { continue }
        try { $record = Get-AvailableRelease $entry.Key $entry.Value } catch [IO.InvalidDataException] {
            # Confirmed incomplete releases stay untouched and do not displace complete releases in the retention window.
            continue
        } catch {
            if ($isLatest) { throw }
            continue
        }
        $records.Add($entry.Key,$record)
        if ($isLatest) { $latest.Add($record) }
    }
    if ($latest.Count -lt 3) { throw 'Fewer than three complete public releases could be verified.' }
    return [pscustomobject]@{latest=$latest;records=$records}
}
