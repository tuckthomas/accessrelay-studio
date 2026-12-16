#Requires -Version 7.5
# Recompute totals using only the published attempts and the per-second CSV.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Runs,
    [Parameter(Mandatory)][string]$Samples,
    [switch]$RequireForeground
)
$ErrorActionPreference = 'Stop'
$rows = @(Import-Csv -LiteralPath $Runs | Where-Object {
    # The first pilot predates the separate verification flag and retained a failed browser run.
    $_.IdleVerified -eq 'True' -or (!$_.PSObject.Properties['IdleVerified'] -and
        $_.Outcome -eq 'success' -and $_.IdleSamples -eq '120' -and $_.IdleCpuPct)
})
$sets = Import-Csv -LiteralPath $Samples | Group-Object Id -AsHashTable -AsString
if (!$rows.Count -or $sets.Count -ne $rows.Count -or @($rows | Group-Object Id).Count -ne $rows.Count) {
    throw 'Expected one set of samples per verified idle attempt.'
}
$bytes = @{
    PrivateWsBytes = 'IdlePrivateWsBytes'
    HostWsBytes = 'IdleHostWsBytes'
    ResidentWsBytes = 'IdleResidentWsBytes'
    PrivateCommitBytes = 'IdleCommitBytes'
}
foreach ($row in $rows) {
    $points = $sets[$row.Id]
    if ($points.Count -ne 121 -or $row.IdleSamples -ne '120' -or $points[0].ElapsedMs -ne '0' -or
        $points[0].CpuTicks -ne '0' -or [int]$points[0].LogicalCpus -lt 1 -or [double]$points[-1].ElapsedMs -lt 119000) {
        throw "Check baseline or duration at $($row.Id)."
    }
    $intervals = $points[1..120]
    for ($i = 1; $i -le 120; $i++) {
        $p = $points[$i]
        if ($p.ElapsedMs -notmatch '^\d+(\.\d+)?$' -or [double]$p.ElapsedMs -le [double]$points[$i-1].ElapsedMs -or
            $p.CpuTicks -notmatch '^\d+$' -or [long]$p.CpuTicks -lt [long]$points[$i-1].CpuTicks -or
            $p.LogicalCpus -ne $points[0].LogicalCpus -or [int]$p.Count -lt 1 -or
            [long]$p.HostWsBytes -gt [long]$p.PrivateWsBytes -or
            [long]$p.ResidentWsBytes -gt [long]$p.PrivateWsBytes) {
            throw "Invalid interval $i at $($row.Id)."
        }
    }
    $cpu = 100 * [long]$points[-1].CpuTicks / 10000.0 / [double]$points[-1].ElapsedMs / [int]$points[0].LogicalCpus
    if ($row.IdleCpuPct -notmatch '^\d+(\.\d+)?$' -or [math]::Abs($cpu - [double]$row.IdleCpuPct) -gt 0.000051) {
        throw "CPU total differs at $($row.Id)."
    }
    foreach ($name in $bytes.Keys) {
        $expected = $row.($bytes[$name])
        if ($name -eq 'ResidentWsBytes' -and !$row.PSObject.Properties['IdleResidentWsBytes'] -and
            !$points[0].PSObject.Properties[$name]) { continue }
        $values = [long[]]$intervals.$name
        [array]::Sort($values)
        if ($expected -notmatch '^\d+(\.5)?$' -or ($intervals | Where-Object { $_.$name -notmatch '^\d+$' }) -or
            ($values[59] + $values[60]) / 2 -ne [double]$expected) {
            throw "Check $name at $($row.Id)."
        }
    }
    $inFront = if ($row.IdleForegroundSamples) {
        $count = @($intervals | Where-Object Foreground -eq 'True').Count
        if ($count -ne [int]$row.IdleForegroundSamples -or
            ($intervals | Where-Object { $_.Foreground -notin 'True','False' })) {
            throw "Foreground total differs at $($row.Id)."
        }
        $count
    }
    if ($RequireForeground -and $inFront -ne 120) { throw "Foreground unverified at $($row.Id)." }
    [pscustomobject]@{
        Id = $row.Id
        Intervals = $intervals.Count
        Foreground = $inFront
        ElapsedMs = $points[-1].ElapsedMs
        CpuPct = [math]::Round($cpu,4)
    }
}
