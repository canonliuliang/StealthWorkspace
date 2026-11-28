# Measure self-contained desktop packages without attaching a debugger or accessibility client.
#requires -Version 5.1
param(
    [Parameter(Mandatory)][string]$BaselineDirectory,
    [Parameter(Mandatory)][string]$CandidateDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(5,100)][int]$Pairs = 20,
    [ValidateRange(0,100)][double]$MedianTolerancePercent = 5,
    [ValidateRange(0,100)][double]$TailTolerancePercent = 10,
    [ValidateRange(0,100)][double]$MemoryTolerancePercent = 5,
    [switch]$Competition
)
$ErrorActionPreference = 'Stop'
$pollMs = 15
if ($Competition) {
    if ($Pairs -lt 20) { throw 'Competition measurements need at least 20 pairs to report the slowest 5 percent.' }
    $pollMs = 5
    $MedianTolerancePercent = [Math]::Min($MedianTolerancePercent,3)
    $TailTolerancePercent = [Math]::Min($TailTolerancePercent,6)
    $MemoryTolerancePercent = [Math]::Min($MemoryTolerancePercent,3)
}
if (!('StealthBench.SystemTimes' -as [type])) {
    Add-Type -Namespace StealthBench -Name SystemTimes -MemberDefinition @"
[System.Runtime.InteropServices.DllImport("kernel32.dll")]
public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
"@
}
function Read-CpuTimes {
    [long]$idle = 0; [long]$kernel = 0; [long]$user = 0
    if (![StealthBench.SystemTimes]::GetSystemTimes([ref]$idle,[ref]$kernel,[ref]$user)) { throw 'CPU timing unavailable.' }
    [pscustomobject]@{ Total=($kernel+$user); Idle=$idle }
}
function Read-Package([string]$directory) {
    $root = (Resolve-Path -LiteralPath $directory).Path
    $manifest = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $root 'build-manifest.json') | ConvertFrom-Json
    $dll = Join-Path $root 'StealthWorkspace.dll'
    if ($manifest.configuration -ne 'Release' -or $manifest.sourceState -ne 'clean' -or
        ![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($dll)).Contains('StealthWorkspace.PackageStartup.IsolatedLockPage.v1')) {
        throw "A clean release with isolated startup verification is required: $root"
    }
    [pscustomobject]@{ Path=$root; Manifest=$manifest; DllSha256=(Get-FileHash -LiteralPath $dll).Hash }
}
$packages = @{ Baseline=(Read-Package $BaselineDirectory); Candidate=(Read-Package $CandidateDirectory) }
if ($packages.Baseline.Manifest.runtimeIdentifier -cne $packages.Candidate.Manifest.runtimeIdentifier) { throw 'Architecture mismatch.' }
$root = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $root) { throw 'Choose a new report directory.' }
$null = New-Item -Path $root -ItemType Directory
function Measure-Startup([string]$build, [int]$pair) {
    $folder = $packages[$build].Path
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = Join-Path $folder 'StealthWorkspace.exe'
    $info.WorkingDirectory = $folder
    $info.Arguments = '--check-startup'
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $cpuStart = Read-CpuTimes
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($info)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $ready = $null
        $workingSet = 0L
        while (!$process.HasExited -and $clock.Elapsed.TotalSeconds -lt 45) {
            $process.Refresh()
            if ($process.HasExited) { break }
            $workingSet = [Math]::Max($workingSet, $process.PeakWorkingSet64)
            if ($null -eq $ready -and $process.MainWindowHandle -ne 0) {
                $ready = [Math]::Round($clock.Elapsed.TotalMilliseconds,1)
            }
            $null = $process.WaitForExit($pollMs)
        }
        if (!$process.HasExited) { $null = $process.CloseMainWindow(); if (!$process.WaitForExit(5000)) { $process.Kill() }; throw 'Isolated startup timed out.' }
        $log = $output.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $root "$pair-$build.txt"),$log)
        if ($null -eq $ready -or $process.ExitCode -ne 0 -or $log -notmatch '(?m)^PACKAGE STARTUP: OK\s*$') {
            throw "Missing visible window or unsuccessful startup verification for $pair-$build. See $root"
        }
        $cpuEnd = Read-CpuTimes
        $total = $cpuEnd.Total - $cpuStart.Total
        $load = if ($total -gt 0) { [math]::Round(100 * (1 - ($cpuEnd.Idle - $cpuStart.Idle)/$total), 1) }
        $loaded = if ($log -match '(?m)^lock-page-loaded-ms=([\d.]+)\s*$') {
            [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture)
        }
        [pscustomobject]@{ Pair=$pair; Build=$build; Warmup=($pair -eq 0); LockPageLoadedMs=$loaded; WindowVisibleMs=$ready;
            SystemCpuPercent=$load; PeakWorkingSetMiB=[Math]::Round($workingSet / 1MB,2) }
    } finally { $process.Dispose() }
}
# Keep the preceding compiler and UI suite out of the start of the experiment.
# Use a fixed settling period for both packages; never trim or replace a sample.
$beforeWarmup = @()
if ($Competition) {
    $previous = Read-CpuTimes
    $beforeWarmup = @(foreach ($interval in 1..5) {
        Start-Sleep -Seconds 3
        $now = Read-CpuTimes
        $elapsed = $now.Total - $previous.Total
        if ($elapsed -le 0) { throw 'Unable to record pre-run system activity.' }
        [pscustomobject]@{ Interval=$interval; Seconds=3; SystemCpuPercent=[math]::Round(100 * (1 - ($now.Idle - $previous.Idle) / $elapsed), 1) }
        $previous = $now
    })
    $beforeWarmup | Export-Csv -LiteralPath (Join-Path $root 'before-warmup.csv') -NoTypeInformation
}
$rows = foreach ($pair in 0..$Pairs) {
    $order = if ($pair % 2) { 'Candidate','Baseline' } else { 'Baseline','Candidate' }
    foreach ($build in $order) {
        $sample = Measure-Startup $build $pair
        $sample | Export-Csv -LiteralPath (Join-Path $root 'samples.csv') -Append -NoTypeInformation
        $sample
    }
}
function Quantile($values,[double]$p) {
    $sorted = @($values | Sort-Object)
    $index = ($sorted.Count - 1) * $p
    $low = [int][math]::Floor($index)
    $high = [int][math]::Ceiling($index)
    [math]::Round($sorted[$low] + ($sorted[$high] - $sorted[$low]) * ($index - $low),2)
}
$reference = @($rows | Where-Object { !$_.Warmup -and $_.Build -eq 'Baseline' })
$trial = @($rows | Where-Object { !$_.Warmup -and $_.Build -eq 'Candidate' })
$specs = @(
    @{Metric='WindowVisibleP50Ms';Field='WindowVisibleMs';Quantile=.50;Tolerance=$MedianTolerancePercent}
    @{Metric='WindowVisibleP95Ms';Field='WindowVisibleMs';Quantile=.95;Tolerance=$TailTolerancePercent}
    @{Metric='PeakWorkingSetP50MiB';Field='PeakWorkingSetMiB';Quantile=.50;Tolerance=$MemoryTolerancePercent}
)
$loadedStats = foreach ($build in 'Baseline','Candidate') {
    $values = @($rows | Where-Object { !$_.Warmup -and $_.Build -eq $build -and $null -ne $_.LockPageLoadedMs } |
        ForEach-Object { $_.LockPageLoadedMs })
    if ($values.Count -eq $Pairs) {
        [pscustomobject]@{ Build=$build; P50Ms=(Quantile $values .50); P95Ms=(Quantile $values .95) }
    } elseif ($values.Count -gt 0) { throw "Incomplete lock-page timing records for $build." }
}
if (@($loadedStats | Where-Object { $_ }).Count -eq 2) {
    $specs += @{Metric='LockPageLoadedP50Ms';Field='LockPageLoadedMs';Quantile=.50;Tolerance=$MedianTolerancePercent}
    $specs += @{Metric='LockPageLoadedP95Ms';Field='LockPageLoadedMs';Quantile=.95;Tolerance=$TailTolerancePercent}
}
if ($Competition) {
    if (@($loadedStats | Where-Object { $_ }).Count -ne 2) { throw 'Competition comparison requires a lock-page timing from both packages for every pair.' }
    $specs += @{Metric='PeakWorkingSetP95MiB';Field='PeakWorkingSetMiB';Quantile=.95;Tolerance=$MemoryTolerancePercent}
}
$metrics = foreach ($spec in $specs) {
    $field = $spec.Field
    $old = Quantile ($reference | ForEach-Object { $_.$field }) $spec.Quantile
    $new = Quantile ($trial | ForEach-Object { $_.$field }) $spec.Quantile
    $delta = 100 * ($new / $old - 1)
    [pscustomobject]@{ Metric=$spec.Metric; Baseline=$old; Candidate=$new; ChangePercent=[math]::Round($delta,2);
        BudgetPercent=$spec.Tolerance; Passed=($delta -le $spec.Tolerance) }
}
$passed = !(@($metrics | Where-Object { !$_.Passed }).Count)
$os = Get-CimInstance Win32_OperatingSystem
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$machine = Get-CimInstance Win32_ComputerSystem
[ordered]@{ Passed=$passed; Pairs=$Pairs; FinishedUtc=[DateTime]::UtcNow.ToString('o');
    Competition=[bool]$Competition; WindowPollingMs=$pollMs; BeforeWarmup=$beforeWarmup;
    Scope='New process and empty synthetic vault, warm filesystem. Start to first observed main window. The package independently confirms a loaded visible lock page and clean shutdown. Peak app-process working set sampled through shutdown.';
    OS=$os.Caption; OSBuild=$os.BuildNumber; CPU=$cpu.Name; Model=$machine.Model; LogicalProcessors=$machine.NumberOfLogicalProcessors; MemoryBytes=$machine.TotalPhysicalMemory;
    Baseline=$packages.Baseline; Candidate=$packages.Candidate; LockPageLoaded=$loadedStats; Metrics=$metrics } |
    ConvertTo-Json -Depth 10 | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $root 'results.json')
$metrics | Format-Table -AutoSize
if (!$passed) { throw "Release performance budget exceeded. Inspect $root/results.json and samples.csv." }
