#requires -Version 7.2
param([Parameter(Mandatory)][string]$AppDirectory, [Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$exe = (Resolve-Path -LiteralPath (Join-Path $AppDirectory 'StealthWorkspace.exe')).Path
$agent = Join-Path (Split-Path $exe) 'StealthAgent.ps1'
$dir = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $dir) { throw 'Select a fresh test output directory.' }
$null = New-Item -ItemType Directory -Path $dir
$report = Join-Path $dir 'result.txt'
$checks = Join-Path $dir 'agent-results.txt'
$start = [Diagnostics.ProcessStartInfo]::new($exe)
$start.UseShellExecute = $false
$start.WorkingDirectory = Split-Path $exe
foreach ($arg in @('--ui-smoke',$report,'--ui-interactive','--ui-height','880','--data-root',(Join-Path $dir 'data'))) { $start.ArgumentList.Add($arg) }
$proc = [Diagnostics.Process]::Start($start)
$server = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$master = 'Main-' + [guid]::NewGuid().ToString('N')
$decoy = 'Temp-' + [guid]::NewGuid().ToString('N')

function Check([string]$Label,[bool]$Condition) {
    if (!$Condition) { throw "Failed: $Label" }
    Add-Content -LiteralPath $checks -Value "PASS $Label"
}
function Await([scriptblock]$Check,[string]$Label) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($proc.HasExited) { throw "Fixture exited: $Label" }
        $result = & $Check
        if ($result) { return $result }
        Start-Sleep -Milliseconds 65
    } while ($clock.Elapsed.TotalSeconds -lt 12)
    throw "Timed out: $Label"
}
function Element([string]$Id) {
    $window.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$Id))
}
function Assert-ProtectedInput($Field,[string]$Marker,[string]$Label) {
    $Field.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($Marker)
    $value = $text = ''
    try { $value = $Field.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value } catch {}
    try { $text = $Field.GetCurrentPattern([Windows.Automation.TextPattern]::Pattern).DocumentRange.GetText(-1) } catch {}
    $metadata = @($Field.Current.Name, $Field.Current.HelpText, $Field.Current.ItemStatus, $value, $text) -join ' '
    Check "$Label is a protected password field; UIA metadata, Value and Text withhold entered text" (
        $Field.Current.IsPassword -and $Field.Current.ClassName -ceq 'PasswordBox' -and !$metadata.Contains($Marker))
}
function Run($Request, [string]$ErrorCode) {
    $reply = (& $agent -ProcessId $proc.Id -ExecutablePath $exe -Request $Request) | ConvertFrom-Json
    if ($ErrorCode) { Check "$($Request.action) rejected with $ErrorCode" (!$reply.ok -and $reply.error -ceq $ErrorCode); return }
    if (!$reply.ok) {
        if ($reply.error -ceq 'invalid_destination') {
            $box = Element 'ParentFolder'
            if ($box) { Add-Content -LiteralPath $checks -Value ("destination expected={0}, selected={1}" -f $Request.parent,$box.Current.ItemStatus) }
        }
        throw "Action $($Request.action) failed with $($reply.error)"
    }
    return $reply.result
}
try {
    $null = Await { $proc.Refresh(); $proc.MainWindowHandle -ne 0 } 'window'
    $window = [Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    $localChoice = Await { Element 'LocalSetupButton' } 'fresh workspace choices'
    Check 'setup is distinguishable' ((Run @{action='status'}).state -ceq 'setup')
    Check 'login is optional at setup' ($null -ne (Element 'RestoreCloudButton'))
    $localChoice.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = Await { Element 'SetupMasterPwd' } 'fresh vault setup'
    (Element 'SetDecoyPassword').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    foreach ($id in 'SetupMasterPwd','SetupConfirmPwd','SetupDecoyPwd','SetupDecoyConfirmPwd') {
        $field = Await { Element $id } $id
        $value = if ($id.StartsWith('SetupDecoy')) { $decoy } else { $master }
        Assert-ProtectedInput $field $value $id
    }
    (Element 'SetupButton').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = Await { Element 'ManageBarBookmarks' } 'unlocked setup'
    $hiddenButton = $window.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'隐藏工作区'))
    Check 'tab strip releases both title actions and retains lock and cleaner navigation' (!(Element 'StatusBadge') -and !$hiddenButton -and (Element 'LockWorkspace') -and (Element 'Nav.cleaner'))
    $null = Run @{action='lock'}
    $field = Element 'UnlockPasswordBox'
    Assert-ProtectedInput $field 'synthetic readback check' 'UnlockPasswordBox'
    Check 'no bookmark controls on lock page' (!(Element 'Rows') -and !(Element 'BrowserAddressInput'))
    Run @{action='list'} 'locked'
    Run @{action='unlock';password='synthetic wrong input'} 'unlock_failed'
    # Use a short, pre-existing cooldown in this test's fresh vault. Submit only the known fixture credential.
    $data = Join-Path $dir 'data'
    $catalog = @(Get-ChildItem -LiteralPath $data -Recurse -File -Force -Filter 'system_catalog.dat')
    if ($catalog.Count -ne 1) { throw 'Expected one synthetic vault catalog.' }
    $ledger = Join-Path $catalog[0].DirectoryName 'unlock-state.dat'
    $until = [DateTime]::UtcNow.AddSeconds(8).ToString('o')
    $state = [Text.Encoding]::UTF8.GetBytes((@{Failures=5;Until=$until} | ConvertTo-Json -Compress))
    $protected = [Security.Cryptography.ProtectedData]::Protect($state, [Text.Encoding]::UTF8.GetBytes('StealthWorkspace.Unlock.v1'), 'CurrentUser')
    [IO.File]::WriteAllBytes($ledger, $protected)
    Run @{action='unlock';password=$master} 'unlock_failed'
    $null = Await { (Element 'UnlockButton') -and !(Element 'UnlockButton').Current.IsEnabled } 'disabled during cooldown'
    Check 'known password remains locked; password field and submit are disabled' (
        (Run @{action='status'}).state -ceq 'locked' -and !(Element 'UnlockPasswordBox').Current.IsEnabled)
    $null = Await { (Element 'UnlockButton').Current.IsEnabled -and (Element 'UnlockPasswordBox').Current.IsEnabled } 'cooldown elapsed'
    $null = Run @{action='unlock';password=(ConvertTo-SecureString $master -AsPlainText -Force)}
    (Element 'Nav.cleaner').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $null = Await { !(Element 'ManageBarBookmarks') } 'leave browser'
    $null = Run @{action='createFolder';name='待读';parent='Root'}
    $folder = (Run @{action='list';query='待读'}).items[0]
    Check 'folder exposes its own automation ID' ($folder.kind -ceq 'folder' -and $folder.id -clike 'BookmarkFolder.*')
    $server.Start()
    $url = "http://127.0.0.1:$($server.LocalEndpoint.Port)/agent-read"
    $null = Run @{action='addBookmark';name='同名文章';url=$url;parent=$folder.id}
    $null = Run @{action='addBookmark';name='同名文章';url='https://fixture.invalid/other';parent='Root'}
    $matches = (Run @{action='list';query='同名文章'}).items
    Check 'duplicate titles have separate IDs and URL metadata' ($matches.Count -eq 2 -and $matches[0].id -cne $matches[1].id)
    if (Get-Command winapp -ErrorAction SilentlyContinue) {
        $inspection = & winapp ui inspect Rows -a $proc.Id --type List --depth 3 --json | Out-String
        if ($LASTEXITCODE) { throw 'WinApp CLI could not inspect the native bookmark list.' }
        [IO.File]::WriteAllText((Join-Path $dir 'winapp-bookmarks.json'), $inspection)
        Check 'independent WinApp inspector sees both native rows' ($inspection.Contains($matches[0].id) -and $inspection.Contains($matches[1].id))
    }
    $link = $matches | Where-Object url -ceq $url
    $null = Run @{action='edit';id=$link.id;name='已整理';parent='Root'}
    $moved = (Run @{action='list';query='已整理'}).items[0]
    Check 'moved entry retains its address' ($moved.url -ceq $url)
    $null = Run @{action='list';query='待读'}
    $empty = Run @{action='enter';id=$folder.id}
    Check 'empty folder distinguished from empty library' ($empty.items.Count -eq 0 -and $empty.emptyReason -ceq 'empty_folder' -and $empty.libraryTotal -eq 3)
    $full = Run @{action='inventory'}
    Check 'inventory sees all folders and links from inside an empty folder' ($full.total -eq 3 -and $url -cin $full.items.url)
    Check 'parent navigation returns to root' ((Run @{action='up'}).folder -ceq 'Root')
    (Element 'AllLevels').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Check 'up exits the all-level view at the root' ((Run @{action='up'}).scope -ceq 'folder')
    Check 'search reports its scope explicitly' ((Run @{action='list';query='已整理'}).scope -ceq 'search')
    Run @{action='open';url='file:///C:/'} 'invalid_request'
    $null = Run @{action='open';url=$url}
    $null = Await { $server.Pending() } 'HTTP navigation'
    $socket = $server.AcceptTcpClient()
    try {
        $stream = $socket.GetStream()
        $stream.ReadTimeout = 5000
        $reader = [IO.StreamReader]::new($stream)
        $requestLine = $reader.ReadLine()
        $bytes = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Type: text/html`r`nConnection: close`r`n`r`n<title>Agent fixture</title><p>Agent fixture</p>")
        $stream.Write($bytes,0,$bytes.Length)
        Check 'WebView requested the submitted HTTP path' ($requestLine -clike 'GET /agent-read HTTP/*')
    } finally { $socket.Dispose() }
    $title = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'Agent fixture')
    $tabType = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::TabItem)
    $null = Await { $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new($title, $tabType)) } 'native tab title after HTTP response'
    Check 'native collection remains readable alongside the loaded WebView' ((Run @{action='inventory'}).total -eq 3)
    $null = Run @{action='lock'}
    $null = Await { Element 'UnlockPasswordBox' } 'native lock screen after the browser session'
    Check 'lock removes the private tab, sidebar and bookmark row from the native accessibility tree' (
        !$window.FindFirst([Windows.Automation.TreeScope]::Descendants, $title) -and !(Element 'Nav.cleaner') -and !(Element $moved.id))
    Run @{action='edit';id=$moved.id;name='stale'} 'locked'
    $null = Run @{action='unlock';password=$decoy}
    Check 'decoy cannot list primary bookmarks' ((Run @{action='inventory'}).emptyReason -ceq 'empty_library')
    $null = Run @{action='createFolder';name='临时条目'}
    $null = Run @{action='lock'}
    $null = Run @{action='unlock';password=$master}
    Check 'primary edit persisted across locks' ((Run @{action='list';query='已整理'}).items[0].url -ceq $url)
    Check 'decoy entry is absent from primary search' ((Run @{action='list';query='临时条目'}).items.Count -eq 0)
    foreach ($index in 1..28) { $null = Run @{action='createFolder';name=('分页 {0:D2}' -f $index)} }
    $page = Run @{action='list';query='分页';page='first'}
    Check 'long list offers another page' $page.hasNext
    $collected = [Collections.Generic.HashSet[string]]::new()
    for ($index = 0; $index -lt 15; $index++) {
        foreach ($row in $page.items) { $null = $collected.Add($row.id) }
        Add-Content -LiteralPath $checks -Value ("page {0}: visible={1}, seen={2}, next={3}, first={4}, last={5}" -f $index,$page.items.Count,$collected.Count,$page.hasNext,$page.items[0].label,$page.items[-1].label)
        if (!$page.hasNext) { break }
        $page = Run @{action='list';page='next'}
    }
    Check 'paged traversal realizes every distinct folder' (!$page.hasNext -and $collected.Count -eq 28)
    $lastFolder = $page.items[-1]
    $link = (Run @{action='list';query='已整理';page='first'}).items[0]
    $null = Run @{action='edit';id=$link.id;parent=$lastFolder.id}
    $null = Run @{action='list';query='分页 28'}
    $contents = Run @{action='enter';id=$lastFolder.id}
    Add-Content -LiteralPath $checks -Value ("target={0}, count={1}, entries={2}, expected={3}" -f $lastFolder.label,$contents.total,($contents.items | ConvertTo-Json -Compress),$url)
    Check 'unrealized destination accepts a move' ($contents.items.Count -eq 1 -and $contents.items[0].url -ceq $url)
    $full = Run @{action='inventory'}
    Check 'one call enumerates virtualized mixed-depth collection' ($full.total -eq 31 -and @($full.items | Where-Object url -ceq $url).Count -eq 1)
    Check 'bookmark row can open using browser preferences' ((Run @{action='openBookmark';id=$contents.items[0].id}).submitted)
    $client = [Diagnostics.ProcessStartInfo]::new((Get-Command pwsh -CommandType Application | Select-Object -First 1).Source)
    $client.UseShellExecute = $false
    $client.RedirectStandardInput = $client.RedirectStandardOutput = $true
    $client.StandardInputEncoding = $client.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($arg in @('-NoProfile','-NonInteractive','-File',$agent,'-ProcessId',[string]$proc.Id,'-ExecutablePath',$exe)) { $client.ArgumentList.Add($arg) }
    $jsonProcess = [Diagnostics.Process]::Start($client)
    $jsonProcess.StandardInput.WriteLine('{"action":"list","query":"已整理"}')
    $jsonProcess.StandardInput.Close()
    $jsonReply = $jsonProcess.StandardOutput.ReadToEnd() | ConvertFrom-Json
    $jsonProcess.WaitForExit()
    $stdinMatches = $jsonProcess.ExitCode -eq 0 -and $jsonReply.ok -and $jsonReply.result.items.Count -eq 1 -and
        $jsonReply.result.items[0].id -ceq $contents.items[0].id -and $jsonReply.result.items[0].label.Contains('已整理')
    if (!$stdinMatches) {
        Add-Content -LiteralPath $checks -Value ("fixture stdin reply: " + ($jsonReply | ConvertTo-Json -Depth 5 -Compress))
        Add-Content -LiteralPath $checks -Value ("expected native link ID: " + $contents.items[0].id)
        foreach ($id in 'ManageBarBookmarks','BrowserAddressInput','CloseRail','Rows','Location','Count','AllLevels','Filter') {
            $item = Element $id
            if ($item) { Add-Content -LiteralPath $checks -Value ("fixture {0}: name={1}, status={2}, offscreen={3}" -f $id,$item.Current.Name,$item.Current.ItemStatus,$item.Current.IsOffscreen) }
        }
    }
    Check 'UTF-8 redirected input and output after bookmark navigation' $stdinMatches
    $jsonProcess.Dispose()
    if (Get-Command winapp -ErrorAction SilentlyContinue) {
        $loadedInspection = & winapp ui inspect Rows -a $proc.Id --type List --depth 3 --json | Out-String
        [IO.File]::WriteAllText((Join-Path $dir 'winapp-after-navigation.json'), $loadedInspection)
        Check 'independent inspector sees a native bookmark while the second request is pending' ($LASTEXITCODE -eq 0 -and $loadedInspection.Contains($contents.items[0].id))
    }
    $null = Run @{action='lock'}
} finally {
    $server.Stop()
    if (!$proc.HasExited) { $null = $proc.CloseMainWindow() }
    if (!$proc.WaitForExit(30000)) { throw "Isolated fixture is still closing, PID $($proc.Id)." }
}
if ($proc.ExitCode -ne 0 -or !(Select-String -LiteralPath $report -Pattern 'MANUAL SESSION: completed' -Quiet) -or
    !(Select-String -LiteralPath $report -Pattern 'closing: browser session cleanup completed=True' -Quiet)) { throw 'Isolated fixture shutdown failed.' }
Add-Content -LiteralPath $checks -Value 'AGENT ACCESS AUDIT RESULT: OK'
Get-Content -LiteralPath $checks
