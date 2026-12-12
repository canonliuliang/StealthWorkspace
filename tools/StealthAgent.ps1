#requires -Version 7.2
param(
    [Parameter(Mandatory)][int]$ProcessId,
    [string]$ExecutablePath = (Join-Path $PSScriptRoot 'StealthWorkspace.exe'),
    [System.Collections.IDictionary]$Request
)
$ErrorActionPreference = 'Stop'

function Fail([string]$Code) { throw [OperationCanceledException]::new($Code) }

function Find-Element([string]$Id, $Root = $window) {
    $byId = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $Root.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.AndCondition]::new($nativeVisible, $byId))
}

function Wait-Ui([scriptblock]$Check, [string]$ErrorCode = 'timeout') {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try { $result = & $Check; if ($result) { return $result } }
        catch [Windows.Automation.ElementNotAvailableException] { }
        if ($appProcess.HasExited) { Fail 'unavailable' }
        Start-Sleep -Milliseconds 60
    } while ($timer.Elapsed.TotalSeconds -lt 8)
    Fail $ErrorCode
}

function Invoke-Element($Element) {
    if (!$Element -or !$Element.Current.IsEnabled) { Fail 'unavailable' }
    $Element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Set-Field($Element, [string]$Text) {
    if (!$Element -or !$Element.Current.IsEnabled) { Fail 'unavailable' }
    $Element.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($Text)
}

function Get-State {
    if (Find-Element 'UnlockPasswordBox') { return 'locked' }
    if ((Find-Element 'LocalSetupButton') -or (Find-Element 'SetupButton')) { return 'setup' }
    if ((Find-Element 'LockWorkspace').Current.ItemStatus -ceq 'unlocked') { return 'unlocked' }
    return 'unavailable'
}

function Use-Browser {
    if (!(Find-Element 'ManageBarBookmarks')) {
        $nav = Find-Element 'Nav.browser'
        if (!$nav -or !$nav.Current.IsEnabled) { Fail 'unavailable' }
        $nav.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $null = Wait-Ui { Find-Element 'ManageBarBookmarks' } 'browser_unavailable'
    }
}

function Get-BookmarkList {
    Use-Browser
    if (Find-Element 'EntryName') { Fail 'editor_busy' }
    $rows = Find-Element 'Rows'
    if (!$rows) {
        $button = Find-Element 'ManageBarBookmarks'
        if ($button.Current.ItemStatus -cne 'expanded') { Invoke-Element $button }
        $rows = Wait-Ui { Find-Element 'Rows' } 'list_unavailable'
    }
    return $rows
}

function Read-Page($Rows) {
    $stamp = $Rows.Current.ItemStatus
    $type = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem)
    $visibleItems = $Rows.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.AndCondition]::new($nativeVisible, $type))
    $items = @(foreach ($item in $visibleItems) {
        $info = $item.Current
        $position = $item.GetCurrentPropertyValue([Windows.Automation.AutomationElement]::PositionInSetProperty)
        if ($info.AutomationId -clike 'BookmarkFolder.*') {
            [ordered]@{ id=$info.AutomationId; kind='folder'; label=$info.Name; position=$position }
        } elseif ($info.AutomationId -clike 'BookmarkLink.*') {
            $row = [ordered]@{ id=$info.AutomationId; kind='link'; label=$info.Name; position=$position }
            $url = $info.ItemStatus
            if (Test-WebAddress $url) { $row.url = $url }
            $row
        }
    })
    $total = $Rows.GetCurrentPropertyValue([Windows.Automation.AutomationElement]::SizeOfSetProperty)
    $libraryTotal = if ($stamp -match '^\d+/(\d+)$') { [int]$Matches[1] } else { -1 }
    $query = (Find-Element 'Count').Current.ItemStatus
    $scope = if ($query) { 'search' }
        elseif ((Find-Element 'AllLevels').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'On') { 'library' }
        else { 'folder' }
    $reason = if ($total -eq 0) {
        if ($libraryTotal -eq 0) { 'empty_library' } elseif ($query) { 'no_matches' } else { 'empty_folder' }
    }
    return [ordered]@{ items=$items; scope=$scope; libraryTotal=$libraryTotal; emptyReason=$reason; revision=$stamp; folder=(Find-Element 'Location').Current.ItemStatus
        query=$query; total=$total; totalLabel=(Find-Element 'Count').Current.Name
        hasPrevious=$items.Count -gt 0 -and $items[0].position -gt 1
        hasNext=$items.Count -gt 0 -and $items[-1].position -lt $total }
}

