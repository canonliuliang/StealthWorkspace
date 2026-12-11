param([Parameter(Mandatory)][string]$AppDirectory, [Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$dir = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $dir) { throw 'Choose a fresh lifetime audit directory.' }
$null = New-Item -Type Directory -Path $dir
$log = Join-Path $dir result.txt
$info = [Diagnostics.ProcessStartInfo]::new((Join-Path (Resolve-Path $AppDirectory).Path 'StealthWorkspace.exe'))
$info.UseShellExecute = $false
foreach ($argument in @('--ui-smoke', $log, '--ui-interactive', '--ui-fixture', '--window-lifetime-audit', '--data-root', (Join-Path $dir data))) {
    $info.ArgumentList.Add($argument)
}
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class WindowLifetimeProbe {
    [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr handle, out uint process);
}
"@
$process = [Diagnostics.Process]::Start($info)
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(90)
    do {
        Start-Sleep -Milliseconds 200
        $lines = if (Test-Path $log) { Get-Content -LiteralPath $log -Encoding utf8 }
        if ($lines -match 'lifetime failed:|interactive fixture failed:') { throw "Lifetime audit failed. See $log" }
        $ready = $lines | Select-String 'close-ready primary=(\d+) child=(\d+)' | Select-Object -Last 1
    } until ($ready -or $process.HasExited -or [DateTime]::UtcNow -ge $deadline)
    if (!$ready) {
        $reason = if ($process.HasExited) { "process exited with code $($process.ExitCode)" } else { 'deadline elapsed' }
        throw "Fixture did not reach close test ($reason). See $log"
    }
    $primary = [IntPtr][Int64]$ready.Matches[0].Groups[1].Value
    $child = [IntPtr][Int64]$ready.Matches[0].Groups[2].Value
    foreach ($handle in @($primary,$child)) {
        [uint32]$owner = 0
        $null = [WindowLifetimeProbe]::GetWindowThreadProcessId($handle, [ref]$owner)
        if ($owner -ne $process.Id) { throw 'Native window owner changed.' }
    }
    if (![WindowLifetimeProbe]::PostMessageW($primary, 0x0010, 0, 0)) { throw 'Could not close the primary window.' }
    if (!$process.WaitForExit(30000)) { throw 'Closing the primary window failed to end the fixture.' }
    $lines = Get-Content -LiteralPath $log -Encoding utf8
    if ($process.ExitCode -ne 0 -or [WindowLifetimeProbe]::IsWindow($child) -or !($lines -match 'vault locked=True') -or
        !($lines -match 'browser session cleanup completed=True')) { throw "Incomplete primary shutdown. See $log" }
    $lines | Select-String 'lifetime:|closing:'
}
finally {
    if (!$process.HasExited) {
        $null = $process.CloseMainWindow()
        if (!$process.WaitForExit(5000)) { $process.Kill($true); $process.WaitForExit() }
    }
    $process.Dispose()
}
