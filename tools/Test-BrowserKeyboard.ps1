#requires -Version 7.0
param([Parameter(Mandatory)][string]$AppDirectory, [Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$dir = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $dir) { throw 'Choose a new keyboard report directory.' }
$exe = (Resolve-Path -LiteralPath (Join-Path $AppDirectory 'StealthWorkspace.exe')).Path
$null = Get-Command winapp -CommandType Application -ErrorAction Stop
$null = New-Item -ItemType Directory -Path $dir
$result = Join-Path $dir 'result.txt'
$checks = Join-Path $dir 'keyboard-results.txt'
$start = [Diagnostics.ProcessStartInfo]::new($exe)
$start.WorkingDirectory = Split-Path $exe
$start.UseShellExecute = $false
foreach ($option in @('--ui-smoke',$result,'--data-root',(Join-Path $dir 'data'),'--ui-interactive','--ui-fixture','--resource-fixture')) {
    $start.ArgumentList.Add($option)
}
$fixture = [Diagnostics.Process]::Start($start)

function Ui([string[]]$Command) {
    $output = & winapp ui @Command -a $fixture.Id --json
    if ($LASTEXITCODE) { throw "UI action failed: $($Command -join ' ') $output" }
    ($output -join [Environment]::NewLine) | ConvertFrom-Json
}
function Keys([string]$Chord) { $null = Ui @('send-keys',$Chord,'--via','send-input') }
function Address { (Ui @('get-value','地址栏','--type','Edit')).text }
function SetAddress([string]$Value) { $null = Ui @('set-value','地址栏',$Value,'--type','Edit') }
function FocusNow { (Ui @('get-focused')).element }
function AwaitCheck([string]$Name,[scriptblock]$Condition,[int]$Seconds = 8) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        if ($fixture.HasExited) { throw "Fixture exited while checking $Name." }
        if (& $Condition) { Add-Content -LiteralPath $checks -Value "PASS $Name"; return }
        Start-Sleep -Milliseconds 90
    } while ([DateTime]::UtcNow -lt $deadline)
    (Ui @('get-focused')) | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $dir 'failed-focus.json') -Encoding utf8
    foreach ($entry in @(@('get-value','地址栏','--type','Edit'), @('get-value','TabSearchBox','--type','Edit'))) {
        & winapp ui @entry -a $fixture.Id --json | Add-Content -LiteralPath (Join-Path $dir 'failed-fields.jsonl') -Encoding utf8
    }
    throw "Keyboard check timed out: $Name"
}

try {
    AwaitCheck 'fresh synthetic workspace' { (Test-Path -LiteralPath $result) -and (Select-String -LiteralPath $result -SimpleMatch 'interactive fixture ready' -Quiet) } 30
    if (!(& "$PSScriptRoot/Set-UiTestForeground.ps1" -TestProcess $fixture)) { throw 'Could not activate the isolated fixture.' }
    $gallery = Address
    if ($gallery -notmatch '^http://127\.0\.0\.1:\d+/resource-audit/gallery$') { throw 'Expected the local gallery.' }
    $reading = ([uri]$gallery).GetLeftPart([UriPartial]::Authority) + '/reading'
    Keys 'ctrl+t'; Keys 'alt+d'; SetAddress $reading; Keys 'enter'
    $null = Ui @('wait-for','Reading fixture','--timeout','8000')
    Keys 'ctrl+k'
    AwaitCheck 'search shortcut from focused webpage' { $e = FocusNow; $e.name -eq '地址栏' -and $e.value -eq '? ' }
    Keys 'esc'; Keys 'f4'
    AwaitCheck 'F4 focuses the address editor' { (FocusNow).name -eq '地址栏' }
    SetAddress '@标签 127.0.0.1'
    AwaitCheck 'scoped input reaches the edit field' { (Address) -eq '@标签 127.0.0.1' }
    Keys 'enter'
    AwaitCheck 'Chinese scoped search keeps query' { $e = FocusNow; $e.automationId -eq 'TabSearchBox' -and $e.value -eq '127.0.0.1' }
    Keys 'enter'
    AwaitCheck 'switch to other matching tab' { (Address) -eq $gallery }

    Keys 'ctrl+shift+d'
    AwaitCheck 'group name receives focus' { (FocusNow).name -eq '组名' }
    $null = Ui @('set-value','组名','回归收藏组','--type','Edit')
    $null = Ui @('invoke','PrimaryButton')
    AwaitCheck 'group saved' { (& winapp ui search '标签组已保存' -a $fixture.Id --json) -match 'Title' }
    Keys 'ctrl+shift+d'
    AwaitCheck 'save again skips group picker' { (FocusNow).name -eq '组名' }
    $null = Ui @('invoke','取消','--type','Button')
    Keys 'ctrl+h'
    AwaitCheck 'history keyboard focus' { (FocusNow).automationId -eq 'HistorySearchBox' }
    $null = Ui @('set-value','HistorySearchBox','/reading')
    AwaitCheck 'filtered row exposes title and address' { (& winapp ui search 'Reading fixture' --type ListItem -a $fixture.Id --json) -match '/reading' }
    Keys 'down'
    AwaitCheck 'Down focuses the named result' { $e = FocusNow; $e.type -eq 'ListItem' -and $e.name -like 'Reading fixture*' }
    Keys 'enter'
    AwaitCheck 'Enter navigates selected history row' { (Address) -eq $reading }
    Keys 'ctrl+h'
    AwaitCheck 'reopened history starts with a clear filter' { $e = FocusNow; $e.automationId -eq 'HistorySearchBox' -and !$e.value }
    Keys 'esc'
    Keys 'ctrl+j'
    AwaitCheck 'downloads reachable after closing history' { (& winapp ui search '清除已结束记录' --type Button -a $fixture.Id --json) -match 'Button' }
    Keys 'esc'
} finally {
    if (!$fixture.HasExited) { $null = $fixture.CloseMainWindow() }
    if (!$fixture.WaitForExit(20000)) { throw "Keyboard fixture did not finish closing. Inspect $dir." }
}
$closing = Get-Content -Raw -Encoding utf8 -LiteralPath $result
if ($fixture.ExitCode -ne 0 -or $closing -notmatch 'vault locked=True' -or $closing -notmatch 'session cleanup completed=True') {
    throw "Keyboard fixture teardown failed. Inspect $dir."
}
Add-Content -LiteralPath $checks -Value 'PASS graceful close, vault lock and session cleanup'
Get-Content -LiteralPath $checks