function Read-ListAt($Rows, $Page) {
    $before = Wait-Ui {
        $visible = Read-Page $Rows
        if ($visible.libraryTotal -ge 0 -and $visible.revision -ceq $Rows.Current.ItemStatus -and
            ($visible.total -eq 0 -or $visible.items.Count -gt 0)) { return $visible }
    } 'list_not_ready'
    if ($null -eq $Page) { return $before }
    $scroll = $Rows.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
    if ($Page -cnotin 'first','next','previous') { Fail 'invalid_request' }
    if (!$scroll.Current.VerticallyScrollable -or ($Page -ceq 'next' -and !$before.hasNext) -or
        ($Page -cne 'next' -and !$before.hasPrevious)) { return $before }
    $view = $scroll.Current.VerticalViewSize
    # Overlap pages so partially clipped rows and variable row heights are covered.
    $step = 80 * $view / [Math]::Max(0.01, 100 - $view)
    $offset = $scroll.Current.VerticalScrollPercent
    $target = switch ($Page) {
        'first' { 0.0 }
        'next' { [Math]::Min(100.0, $offset + $step) }
        'previous' { [Math]::Max(0.0, $offset - $step) }
    }
    $scroll.SetScrollPercent(-1, $target)
    # ScrollPattern publishes its target before recycled row peers finish layout.
    return Wait-Ui {
        $visible = Read-Page $Rows
        if (!$visible.items.Count) { return }
        if ($target -eq 0 -and $visible.hasPrevious) { return }
        if ($target -eq 100 -and $visible.hasNext) { return }
        if ($Page -ceq 'next' -and $visible.items[-1].position -le $before.items[-1].position) { return }
        if ($Page -cne 'next' -and $visible.items[0].position -ge $before.items[0].position) { return }
        return $visible
    }
}

function Test-WebAddress($Value) {
    $uri = $null
    return $Value -is [string] -and [Uri]::TryCreate($Value, [UriKind]::Absolute, [ref]$uri) -and
        $uri.Scheme -cin 'http','https' -and !$uri.UserInfo -and $uri.Host.Length -gt 0
}

