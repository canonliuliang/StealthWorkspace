param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$CheckAbout
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $AppDirectory).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw "Choose a new startup report directory: $output" }
$library = Join-Path $root 'StealthWorkspace.dll'
# Older entry points may treat an unknown argument as an ordinary launch.
# The UTF-8 assembly metadata key can be checked without loading or executing the candidate.
if (![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($library)).Contains('StealthWorkspace.PackageStartup.IsolatedLockPage.v1')) {
    throw 'This candidate does not support the isolated lock-page startup check.'
}
$null = [IO.Directory]::CreateDirectory($output)
$report = Join-Path $output 'startup.txt'
$info = [Diagnostics.ProcessStartInfo]::new((Join-Path $root 'StealthWorkspace.exe'))
$info.UseShellExecute = $false
$info.WorkingDirectory = $root
$info.RedirectStandardOutput = $true
$info.Arguments = '--check-startup'
if ($CheckAbout) {
    if (![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($library)).Contains('StealthWorkspace.PackageStartup.About.v1')) {
        throw 'This package does not support the isolated About check.'
    }
    $info.Arguments = '--check-startup-about'
}
$child = [Diagnostics.Process]::Start($info)
try {
    $stdout = $child.StandardOutput.ReadToEndAsync()
    $timedOut = !$child.WaitForExit(45000)
    if ($timedOut) {
        $null = $child.CloseMainWindow()
        if (!$child.WaitForExit(3000)) { $child.Kill(); $child.WaitForExit() }
    }
    if (!$stdout.Wait(3000)) { throw "Startup check did not finish its output: $report" }
    $result = $stdout.GetAwaiter().GetResult()
    [IO.File]::WriteAllText($report, $result)
    if ($timedOut) { throw "Startup check timed out: $report" }
    $lines = $result -split '\r?\n'
    $required = @('lock-page-visible=True','window-closed=True','vault-locked=True','browser-clean=True','temporary-data-removed=True','PACKAGE STARTUP: OK')
    if ($CheckAbout) {
        $identity = Get-Content -Raw -LiteralPath (Join-Path $root 'build-manifest.json') | ConvertFrom-Json
        $required += "about-version=$($identity.displayVersion)"
    }
    if ($child.ExitCode -ne 0 -or @($required | Where-Object { $_ -cnotin $lines }).Count -ne 0) {
        throw "The packaged WinUI lock page did not open and exit cleanly (exit $($child.ExitCode)): $report"
    }
    Write-Output "Verified packaged window: $report"
} finally { $child.Dispose() }
