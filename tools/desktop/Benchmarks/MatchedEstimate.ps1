# Resample complete blocks. All values for one block, including a whole playback session,
# stay together. Seed and nearest-rank endpoints match the original startup comparison.
function Get-PairMedian([double[]]$Values) {
    [Array]::Sort($Values)
    return ($Values[[Math]::Floor(($Values.Length - 1) / 2)] + $Values[[Math]::Floor($Values.Length / 2)]) / 2
}
function Get-PairedEstimate([object[]]$Pairs, [string]$Metric) {
    if ($Pairs.Count -lt 2) { throw 'At least two blocks are required.' }
    if ($Pairs | Where-Object { [string]::IsNullOrEmpty($_.Baseline.$Metric) -or [string]::IsNullOrEmpty($_.Test.$Metric) }) { return }
    $delta = [double[]]@($pairs | ForEach-Object { [double]$_.Baseline.$metric - [double]$_.Test.$metric })
    $savings = [double[]]@($pairs | Where-Object { [double]$_.Baseline.$metric -gt 0 } |
        ForEach-Object { 100 * (1 - [double]$_.Test.$metric / [double]$_.Baseline.$metric) })
    $random = [Random]::new(53)
    $distribution = [double[]]@(for ($k = 0; $k -lt 5000; $k++) {
        $draw = [double[]]::new($delta.Length)
        for ($j = 0; $j -lt $delta.Length; $j++) { $draw[$j] = $delta[$random.Next($delta.Length)] }
        Get-PairMedian $draw
    })
    [Array]::Sort($distribution)
    [pscustomobject]@{
        Pairs = $delta.Count
        ControlMedian = [math]::Round((Get-PairMedian $Pairs.Baseline.$Metric), 4)
        CandidateMedian = [math]::Round((Get-PairMedian $Pairs.Test.$Metric), 4)
        Saved = Get-PairMedian $delta
        SavedPct = if ($savings.Count -eq $delta.Count) { [Math]::Round((Get-PairMedian $savings), 2) }
        Low95 = $distribution[124]
        High95 = $distribution[4874]
    }
}