function Run-Request {
    $action = $Request.action
    $state = Get-State
    if ($action -ceq 'status') { return @{state=$state} }
    if ($action -ceq 'unlock') {
        if ($state -cne 'locked') { Fail $state }
        $field = Find-Element 'UnlockPasswordBox'
        $button = Find-Element 'UnlockButton'
        if (!$field.Current.IsPassword -or $field.Current.ClassName -cne 'PasswordBox') { Fail 'unavailable' }
        if (!$button.Current.IsEnabled -or !$field.Current.IsEnabled) { Fail 'busy' }
        $secret = $Request.password
        if ($secret -is [securestring]) { $secret = [Net.NetworkCredential]::new('', $secret).Password }
        if ($secret -isnot [string] -or !$secret.Length) { Fail 'invalid_request' }
        $previous = $button.Current.ItemStatus
        try { Set-Field $field $secret } finally { $secret = $null }
        Invoke-Element $button
        $null = Wait-Ui {
            if ((Get-State) -ceq 'unlocked') { return $true }
            $now = (Find-Element 'UnlockButton').Current.ItemStatus
            if ($now -and $now -cne $previous -and $now.StartsWith('failed.')) { Fail 'unlock_failed' }
        }
        return @{state='unlocked'}
    }
    if ($state -cne 'unlocked') { Fail $state }
    if ($action -ceq 'lock') {
        Invoke-Element (Find-Element 'LockWorkspace')
        $null = Wait-Ui { (Get-State) -ceq 'locked' }
        return @{state='locked'}
    }
    if ($action -ceq 'open') {
        if (!(Test-WebAddress $Request.url)) { Fail 'invalid_request' }
        Use-Browser
        $field = Find-Element 'BrowserAddressInput'
        $go = Find-Element 'OpenAddress'
        $previous = $go.Current.ItemStatus
        Set-Field $field $Request.url
        Invoke-Element $go
        $null = Wait-Ui { $go.Current.ItemStatus -cne $previous } 'outcome_unknown'
        return @{submitted=$true}
    }
    if ($action -cnotin 'inventory','list','enter','up','openBookmark','createFolder','addBookmark','edit') { Fail 'invalid_request' }
    $rows = Get-BookmarkList
    if ($action -ceq 'inventory') {
        $toggle = (Find-Element 'AllLevels').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        $field = Find-Element 'Filter'
        $oldQuery = $field.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        $switched = $toggle.Current.ToggleState -ne 'On'
        try {
            if ($switched) { $toggle.Toggle() }
            if ($oldQuery) { Set-Field $field '' }
            $null = Wait-Ui {
                $p = Read-Page $rows
                $p.scope -ceq 'library' -and !$p.query -and $p.total -eq $p.libraryTotal
            }
            $page = Read-ListAt $rows 'first'
            $revision = $page.revision
            $found = [ordered]@{}
            while ($true) {
                if ($revision -cne $page.revision -or $rows.Current.ItemStatus -cne $revision) { Fail 'collection_changed' }
                foreach ($row in $page.items) { $found[$row.id] = $row }
                if (!$page.hasNext) { break }
                $page = Read-ListAt $rows 'next'
            }
            if ($found.Count -ne $page.total -or (Get-State) -cne 'unlocked') { Fail 'collection_changed' }
            return [ordered]@{scope='library';total=$found.Count;items=@($found.Values);emptyReason=$page.emptyReason}
        } finally {
            if ((Get-State) -ceq 'unlocked') {
                if ($switched -and $toggle.Current.ToggleState -eq 'On') { $toggle.Toggle() }
                if ($oldQuery) { Set-Field $field $oldQuery }
            }
        }
    }
    if ($action -ceq 'list') {
        if ($Request.Contains('query')) {
            if ($Request.query -isnot [string] -or $Request.query.Length -gt 200) { Fail 'invalid_request' }
            Set-Field (Find-Element 'Filter') $Request.query
            $null = Wait-Ui { $c = Find-Element 'Count'; $c -and $c.Current.ItemStatus -ceq $Request.query.Trim() } 'search_not_ready'
        }
        return Read-ListAt $rows $Request.page
    }
    if ($action -ceq 'up') {
        $before = (Find-Element 'Location').Current.ItemStatus
        $query = (Find-Element 'Count').Current.ItemStatus
        $allLevels = (Find-Element 'AllLevels').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        $wasLibrary = $allLevels.Current.ToggleState -eq 'On'
        $up = Find-Element 'Up'
        if ($up) {
            Invoke-Element $up
            $null = Wait-Ui {
                $location = Find-Element 'Location'
                $location -and ($location.Current.ItemStatus -cne $before -or ($query -and !(Find-Element 'Count').Current.ItemStatus) -or
                    ($wasLibrary -and $allLevels.Current.ToggleState -ne 'On'))
            }
        }
        return Read-ListAt $rows $null
    }
    if ($action -cin 'edit','enter','openBookmark') {
        if ($Request.id -isnot [string] -or $Request.id -cnotmatch '^Bookmark(Folder|Link)\.[\w-]+$') { Fail 'invalid_request' }
        $item = Find-Element $Request.id $rows
        if (!$item) { Fail 'not_found' }
        if ($action -ceq 'enter') {
            if (!$Request.id.StartsWith('BookmarkFolder.')) { Fail 'invalid_request' }
            Invoke-Element $item
            $null = Wait-Ui { (Find-Element 'Location').Current.ItemStatus -ceq $Request.id }
            return Read-ListAt $rows $null
        }
        if ($action -ceq 'openBookmark') {
            if (!$Request.id.StartsWith('BookmarkLink.') -or !(Test-WebAddress $item.Current.ItemStatus)) { Fail 'invalid_request' }
            Invoke-Element $item
            return @{submitted=$true}
        }
    }
    if ($action -cne 'edit' -or $Request.Contains('name')) {
        if ($Request.name -isnot [string] -or !$Request.name.Trim() -or $Request.name.Length -gt 200) { Fail 'invalid_request' }
    }
    if ($action -ceq 'addBookmark' -or $Request.Contains('url')) {
        if (!(Test-WebAddress $Request.url) -or $action -ceq 'createFolder' -or $Request.id -clike 'BookmarkFolder.*') { Fail 'invalid_request' }
    }
    if ($Request.Contains('parent') -and $Request.parent -cnotmatch '^(Root|BookmarkFolder\.[\w-]+)$') { Fail 'invalid_request' }
    if ($action -ceq 'edit' -and !($Request.Contains('name') -or $Request.Contains('url') -or $Request.Contains('parent'))) { Fail 'invalid_request' }
    $start = switch ($action) {
        'createFolder' { Find-Element 'Create' }
        'addBookmark'  { Find-Element 'AddLink' }
        'edit'         { Find-Element ('Edit.' + $Request.id) $item }
    }
    Invoke-Element $start
    $name = Wait-Ui { Find-Element 'EntryName' }
    $save = Find-Element 'Save'
    if ($Request.Contains('parent')) {
        $destination = 'Destination.' + $Request.parent
        $box = Find-Element 'ParentFolder'
        try { Set-Field $box $destination }
        catch { Fail 'invalid_destination' }
        if ($box.Current.ItemStatus -cne $destination) { Fail 'invalid_destination' }
    }
    if ($Request.Contains('name')) { Set-Field $name $Request.name }
    if ($Request.Contains('url')) { Set-Field (Find-Element 'Address') $Request.url }
    Invoke-Element $save
    $null = Wait-Ui {
        $feedback = Find-Element 'Feedback'
        if ($feedback.Current.ItemStatus -ceq 'success') { return $true }
        if ($feedback.Current.ItemStatus -ceq 'message') { Fail 'save_failed' }
    } 'outcome_unknown'
    return @{saved=$true}
}

