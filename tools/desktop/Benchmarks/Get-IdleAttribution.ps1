#Requires -Version 7.5
# Break down idle CPU without exporting process IDs, command lines or private paths.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Directory,
    [Parameter(Mandatory)][string]$Runs
)
$ErrorActionPreference = 'Stop'
$files = @{}
foreach ($file in Get-ChildItem -LiteralPath $Directory -File -Filter '*.json') {
    if ($files.ContainsKey($file.BaseName)) { throw 'Duplicate run ID.' }
    $files[$file.BaseName] = $file
}
$rows = @(Import-Csv -LiteralPath $Runs | Where-Object IdleVerified -eq 'True')
if (!$rows.Count -or @($rows | Group-Object Id).Count -ne $rows.Count) { throw 'Check verified idle attempts.' }
foreach ($row in $rows) {
    $file = $files[$row.Id]
    if (!$file) { throw "Missing run $($row.Id)." }
    $run = Get-Content -Raw -LiteralPath $file.FullName | ConvertFrom-Json -DateKind String
    $start = @($run.Samples | Where-Object Phase -eq idle-start)
    $idle = @($run.Samples | Where-Object Phase -eq idle)
    if ($run.Id -ne $row.Id -or $run.App -ne $row.App -or $run.Build -ne $row.Build -or
        $run.Outcome -ne $row.Outcome -or $run.Unreadable.Count -or $run.Ambiguous.Count -or
        $start.Count -ne 1 -or $idle.Count -ne 120 -or $run.LogicalCpus -lt 1 -or
        !($run.Processes | Where-Object Pid -eq $run.Host)) { throw "Check ownership at $($row.Id)." }
    $elapsed = $idle[-1].Ms - $start[0].Ms
    $ticks = $idle[-1].CpuTicks - $start[0].CpuTicks
    $owner = $web = $other = 0L
    foreach ($p in $run.Processes) {
        if ($null -eq $p.IdleCpuTicks -or $p.IdleCpuTicks -lt 0) { throw "Missing time at $($row.Id)." }
        if ($p.Pid -eq $run.Host) { $owner += $p.IdleCpuTicks }
        elseif ($p.Name -eq 'msedgewebview2.exe') { $web += $p.IdleCpuTicks }
        else { $other += $p.IdleCpuTicks }
    }
    if ($owner + $web + $other -ne $ticks -or $elapsed -le 0) { throw "Time mismatch at $($row.Id)." }
    $scale = 100.0 / 10000 / $elapsed / $run.LogicalCpus
    if ([math]::Abs($ticks * $scale - [double]$row.IdleCpuPct) -gt 0.000051) { throw "CPU mismatch at $($row.Id)." }
    [pscustomobject]@{
        Id = $row.Id
        Label = $row.Label
        Order = $row.Order
        ElapsedMs = [math]::Round($elapsed,4)
        HostTicks = $owner
        WebView2Ticks = $web
        OtherTicks = $other
        TotalCpuPct = [math]::Round($ticks * $scale,6)
        HostCpuPct = [math]::Round($owner * $scale,6)
        WebView2CpuPct = [math]::Round($web * $scale,6)
        OtherCpuPct = [math]::Round($other * $scale,6)
        WebView2SharePct = if ($ticks) { [math]::Round(100.0 * $web / $ticks,2) }
    }
}
