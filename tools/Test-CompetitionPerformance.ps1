# Run the address-input and native startup comparisons consecutively on the same machine.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaselineRoot,
    [Parameter(Mandatory)][string]$BaselineDirectory,
    [Parameter(Mandatory)][string]$CandidateDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(20,100)][int]$Pairs = 30
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $root) { throw 'Use a new output directory to preserve previous samples.' }
$source = Split-Path $PSScriptRoot -Parent
foreach ($item in @(@{Source=$BaselineRoot; Package=$BaselineDirectory}, @{Source=$source; Package=$CandidateDirectory})) {
    $manifest = Get-Content (Join-Path $item.Package 'build-manifest.json') -Raw -Encoding utf8 | ConvertFrom-Json
    $head = git -C $item.Source rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $head -cne $manifest.commit -or $manifest.sourceState -ne 'clean') {
        throw "Source and built package refer to different commits at $($item.Source)."
    }
    $changes = git -C $item.Source status --porcelain -- Services/BrowserAddress.cs Services/BrowserAddressSuggestions.cs Services/BookmarkFilter.cs Services/SettingsService.cs Models/BrowserAddressSuggestion.cs
    if ($LASTEXITCODE -ne 0 -or $changes) { throw 'The measured address algorithms must match the built package.' }
}
$null = New-Item -ItemType Directory -Path $root
$failures = @()
try {
    & "$PSScriptRoot/Test-BrowserPerformance.ps1" -BaselineRoot $BaselineRoot -Competition -OutputDirectory (Join-Path $root 'address')
} catch { $failures += "Address: $($_.Exception.Message)" }
try {
    & "$PSScriptRoot/Test-ReleasePerformance.ps1" -BaselineDirectory $BaselineDirectory -CandidateDirectory $CandidateDirectory `
        -Pairs $Pairs -Competition -OutputDirectory (Join-Path $root 'startup')
} catch { $failures += "Startup: $($_.Exception.Message)" }
[pscustomobject]@{ Passed=($failures.Count -eq 0); Failures=$failures; Pairs=$Pairs; FinishedUtc=[DateTime]::UtcNow.ToString('o') } |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $root 'summary.json') -Encoding utf8
if ($failures.Count) { throw ($failures -join [Environment]::NewLine) }
