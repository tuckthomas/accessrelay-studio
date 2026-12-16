#Requires -Version 7.5
# Compare pre-audited fresh Xbox hosts with installed Studio. Keep package residency visible.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$XboxCsv,
    [Parameter(Mandatory)][string]$StudioCsv,
    [Parameter(Mandatory)][ValidateSet('warm','idle')][string]$Scenario,
    [Parameter(Mandatory)][ValidateRange(2,100)][int]$Blocks,
    [Parameter(Mandatory)][string]$InsidersVersion
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/MatchedEstimate.ps1"
$xbox = @(Import-Csv -LiteralPath $XboxCsv | Where-Object App -eq Xbox | Sort-Object { [int]$_.Order })
$studio = @(Import-Csv -LiteralPath $StudioCsv | Where-Object Label -eq full | Sort-Object { [int]$_.Order })
if ($xbox.Count -ne $Blocks -or $studio.Count -ne $Blocks -or
    @($studio | Group-Object Build).Count -ne 1 -or @($xbox | Group-Object Build).Count -ne 1) {
    throw 'Each product requires the same number of runs and one build.'
}
$warm = $Scenario -eq 'warm'
$comparison = if ($warm) { 'fresh-host' } else { 'fresh-idle' }
$pairs = for ($i = 1; $i -le $Blocks; $i++) {
    $a = $xbox[$i - 1]
    $b = $studio[$i - 1]
    if ($a.Build -ne $InsidersVersion -or $a.Channel -ne 'insiders' -or $a.Label -ne 'insiders' -or
        $a.Profile -ne 'returning' -or $a.Scenario -ne $comparison -or $b.App -ne 'Studio' -or
        $b.Profile -ne 'all15' -or $b.Scenario -ne $Scenario -or $b.Outcome -ne 'success' -or [int]$b.Residual -or
        $a.Outcome -notin 'success','resident' -or [int]$a.Residual -ne [int]$a.PreExistingResidual) {
        throw "Check identities and exit status in block $i."
    }
    foreach ($row in $a,$b) {
        if ($row.Resume -ne 'False' -or $row.Trace -ne 'False' -or [int]$row.Ambiguous -or [int]$row.Unreadable -or
            [int]$row.NonzeroExits -or $row.ExitCode -ne '0' -or $row.BrowserExitCode -ne '0' -or
            !$row.HostExitedAfterMs -or !$row.LastNewExitAfterMs -or !$row.WindowGoneAfterMs -or
            ($warm -and ($row.InteractiveVerified -ne 'True' -or !$row.KeyMs -or $row.InputGuard)) -or
            (!$warm -and ($row.IdleVerified -ne 'True' -or [int]$row.IdleSamples -ne 120))) {
            throw "Invalid measurement at block $i."
        }
    }
    $before = [DateTimeOffset]::Parse($a.Utc) -lt [DateTimeOffset]::Parse($b.Utc)
    if ($before -ne [bool]($i % 2)) { throw "Check launch order in block $i." }
    if ($warm) {
        if ([int]$a.Order -ne 2 * $i - ($i % 2) -or [int]$b.Order -ne 2 * $i - 1 + ($i % 2) -or
            [int]$a.KeyCount -notin 1,2 -or [int]$b.KeyCount -ne 1 -or $b.WaitForForeground -ne 'True') {
            throw "Check keyboard method or order at block $i."
        }
    } elseif ([int]$a.Order -ne $i -or [math]::Ceiling([int]$b.Order / 3) -ne $i) {
        throw "Check idle rotation at block $i."
    }
    [pscustomobject]@{ Baseline=$a; Test=$b }
}
$metrics = if ($warm) { 'VisibleMs','ContentMs','InteractiveMs','LaunchPeakBytes','WindowGoneAfterMs','LastNewExitAfterMs' }
    else { 'IdlePrivateWsBytes','IdleCommitBytes','IdleCpuPct','LastNewExitAfterMs' }
foreach ($metric in $metrics) {
    $value = Get-PairedEstimate $pairs $metric
    if ($value.Pairs -ne $Blocks) { throw "Incomplete $metric data." }
    [pscustomobject]@{
        Metric=$metric
        Pairs=$Blocks
        XboxMedian=$value.ControlMedian
        StudioMedian=$value.CandidateMedian
        Saved=[math]::Round($value.Saved,4)
        SavedPct=$value.SavedPct
        Low95=[math]::Round($value.Low95,4)
        High95=[math]::Round($value.High95,4)
    }
}
