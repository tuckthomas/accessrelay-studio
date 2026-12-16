#Requires -Version 7.5
# Audit a completed block without printing paths, PIDs or raw process information.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Directory,
    [string]$Scenario = 'close-cycles',
    [ValidateSet('Studio','Native')][string]$App = 'Studio',
    [string]$Label,
    [switch]$RequireKeyboard,
    [ValidateRange(1, 10000)][int]$Expected = 30
)
$ErrorActionPreference = 'Stop'
$cycles = @(foreach ($file in Get-ChildItem -LiteralPath $Directory -Filter '*.json' -File) {
    $run = Get-Content -Raw -LiteralPath $file.FullName | ConvertFrom-Json -DateKind String
    if ($run.Scenario -ne $Scenario -or $run.App -ne $App -or ($Label -and $run.Label -ne $Label)) { continue }
    $browser = @($run.Processes | Where-Object Pid -eq $run.Browser)
    $main = @($run.Processes | Where-Object Pid -eq $run.Host)
    $issues = @(
        if ($run.Id -ne $file.BaseName -or $run.Trace) { 'identity' }
        if ($RequireKeyboard -and ($run.InteractiveMs -le 0 -or $run.KeyCount -ne 1 -or
            $run.KeyMs -lt $run.ContentMs -or $run.InteractiveMs -lt $run.KeyMs -or $run.InteractiveMs -gt $run.CloseMs)) { 'keyboard' }
        if ($RequireKeyboard -and ($run.InputGuard -or ($run.WaitForForeground -and
            ($null -eq $run.ForegroundWaitMs -or $run.ForegroundWaitMs -lt 0 -or
             $run.ForegroundWaitMs -ge 3000 -or $run.KeyMs - $run.ContentMs -lt $run.ForegroundWaitMs)))) { 'activation' }
        if ($run.Outcome -ne 'success') { $run.Outcome }
        if ($run.Ambiguous.Count -or $run.Unreadable.Count) { 'ownership' }
        if ($main.Count -ne 1 -or $null -eq $run.HostExitMs -or $main[0].ExitMs -ne $run.HostExitMs) { 'host' }
        if ($App -eq 'Studio') {
            if ($browser.Count -ne 1 -or $browser[0].Parent -ne $run.Host -or $browser[0].ExitMs -lt $run.CloseMs) { 'browser' }
        } elseif ($run.Browser -ne 0 -or $run.Processes.Count -ne 1 -or !$run.NativeModules.Count -or
            ($run.NativeModules -match 'gstreamer|libgst|msedgewebview|onnxruntime|gameinput|cuda')) { 'native startup' }
        if ($null -eq $run.ContentMs -or $run.CloseMs -lt $run.ContentMs) { 'content' }
        if ($run.Residual.Count -or $run.Samples[-1].Count -ne 0 -or
            $run.Samples[-1].Ms -lt ($run.HostExitMs + 5000)) { 'residual-check' }
        if ($run.Processes | Where-Object { $null -eq $_.ExitMs -or $_.ExitCode -ne 0 }) { 'exit' }
        $last = ($run.Processes | Measure-Object ExitMs -Maximum).Maximum
        if ($null -eq $run.ShutdownMs -or [Math]::Abs($last - $run.CloseMs - $run.ShutdownMs) -gt 0.01) { 'timing' }
    )
    if ($issues.Count) { throw "Cycle $($run.Order) failed ($($issues -join ', '))." }
    [pscustomobject]@{
        Label = $run.Label
        Build = $run.Build
        Order = $run.Order
        Profile = $run.Profile
        Processes = $run.Processes.Count
        ShutdownMs = $run.ShutdownMs
    }
})
if ($cycles.Count -ne $Expected -or @($cycles | Sort-Object Order -Unique).Count -ne $Expected) {
    throw "Expected $Expected distinct attempts in $Scenario. Found $($cycles.Count) records."
}
if (@($cycles | Group-Object Label, Build).Count -ne 1) { throw 'Use one build per close cycle block.' }
foreach ($group in $cycles | Group-Object Profile) {
    [double[]]$times = $group.Group.ShutdownMs | Sort-Object
    $count = $times.Count
    [pscustomobject]@{
        Profile = $group.Name
        Cycles = $count
        VerifiedExits = ($group.Group | Measure-Object Processes -Sum).Sum
        MedianMs = ($times[[Math]::Floor(($count - 1) / 2)] + $times[[Math]::Floor($count / 2)]) / 2
        P95Ms = $times[[Math]::Ceiling(0.95 * $count) - 1]
        WorstMs = $times[-1]
    }
}
