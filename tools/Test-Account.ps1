#requires -Version 7.2
# Runs against a new, loopback-only Worker with synthetic mail, D1 and R2.
# No external messages, existing profiles or desktop sign-in sessions are used.
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$VerifyHuman
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath (Join-Path $AppDirectory 'StealthWorkspace.exe')).Path
$dir = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $dir) { throw 'Choose a new test directory.' }
$null = Get-Command winapp -ErrorAction Stop
$node = [Diagnostics.ProcessStartInfo]::new((Get-Command node -ErrorAction Stop).Source)
$node.UseShellExecute = $false
$node.CreateNoWindow = $true
$null = New-Item -ItemType Directory -Path $dir
$mail = Join-Path $dir 'synthetic'
$node.ArgumentList.Add((Resolve-Path (Join-Path $PSScriptRoot '../cloud-sync-worker/loopback.mjs')).Path)
$node.ArgumentList.Add($mail)
if ($VerifyHuman) {
    $node.ArgumentList.Add('--verification')
    $node.ArgumentList.Add('--expire-first-check')
}
$report = Join-Path $dir 'account-results.txt'
$script:client = $null
$password = 'Fixture-SmokeTest#123'

function Start-TestClient([string]$Step, [string]$Machine, [switch]$Welcome, [switch]$Locked) {
    if ($script:client) { throw 'Previous test client was not closed.' }
    $script:result = Join-Path $dir "$Step.txt"
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.WorkingDirectory = Split-Path $exe
    $start.UseShellExecute = $false
    $theme = if ($Machine -eq 'a') {'Dark'} else {'Light'}
    $width = if ($Machine -eq 'a') {'548'} else {'960'}
    foreach ($argument in @('--ui-smoke',$script:result,'--data-root',(Join-Path $dir $Machine),
            '--ui-interactive','--ui-width',$width,'--ui-height','760','--ui-theme',$theme)) {
        $start.ArgumentList.Add($argument)
    }
    if (!$Locked) { $start.ArgumentList.Add('--ui-fixture') }
    if ($Welcome) { $start.ArgumentList.Add('--account-welcome') }
    $script:client = [Diagnostics.Process]::Start($start)
    $expected = if ($Locked) { 'UI ready: page=LockPage' } else { 'interactive fixture ready' }
    $limit = (Get-Date).AddSeconds(46)
    while (!(Test-Path -LiteralPath $script:result) -or
        !(Select-String -LiteralPath $script:result -SimpleMatch $expected -Quiet)) {
        if ($script:client.HasExited -or (Get-Date) -gt $limit) { throw "Client $Step did not initialize." }
        Start-Sleep -Milliseconds 150
    }
    Start-Sleep -Milliseconds 700
}

function Close-TestClient([switch]$AfterSwitch) {
    if (!$script:client) { return }
    if (!$script:client.HasExited -and !$AfterSwitch) { $null = $script:client.CloseMainWindow() }
    if (!$script:client.WaitForExit(20000)) { throw 'The isolated window did not close.' }
    $script:client.Dispose()
    $script:client = $null
    $content = Get-Content -LiteralPath $script:result -Raw
    if ($content -notmatch 'MANUAL SESSION: completed' -or $content -notmatch 'vault locked=True') {
        throw 'The application did not complete its normal locking and shutdown sequence.'
    }
}

function Invoke-TestControl([string]$Selector,[int]$Delay=450) {
    $reply = winapp ui invoke $Selector -a $script:client.Id --json
    if ($LASTEXITCODE) { throw "Unable to invoke $Selector. $reply" }
    Start-Sleep -Milliseconds $Delay
}

function Set-TestValue([string]$Selector,[string]$Value) {
    $null = winapp ui set-value $Selector $Value -a $script:client.Id --json
    if ($LASTEXITCODE) { throw "Unable to set $Selector." }
    Start-Sleep -Milliseconds 120
}

