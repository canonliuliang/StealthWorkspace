# Read only the current release section. Preserve all historical text and line endings.
function Get-ReleaseChangelog([string]$Root, $Source) {
    $path = Join-Path $Root 'CHANGELOG.md'
    if (![IO.File]::Exists($path)) {
        if ($Source.releaseStatus -ceq 'published') { throw 'Published builds require their CHANGELOG.md release section.' }
        return $null
    }
    return Format-ReleaseChangelog ([IO.File]::ReadAllText($path)) $Source
}

function Format-ReleaseChangelog([string]$Text, $Source) {
    if ($Source.releaseStatus -cne 'published') { return $Text }
    $version = [regex]::Escape($Source.productVersion)
    $headings = [regex]::Matches($text, "(?m)^##[ \t]+$version(?=[ \t\r\n]|$)[^\r\n]*")
    if ($headings.Count -ne 1) { throw 'Published builds require one matching CHANGELOG.md release section.' }
    $start = $headings[0].Index + $headings[0].Length
    $next = [regex]::Match($text.Substring($start), '(?m)^#{1,2}[ \t]+')
    $section = if ($next.Success) { $text.Substring($start, $next.Index) } else { $text.Substring($start) }
    $pattern = "(?m)^<!--[ \t]*release-status:$version[ \t]*-->[ \t]*\r?\n(?<status>[^\r\n]+)"
    $markers = [regex]::Matches($section, $pattern)
    if ($markers.Count -ne 1) { throw 'Published builds require one status marker followed by a status line in the release section.' }
    $status = $markers[0].Groups['status']
    if ($status.Value -cne '未公开发布。' -and !$status.Value.StartsWith('已公开发布 · ', [StringComparison]::Ordinal)) {
        throw 'Cannot replace an unrecognized changelog release status.'
    }
    $latest = $Source.latestPublicRelease
    $line = "已公开发布 · $($latest.publishedAtUtc) · GitHub $($latest.tag)"
    $offset = $start + $status.Index
    return $text.Substring(0, $offset) + $line + $text.Substring($offset + $status.Length)
}
