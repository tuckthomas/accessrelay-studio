# Use alternating pairs or a balanced set of three builds. Retain failed attempts in the manifest.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$Control,
    [Parameter(Mandatory)][string]$Candidate,
    [string]$Profile = 'all15',
    [ValidateSet(2,3)][int]$BlockSize = 2,
    [string]$Csv = 'artifacts/benchmarks/measurements.csv'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'MatchedEstimate.ps1')
$rows = @(Import-Csv -LiteralPath $Csv | Where-Object {
    $_.Scenario -eq $Scenario -and $_.Profile -eq $Profile -and $_.Trace -eq 'False'
} | Sort-Object { [int]$_.Order })
if (!$rows.Count -or $rows.Count % $BlockSize -or $Control -eq $Candidate -or
    @($rows.Label | Sort-Object -Unique).Count -ne $BlockSize) { throw 'Expected complete matched blocks.' }
if ($Scenario -eq 'warm' -and @($rows | Group-Object { $_.WaitForForeground -eq 'True' }).Count -gt 1) {
    throw 'Keep the foreground observation method constant throughout a keyboard comparison.'
}
foreach ($label in ($rows.Label | Sort-Object -Unique)) {
    if (@($rows | Where-Object Label -eq $label | Select-Object -ExpandProperty Build -Unique).Count -ne 1) {
        throw 'Expected one build identity per label.'
    }
}
$pairs = for ($i = 0; $i -lt $rows.Count; $i += $BlockSize) {
    $block = $rows[$i..($i + $BlockSize - 1)]
    if ($block.Label -notcontains $Control -or $block.Label -notcontains $Candidate -or
        @($block.Label | Sort-Object -Unique).Count -ne $BlockSize) { throw 'Unmatched block. Check the manifest.' }
    for ($slot = 1; $slot -lt $BlockSize; $slot++) {
        if ([int]$block[$slot].Order -ne ($slot + [int]$block[0].Order)) { throw 'Nonconsecutive run order in block.' }
    }
    if ($block | Where-Object { $_.Outcome -ne 'success' -or [int]$_.Unreadable -or [int]$_.Ambiguous }) {
        Write-Warning "Excluded incomplete block beginning with run $($block[0].Order)"
        continue
    }
    [pscustomobject]@{ Baseline = $block | Where-Object Label -eq $Control; Test = $block | Where-Object Label -eq $Candidate }
}
if (@($pairs).Count -lt 2) { throw 'At least two usable pairs are required.' }
foreach ($metric in 'VisibleMs','ContentMs','InteractiveMs','ShutdownMs','LaunchPeakBytes','IdlePrivateWsBytes','IdleCommitBytes','IdleCpuPct') {
    if ($pairs | Where-Object { [string]::IsNullOrEmpty($_.Baseline.$metric) -or [string]::IsNullOrEmpty($_.Test.$metric) }) { continue }
    $timing = $metric.EndsWith('Ms')
    if ($metric.StartsWith('Idle') -and ($pairs | Where-Object { $_.Baseline.IdleVerified -ne 'True' -or $_.Test.IdleVerified -ne 'True' })) { continue }
    $estimate = Get-PairedEstimate $pairs $metric
    [pscustomobject]@{
        Scenario = $Scenario
        Profile = $Profile
        Control = $Control
        Candidate = $Candidate
        Metric = $metric
        Pairs = $estimate.Pairs
        Unit = if ($timing) { 'ms' } elseif ($metric.EndsWith('Bytes')) { 'bytes' } else { 'percentage points' }
        Saved = [Math]::Round($estimate.Saved, 4)
        SavedPct = $estimate.SavedPct
        Low95 = [Math]::Round($estimate.Low95, 4)
        High95 = [Math]::Round($estimate.High95, 4)
        SavedMs = if ($timing) { [Math]::Round($estimate.Saved, 2) }
        Low95Ms = if ($timing) { [Math]::Round($estimate.Low95, 2) }
        High95Ms = if ($timing) { [Math]::Round($estimate.High95, 2) }
    }
}