function Assert-TestControl([string]$Pattern,[string]$Description,[switch]$IncludeText) {
    $limit = (Get-Date).AddSeconds(18)
    $filter = @()
    if (!$IncludeText) { $filter += '--interactive' }
    do {
        $tree = winapp ui inspect -a $script:client.Id @filter --hide-offscreen --depth 18 | Out-String
        if (!$LASTEXITCODE -and $tree -match $Pattern) {
            Add-Content -LiteralPath $report -Value "PASS  $Description"
            return
        }
        Start-Sleep -Milliseconds 250
    } until ((Get-Date) -gt $limit -or $script:client.HasExited)
    throw "Missing control during $Description."
}

function Save-TestCapture([string]$Label) {
    $script:client.Refresh()
    $handle = $script:client.MainWindowHandle.ToInt64()
    $null = winapp ui screenshot -w "$handle" -o (Join-Path $dir "$Label.png") --json
    if ($LASTEXITCODE) { throw "Unable to capture $Label." }
}

function Submit-SyntheticEmail([string]$Label) {
    Assert-TestControl 'AccountEmail' 'Email entry is available'
    if ($Label -eq 'first') {
        Save-TestCapture 'sign-in'
        Invoke-TestControl 'LegacySignIn'
        Assert-TestControl 'AccountSubmit.*使用旧账号继续' 'Legacy sign in is selectable before sending any email'
        Save-TestCapture 'legacy'
        Invoke-TestControl 'LegacySignIn'
        Assert-TestControl 'AccountSubmit.*发送验证码' 'Email login is selectable again'
    }
    Invoke-TestControl 'ServerSettings'
    Set-TestValue 'AccountServer' $endpoint
    Set-TestValue 'AccountEmail' 'test@example.invalid'
    $used = @(Get-ChildItem -LiteralPath $mail -File | ForEach-Object Name)
    if ($VerifyHuman -and $Label -eq 'first') {
        Invoke-TestControl 'AccountSubmit'
        Assert-TestControl '安全验证已过期或未通过' 'Expired challenge returns to email without a silent fallback' -IncludeText
        if (@(Get-ChildItem -LiteralPath $mail -File -Filter '*.txt' | Where-Object Name -NotIn $used).Count) {
            throw 'An expired verification sent mail.'
        }
        Save-TestCapture 'retry-challenge'
    }
    $testLock = $null
    $blockCleanup = $VerifyHuman -and $Label -eq 'second'
    if ($blockCleanup) { [IO.File]::WriteAllText((Join-Path $mail 'pause-check'),'ready') }
    try {
        Invoke-TestControl 'AccountSubmit' 0
        if ($blockCleanup) {
            $root = Join-Path $dir 'b/BrowserSessions'
            $deadline = (Get-Date).AddSeconds(12)
            do {
                $profiles = @(Get-ChildItem -LiteralPath $root -Force -Directory -Filter 'Stealth_WebProfile_*' -ErrorAction SilentlyContinue)
                if ($profiles.Count -eq 1) { break }
                Start-Sleep -Milliseconds 50
            } while ((Get-Date) -lt $deadline)
            if ($profiles.Count -ne 1 -or $profiles[0].Name -notmatch '^Stealth_WebProfile_[a-f0-9]{32}$' -or
                $profiles[0].Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
                $profiles[0].Parent.FullName -ine $root) { throw 'Missing isolated challenge directory' }
            $probe = Join-Path $profiles[0].FullName 'synthetic-open-handle'
            $testLock = [IO.File]::Open($probe,'CreateNew','ReadWrite','None')
            [IO.File]::WriteAllText((Join-Path $mail 'resume-check'),'ready')
        }
        Assert-TestControl 'AccountCode' 'Code step uses isolated mail transport'
        if ($blockCleanup) {
            # Exceed the normal 20 x 250 ms retry period. Shutdown must retry.
            Start-Sleep -Milliseconds 5600
            if (!(Test-Path -LiteralPath $probe)) { throw 'Cleanup probe was not held.' }
        }
    } finally {
        if ($testLock) { $testLock.Dispose() }
    }
    if ($VerifyHuman) {
        Add-Content -LiteralPath $report -Value "PASS  $Label sent after a one-use challenge in an isolated WebView"
    }
    Save-TestCapture "$Label-code"
    $files = @(Get-ChildItem -LiteralPath $mail -File -Filter '*.txt' | Where-Object Name -NotIn $used)
    if ($files.Count -ne 1) { throw 'Expected one synthetic message.' }
    $code = [IO.File]::ReadAllText($files[0].FullName).Trim()
    if ($code -notmatch '^\d{6}$') { throw 'Invalid test code.' }
    Set-TestValue 'AccountCode' $code
    Start-Sleep -Milliseconds 750
}

