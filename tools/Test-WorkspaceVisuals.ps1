param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$report = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $report) { throw 'Choose a fresh visual audit directory.' }
$null = New-Item -Type Directory -Path $report

$cases = @(
    @{ Width = 1050; Height = 740; Theme = 'Dark' },
    @{ Width = 520; Height = 700; Theme = 'Light' },
    @{ Width = 800; Height = 600; Theme = 'Dark'; DpiCompatibility = 'DPIUNAWARE' }
)
foreach ($case in $cases) {
    $directory = New-Item -Type Directory -Path (Join-Path $report ("{0}-{1}" -f $case.Theme, $case.Width))
    $log = Join-Path $directory result.txt
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $app 'StealthWorkspace.exe'))
    $start.UseShellExecute = $false
    if ($case.DpiCompatibility) { $start.Environment['__COMPAT_LAYER'] = $case.DpiCompatibility }
    foreach ($argument in @('--ui-smoke', $log, '--ui-width', $case.Width, '--ui-height', $case.Height,
        '--ui-theme', $case.Theme, '--data-root', (Join-Path $directory data), '--workspace-visual-audit', '--experience-test')) {
        $start.ArgumentList.Add([string]$argument)
    }

    $process = [Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(120000)) { throw "Visual audit timed out. See $log" }
        $lines = Get-Content -LiteralPath $log -Encoding utf8
        $required = @('unlock inputWidth=.+keyboardTarget=True', 'tab input: selected last tab in overflow',
            'visual audit complete', 'closing: browser session cleanup completed=True', 'EXPERIENCE RESULT: OK')
        foreach ($marker in $required) {
            if (!($lines -match $marker)) { throw "Missing result '$marker'. See $log" }
        }
        if (($lines -match 'ui-smoke failed|unhandled UI exception') -or $process.ExitCode -ne 0) {
            throw "Visual audit failed. See $log"
        }
        $lines | Select-String 'layout unlock|tab count=18|library width|visual audit complete'
    }
    finally {
        if (!$process.HasExited) {
            $null = $process.CloseMainWindow()
            if (!$process.WaitForExit(5000)) { $process.Kill($true); $process.WaitForExit() }
        }
        $process.Dispose()
    }
}
