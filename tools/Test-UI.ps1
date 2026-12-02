param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [ValidateSet('Smoke','Render','Browser','Menu','Resources','Video','VideoPerformance','Motion','ColdTabClose','ColdTabExit','TabGroups','TabGroupsBaseline','Opening','DownloadCompatibility','Privacy','Experience','Folders','About','Soak','Web','Shield','ViewerClose')][string]$Mode = 'Smoke',
    [string]$OutputDirectory,
    [ValidateSet('Dark','Light')][string]$Theme = 'Dark',
    [ValidateRange(480,2000)][int]$Width = 1100,
    [ValidateRange(480,1600)][int]$Height = 740,
    [ValidateRange(1,120)][int]$SoakMinutes = 3,
    [switch]$ReducedMotion,
    [switch]$KeepFixtureData,
    [uri]$Url,
    [switch]$CaptureBookmarkWindow,
    [switch]$CaptureMotionWindow,
    [string]$ShieldBookmarks
)
$ErrorActionPreference = 'Stop'
if ($Mode -eq 'Web' -and (!$Url -or !$Url.IsAbsoluteUri -or $Url.Scheme -notin 'http','https' -or $Url.UserInfo)) {
    throw 'Web requires an absolute HTTP(S) test URL without embedded credentials.'
}
$app = Get-Item -LiteralPath $AppDirectory
$appRoot = if ($app.PSIsContainer) { $app.FullName } else { $app.DirectoryName }
$exe = if ($app.PSIsContainer) { Join-Path $appRoot 'StealthWorkspace.exe' } else { $app.FullName }
if (!(Test-Path -LiteralPath $exe)) { throw 'Application executable is missing.' }
if ($Mode -notin 'Motion','ColdTabClose','ColdTabExit','Shield','ViewerClose','About','Resources','Video','VideoPerformance','TabGroups','TabGroupsBaseline','Opening','Privacy','Web' -and (Get-Process StealthWorkspace -ErrorAction SilentlyContinue)) { throw 'Another Stealth window is active during a foreground-sensitive test.' }
$automaticOutput = !$OutputDirectory
if ($automaticOutput) { $OutputDirectory = Join-Path $PSScriptRoot ('../artifacts/ui-tests/' + $Mode.ToLowerInvariant() + '-' + [Guid]::NewGuid().ToString('N')) }
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory; previous reports are preserved.' }
New-Item -ItemType Directory -Path $output | Out-Null
if ($Mode -eq 'Shield' -and $ShieldBookmarks) {
    $data = New-Item -ItemType Directory -Path (Join-Path $output 'data')
    Copy-Item -LiteralPath $ShieldBookmarks -Destination (Join-Path $data.FullName 'shield-fixture.html')
}
$report = Join-Path $output 'result.txt'
$info = [Diagnostics.ProcessStartInfo]::new($exe)
$info.UseShellExecute = $false
$info.WorkingDirectory = $appRoot
foreach ($argument in @('--ui-smoke',$report,'--data-root',(Join-Path $output 'data'),'--ui-theme',$Theme,'--ui-width',"$Width",'--ui-height',"$Height")) { $info.ArgumentList.Add($argument) }
$marker = 'SMOKE RESULT: OK'
if ($ReducedMotion) { $info.ArgumentList.Add('--ui-reduced-motion') }
switch ($Mode) {
    'Shield' { $info.ArgumentList.Add('--shield-visual-audit'); $marker = 'SHIELD VISUAL AUDIT: OK' }
    'Render' { $info.ArgumentList.Add('--browser-render-audit'); $marker = 'RENDER AUDIT: OK' }
    'Browser' { $info.ArgumentList.Add('--browser-audit'); $marker = 'AUDIT RESULT: OK' }
    { $_ -in 'ColdTabClose','ColdTabExit' } {
        $info.ArgumentList.Add('--workspace-visual-audit')
        $info.ArgumentList.Add('--experience-test')
        $info.ArgumentList.Add($(if ($Mode -eq 'ColdTabExit') { '--hold-close-lock' } else { '--hold-cold-tab' }))
        $marker = 'cold tab: original controller released after shared native history completed'
    }
    'Motion' { $info.ArgumentList.Add('--browser-audit'); $info.ArgumentList.Add('--motion-audit'); $marker = 'workspace motion audit complete' }
    'VideoPerformance' { $info.ArgumentList.Add('--browser-audit'); $info.ArgumentList.Add('--video-performance'); $marker = 'video performance audit complete' }
    'Video' { $info.ArgumentList.Add('--browser-audit'); $info.ArgumentList.Add('--video-download-audit'); $marker = 'video download audit complete' }
    'Resources' { $info.ArgumentList.Add('--browser-audit'); $info.ArgumentList.Add('--resource-audit'); $marker = 'resource audit complete' }
    'Privacy' { $info.ArgumentList.Add('--browser-audit'); $info.ArgumentList.Add('--privacy-audit'); $marker = 'browser privacy audit complete' }
    { $_ -in 'TabGroups','TabGroupsBaseline' } {
        $info.ArgumentList.Add('--browser-audit')
        $info.ArgumentList.Add('--group-performance')
        if ($Mode -eq 'TabGroupsBaseline') { $info.ArgumentList.Add('--eager-group-baseline') }
        $marker = 'tab group performance audit complete'
    }
    'Opening' { $info.ArgumentList.Add('--browser-audit'); $info.ArgumentList.Add('--browser-opening-audit'); $marker = 'browser opening audit complete' }
    'DownloadCompatibility' { $info.ArgumentList.Add('--browser-audit'); $info.ArgumentList.Add('--download-compatibility'); $marker = 'download audit complete' }
    'ViewerClose' {
        foreach ($argument in @('--ui-interactive','--ui-fixture','--resource-fixture','--image-close-fixture')) { $info.ArgumentList.Add($argument) }
        $marker = 'MANUAL SESSION: completed'
    }
    'Menu' { $info.ArgumentList.Add('--browser-audit'); $info.ArgumentList.Add('--menu-actions-only'); $marker = 'menu actions audit complete' }
    'Experience' { $info.ArgumentList.Add('--experience-test'); $marker = 'EXPERIENCE RESULT: OK' }
    'Folders' { $info.ArgumentList.Add('--experience-test'); $info.ArgumentList.Add('--media-folder-audit'); $marker = 'EXPERIENCE RESULT: OK' }
    'About' { $info.ArgumentList.Add('--experience-test'); $info.ArgumentList.Add('--about-audit'); $marker = 'about audit complete' }
    'Soak' { $info.ArgumentList.Add('--browser-soak-minutes'); $info.ArgumentList.Add("$SoakMinutes"); $marker = 'SOAK RESULT: OK' }
    'Web' { $info.ArgumentList.Add('--browser-probe-url'); $info.ArgumentList.Add($Url.AbsoluteUri); $marker = 'NETWORK PROBE: completed' }
}
if ($CaptureMotionWindow) {
    if ($Mode -ne 'Motion') { throw 'Capturing the motion window requires the Motion test.' }
    $winapp = Get-Command winapp -CommandType Application -ErrorAction Stop
    $info.EnvironmentVariables['STEALTH_TEST_CAPTURE_MOTION_WINDOW'] = '1'
    $captureStem = 'motion-window'
}
if ($CaptureBookmarkWindow) {
    $captureStem = 'bookmark-window'
    if ($Mode -ne 'Shield' -or $ShieldBookmarks) { throw 'Capturing the reading window requires the interactive Shield bookmark test.' }
    $winapp = Get-Command winapp -CommandType Application -ErrorAction Stop
    $info.EnvironmentVariables['STEALTH_TEST_CAPTURE_BOOKMARK_WINDOW'] = '1'
}
$process = [Diagnostics.Process]::Start($info)
$timeout = if ($Mode -eq 'Soak') { ($SoakMinutes + 2) * 60 } else { 240 }
Write-Output "Running $Mode in isolated test data; PID=$($process.Id)"
$deadline = [datetime]::UtcNow.AddSeconds($timeout)
$lastActivated = ''
$viewerCloseSent = $false
while (!$process.WaitForExit(200) -and [datetime]::UtcNow -lt $deadline) {
    if ($Mode -eq 'ViewerClose' -and !$viewerCloseSent -and (Test-Path -LiteralPath $report) -and
        (Select-String -LiteralPath $report -SimpleMatch 'viewer close fixture ready:' -Quiet)) {
        $process.Refresh()
        if ($process.MainWindowHandle -ne 0) { $viewerCloseSent = $process.CloseMainWindow() }
    }
    if ($captureStem -and (Test-Path -LiteralPath (Join-Path $output "$captureStem.request"))) {
        $process.Refresh()
        if ($process.MainWindowHandle -eq 0 -or $process.MainWindowTitle -notlike '*测试窗口*') { continue }
        $screenshot = Join-Path $output "$captureStem.png"
        & $winapp.Source ui screenshot -w $process.MainWindowHandle.ToInt64() -o $screenshot
        if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $screenshot)) { throw "The native test window could not be captured ($captureStem)." }
        New-Item -ItemType File -Path (Join-Path $output "$captureStem.ready") | Out-Null
        $captureStem = $null
    }
    if ($Mode -notin 'Browser','DownloadCompatibility','Privacy','Menu','Render','Web' -or !(Test-Path -LiteralPath $report)) { continue }
    $lastLine = Get-Content -LiteralPath $report -Tail 1
    if (!$lastLine -or $lastLine -eq $lastActivated -or
        $lastLine -notmatch '(waiting for (real foreground|test-window) activation|awaiting foreground)') { continue }
    $process.Refresh()
    if ($process.HasExited -or $process.MainWindowTitle -notlike '*测试窗口*' -or $process.MainWindowHandle -eq 0) { continue }
    if (& (Join-Path $PSScriptRoot 'Set-UiTestForeground.ps1') -TestProcess $process) { $lastActivated = $lastLine }
}
if (!$process.HasExited) {
    $null = $process.CloseMainWindow()
    if (!$process.WaitForExit(5000)) { $process.Kill() }
    throw "UI test exceeded $timeout seconds. Evidence: $output"
}
if (!(Test-Path -LiteralPath $report)) { throw "No UI report; exit code $($process.ExitCode)." }
$result = Get-Content -LiteralPath $report -Raw
$result = $result.Replace('closing: browser profiles removed=', 'closing: browser session cleanup completed=')
$requiredCleanup = @('closing: vault locked=True', 'closing: browser controls released', 'closing: browser session cleanup completed=True')
if ($Mode -eq 'ViewerClose') { $requiredCleanup += 'closing: viewer streams and image surfaces released', 'viewer close fixture: late navigation rejected=True' }
$missingCleanup = @($requiredCleanup | Where-Object { !$result.Contains($_) })
$cleanupFailed = $result -match 'closing:[^\r\n]*(?:locked=False|removed=False|completed=False|failed|failure|超时|失败)'
if ($process.ExitCode -ne 0 -or !$result.Contains($marker) -or
    $result -match 'ui-smoke failed:|UnhandledException|UNHANDLED' -or $cleanupFailed -or $missingCleanup.Count -ne 0) {
    throw "UI test failed. Inspect $report"
}
Write-Output "$marker — $report"
if ($Mode -eq 'Web') {
    $lines = Get-Content -LiteralPath $report
    $sample = $lines | Where-Object { $_ -match ' probe: "\{' } | Select-Object -Last 1
    if (!$sample -or $result -notmatch 'success=True; HTTP=2\d\d;') { throw "No successful website navigation. Inspect $report" }
    $outer = $sample.Substring($sample.IndexOf(' probe: ') + 8) | ConvertFrom-Json
    $metrics = $outer | ConvertFrom-Json
    if ($metrics.ready -ne 'complete' -or !$metrics.navigation -or $metrics.origin -notmatch '^https?://') { throw "Document did not finish loading. Inspect $report" }
    $metrics | ConvertTo-Json -Depth 4 | Set-Content -Encoding utf8 -LiteralPath (Join-Path $output 'navigation.json')
    Write-Output "Page loaded: $($metrics.origin), resources=$($metrics.resources)"
}
if ($automaticOutput -and !$KeepFixtureData) {
    $dataPath = Join-Path $output 'data'
    if (Test-Path -LiteralPath $dataPath) {
        $fixture = (Resolve-Path -LiteralPath $dataPath).Path
        $testRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts/ui-tests'))
        if ([IO.Path]::GetDirectoryName($fixture) -ne $output -or [IO.Path]::GetDirectoryName($output) -ne $testRoot -or
            [IO.Path]::GetFileName($output) -notmatch '^[a-z]+-[0-9a-f]{32}$' -or [IO.Path]::GetFileName($fixture) -cne 'data') { throw 'Retained unexpected test directory.' }
        for ($ancestor = $fixture; $ancestor -and $ancestor -ne (Split-Path $PSScriptRoot -Parent); $ancestor = [IO.Path]::GetDirectoryName($ancestor)) {
            if ((Get-Item -LiteralPath $ancestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Retained redirected test output.' }
        }
        if (Get-ChildItem -LiteralPath $fixture -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1) { throw 'Retained a test directory containing a reparse point.' }
        Remove-Item -LiteralPath $fixture -Recurse -Force
    }
}
