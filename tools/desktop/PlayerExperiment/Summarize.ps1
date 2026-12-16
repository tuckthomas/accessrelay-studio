#Requires -Version 7.5
param([Parameter(Mandatory)][string]$Csv, [Parameter(Mandatory)][string]$OutputCsv)
$ErrorActionPreference = 'Stop'
$rows = @(Import-Csv -LiteralPath $Csv)
if (!$rows.Count -or ($rows | Where-Object { $_.ExitCode -ne '0' -or $_.WindowNameVerified -ne 'True' -or ![int]$_.RenderedFrames }) -or
    @($rows.MediaSha256 | Sort-Object -Unique).Count -ne 1) { throw 'Invalid results or different media.' }
foreach ($mode in 'jit','aot') {
    if (@($rows | Where-Object Mode -eq $mode | Select-Object -ExpandProperty ExeSha256 -Unique).Count -ne 1) { throw 'Unexpected executable change.' }
}
$pairs = @($rows | Group-Object Pair)
foreach ($pair in $pairs) {
    if ($pair.Count -ne 2 -or 'jit' -notin $pair.Group.Mode -or 'aot' -notin $pair.Group.Mode -or
        $pair.Group[0].Mode -ne $(if ([int]$pair.Name % 2) { 'jit' } else { 'aot' })) { throw 'Incomplete or incorrectly ordered pair.' }
}
function Get-Median([double[]]$Values) {
    [Array]::Sort($Values)
    ($Values[[math]::Floor(($Values.Count-1)/2)] + $Values[[math]::Floor($Values.Count/2)])/2
}
$summary = foreach ($metric in 'ManagedEntryMs','WindowMs','ObservedWindowMs','HomePrivateBytes','HomeCommitBytes','ReceiverMs',
    'SenderMs','SdpMs','IceMs','HandshakeMs','VideoMs','AudioMs','LaunchToPlayingMs','PlayingPrivateBytes','PlayingCommitBytes','ReleaseToExitMs') {
    $a = [double[]]@(($rows | Where-Object Mode -eq 'jit').$metric)
    $b = [double[]]@(($rows | Where-Object Mode -eq 'aot').$metric)
    $delta = [double[]]@(foreach ($pair in $pairs) {
        [double]($pair.Group | Where-Object Mode -eq 'jit').$metric - [double]($pair.Group | Where-Object Mode -eq 'aot').$metric
    })
    $random = [Random]::new(53)
    $distribution = [double[]]@(for ($k=0; $k -lt 5000; $k++) {
        $draw = [double[]]::new($delta.Count)
        for ($j=0; $j -lt $draw.Length; $j++) { $draw[$j] = $delta[$random.Next($delta.Count)] }
        Get-Median $draw
    })
    [Array]::Sort($distribution)
    $p95 = [math]::Ceiling(0.95*$pairs.Count)-1
    [pscustomobject]@{
        Metric=$metric; Pairs=$pairs.Count
        JitMedian=Get-Median $a; JitP95=$a[$p95]; JitMinimum=$a[0]; JitMaximum=$a[-1]
        AotMedian=Get-Median $b; AotP95=$b[$p95]; AotMinimum=$b[0]; AotMaximum=$b[-1]
        PairedMedianSaved=Get-Median $delta; Lower95=$distribution[124]; Upper95=$distribution[4874]
    }
}
$summary | Export-Csv -NoTypeInformation -LiteralPath $OutputCsv
$summary | Where-Object Metric -in 'WindowMs','VideoMs','LaunchToPlayingMs','PlayingPrivateBytes' |
    Select-Object Metric,JitMedian,AotMedian,PairedMedianSaved,Lower95,Upper95