$lease = $null
$owned = $false
try {
    if ($null -eq $Request) {
        if (![Console]::IsInputRedirected) { Fail 'invalid_request' }
        [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        try { $Request = [Console]::ReadLine() | ConvertFrom-Json -AsHashtable -Depth 8 }
        catch { Fail 'invalid_request' }
    }
    if ($Request.action -isnot [string]) { Fail 'invalid_request' }
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
    $appProcess = Get-Process -Id $ProcessId -ErrorAction Stop
    $exe = (Get-Item -LiteralPath $ExecutablePath).FullName
    if ($appProcess.ProcessName -ine 'StealthWorkspace' -or $appProcess.Path -ine $exe -or
        $appProcess.SessionId -ne [Diagnostics.Process]::GetCurrentProcess().SessionId) { Fail 'wrong_process' }
    $lease = [Threading.Mutex]::new($false, "Local\StealthWorkspace.UIA.$ProcessId.$($appProcess.StartTime.ToFileTimeUtc())")
    try { $owned = $lease.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned = $true }
    if (!$owned) { Fail 'busy' }
    $elementType = [Windows.Automation.AutomationElement]
    $byProcess = [Windows.Automation.PropertyCondition]::new($elementType::ProcessIdProperty, $ProcessId)
    $byFramework = [Windows.Automation.PropertyCondition]::new($elementType::FrameworkIdProperty, 'XAML')
    $onScreen = [Windows.Automation.PropertyCondition]::new($elementType::IsOffscreenProperty, $false)
    $nativeVisible = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@($byProcess,$byFramework,$onScreen))
    $windows = $elementType::RootElement.FindAll([Windows.Automation.TreeScope]::Children, $byProcess)
    $main = @($windows | Where-Object { (Find-Element 'LockWorkspace' $_) -or (Find-Element 'LockAboutButton' $_) })
    if ($main.Count -ne 1) { Fail 'unavailable' }
    $window = $main[0]
    $result = Run-Request
    [ordered]@{v=1; ok=$true; result=$result} | ConvertTo-Json -Compress -Depth 6
    exit 0
} catch {
    $code = if ($_.Exception -is [OperationCanceledException]) { $_.Exception.Message } else { 'unavailable' }
    [ordered]@{v=1; ok=$false; error=$code} | ConvertTo-Json -Compress
    exit 1
} finally {
    if ($owned) { $lease.ReleaseMutex() }
    if ($lease) { $lease.Dispose() }
}