$worker = [Diagnostics.Process]::Start($node)
try {
    $url = Join-Path $mail 'url.txt'
    for ($i=0; $i -lt 100 -and !(Test-Path -LiteralPath $url); $i++) {
        if ($worker.HasExited) { throw 'Local Worker stopped before startup.' }
        Start-Sleep -Milliseconds 100
    }
    $endpoint = (Get-Content -LiteralPath $url -Raw).Trim()
    if ($endpoint -notmatch '^http://127\.0\.0\.1:\d+$') { throw 'Local fixture required.' }

    Start-TestClient 'first' 'a' -Welcome
    Assert-TestControl 'LocalSetupButton' 'First run allows local-only use'
    Save-TestCapture 'welcome'
    Invoke-TestControl 'RestoreCloudButton'
    Submit-SyntheticEmail 'first'
    Assert-TestControl 'SetupMasterPwd' 'New account still needs an independent vault password'
    Set-TestValue 'SetupMasterPwd' $password
    Set-TestValue 'SetupConfirmPwd' $password
    Invoke-TestControl 'SetupButton' 1100
    Assert-TestControl 'ApplyScope.*确认并开始同步' 'New account presents consent before the first upload'
    Assert-TestControl '已用 0 B / 100 MB' 'Initial consent displays the server cloud quota separately from local size' -IncludeText
    Assert-TestControl 'IncludeBookmarks.*\[on\]' 'Bookmarks and website groups are recommended by default'
    Assert-TestControl 'IncludeMedia.*\[on\]' 'Media is recommended by default'
    Save-TestCapture 'consent'
    Invoke-TestControl 'IncludeBookmarks'
    Assert-TestControl 'IncludeBookmarks.*\[off\]' 'Media only can be selected without sending bookmarks'
    Invoke-TestControl 'IncludeBookmarks'
    Invoke-TestControl 'LaterButton'
    Assert-TestControl 'MainSyncButton.*设置同步' 'Deferral leaves sync disabled'
    Invoke-TestControl 'MainSyncButton'
    Invoke-TestControl 'ApplyScope' 950
    Assert-TestControl 'ApplyScope.*立即同步' 'Explicit approval enables sync'
    Invoke-TestControl 'DevicesTab'
    Invoke-TestControl 'RenameCurrent'
    Set-TestValue 'NewDeviceName' '书房电脑'
    Invoke-TestControl 'PrimaryButton' 850
    Assert-TestControl 'RenameCurrent.*书房电脑' 'Device name round trips through the Worker'
    Save-TestCapture 'renamed'
    Close-TestClient

    Start-TestClient 'second' 'b'
    Invoke-TestControl 'Nav.account'
    Save-TestCapture 'guest'
    Invoke-TestControl 'SignInButton'
    Submit-SyntheticEmail 'second'
    Assert-TestControl 'SecondaryButton.*仅登录' 'Unrelated vault shows both choices'
    Save-TestCapture 'choose'
    Invoke-TestControl 'SecondaryButton'
    Assert-TestControl 'ResolveAction.*单独恢复' 'Account-only sign in leaves both vaults alone'
    Invoke-TestControl 'ResolveAction'
    Set-TestValue 'CloudVaultPassword' $password
    Invoke-TestControl 'PrimaryButton' 1300
    Assert-TestControl 'VaultTarget' 'Verified separate restore offers a switch'
    Save-TestCapture 'switch'
    Invoke-TestControl 'PrimaryButton'
    Close-TestClient -AfterSwitch
    if ($VerifyHuman) {
        if (@(Get-ChildItem -LiteralPath (Join-Path $dir 'b/BrowserSessions') -Force -Directory -Filter 'Stealth_WebProfile_*').Count) {
            throw 'Shutdown lost a pending verification directory after the initial retries.'
        }
        Add-Content -LiteralPath $report -Value 'PASS  Shutdown retried the previously busy verification directory before switching vaults'
    }
    $catalogs = @(Get-ChildItem (Join-Path $dir 'b') -Force -Recurse -File -Filter 'system_catalog.dat')
    if ($catalogs.Count -ne 2) { throw 'Expected two independent vault catalogs.' }

    Start-TestClient 'restore' 'b' -Locked
    Assert-TestControl 'ChangeSpaceButton' 'Switch reopens on a protected lock screen'
    Set-TestValue 'UnlockPasswordBox' $password
    Invoke-TestControl 'UnlockButton' 1000
    Invoke-TestControl 'Nav.account'
    Assert-TestControl 'ApplyScope.*确认并开始同步' 'Restored account has not consented to new uploads'
    Invoke-TestControl 'DevicesTab'
    Assert-TestControl 'RemoveDevice.*书房电脑' 'Restored device sees the original renamed device'
    Invoke-TestControl 'RemoveDevice1'
    Invoke-TestControl 'PrimaryButton' 800
    Assert-TestControl 'RenameCurrent' 'Remote logout leaves this device connected'
    Close-TestClient

    Start-TestClient 'revoked' 'a'
    Invoke-TestControl 'Nav.account'
    Assert-TestControl 'SignInButton.*重新登录' 'Revoked client shows the sign-in recovery screen'
    Save-TestCapture 'revoked'
    Close-TestClient

    Start-TestClient 'switch-back' 'b' -Locked
    Invoke-TestControl 'ChangeSpaceButton'
    Invoke-TestControl 'PrimaryButton'
    Close-TestClient -AfterSwitch
    Start-TestClient 'original' 'b'
    Invoke-TestControl 'Nav.account'
    Assert-TestControl 'SignInButton.*登录 Stealth' 'Original vault still opens without the transferred account'
    Assert-TestControl 'SwitchSpace' 'The two vaults remain selectable'
    Close-TestClient
    if ($VerifyHuman) {
        foreach ($machine in @('a','b')) {
            $sessions = Join-Path $dir "$machine/BrowserSessions"
            if ((Test-Path -LiteralPath $sessions) -and
                @(Get-ChildItem -LiteralPath $sessions -Force -Directory -Filter 'Stealth_WebProfile_*').Count) {
                throw "Verification profile was retained on $machine."
            }
        }
        Add-Content -LiteralPath $report -Value 'PASS  Both verification profiles were cleaned up'
    }
    Add-Content -LiteralPath $report -Value 'AUDIT RESULT: OK'
    Get-Content -LiteralPath $report
}
catch {
    if ($script:client -and !$script:client.HasExited) {
        winapp ui inspect -a $script:client.Id --interactive --hide-offscreen --depth 18 |
            Set-Content -LiteralPath (Join-Path $dir 'failure-ui.txt')
    }
    Add-Content -LiteralPath $report -Value 'AUDIT RESULT: FAILED'
    throw
}
finally {
    if (Test-Path -LiteralPath $mail) { [IO.File]::WriteAllText((Join-Path $mail 'stop'),'done') }
    $null = $worker.WaitForExit(4000)
    $worker.Dispose()
    if ($script:client) { Close-TestClient }
}
