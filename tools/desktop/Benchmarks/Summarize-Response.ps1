#Requires -Version 7.5
# Use on the measurement PC so Stopwatch.Frequency matches the capture clock.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory,[Parameter(Mandatory)][string]$Prefix)
$ErrorActionPreference = 'Stop'
$freq = [Diagnostics.Stopwatch]::Frequency
function Get-Milliseconds([long]$first,[long]$last) { [math]::Round(1000 * ($last - $first) / $freq,4) }
function Get-Percentile([double[]]$values,[double]$fraction) {
    [array]::Sort($values)
    if (!$values.Count) { throw 'No observation intervals.' }
    if ($fraction -eq .5) {
        return [math]::Round(($values[[math]::Floor(($values.Count-1)/2)] + $values[[math]::Floor($values.Count/2)])/2,4)
    }
    $values[[math]::Ceiling($fraction*$values.Count)-1]
}
$all = [Collections.Generic.List[object]]::new()
$observations = [Collections.Generic.List[object]]::new()
$summary = foreach ($trial in Get-ChildItem -LiteralPath $Directory -Directory | Sort-Object Name) {
    if ($trial.Name -notmatch '^([0-9]+)-(full|native|jit|aot)$') { throw 'Unexpected trial directory.' }
    $number = [int]$Matches[1]; $mode = $Matches[2]
    $path = Join-Path $trial.FullName 'profile'
    if ($mode -in 'full','native') { $path = Join-Path $path 'Response' }
    $send = @(Import-Csv -LiteralPath "$path/dispatch.csv")
    $receive = @(Import-Csv -LiteralPath "$path/received.csv")
    $frames = @(Import-Csv -LiteralPath "$path/frames.csv")
    if ($send.Count -ne 30 -or $receive.Count -ne 30 -or $frames.Count -lt 31 -or $frames[0].Choice -ne '0' -or
        !(Test-Path -LiteralPath "$path/dispatch.done")) { throw "Incomplete evidence for $mode." }
    $origin = [long]$send[0].StartTicks
    $intervals = [Collections.Generic.List[double]]::new()
    $changes = [Collections.Generic.List[object]]::new()
    $offsets = [Collections.Generic.List[double]]::new()
    $last = $null; $lastFrame = $null; $missed = 0
    foreach ($f in $frames) {
        # Windows Graphics Capture can report a compositor time ahead of local receipt.
        # Preserve that signed difference. Require both independent series to increase.
        if ($f.Choice -notin '-1','0','1' -or [long]$f.Sequence -le 0 -or [long]$f.CompositorTicks -le 0 -or
            [long]$f.ReceiptTicks -le 0 -or [long]$f.CheckedTicks -lt [long]$f.ReceiptTicks -or
            ($lastFrame -and ([long]$f.Sequence -le [long]$lastFrame.Sequence -or
                [long]$f.ReceiptTicks -le [long]$lastFrame.ReceiptTicks -or
                [long]$f.CheckedTicks -le [long]$lastFrame.CheckedTicks))) {
            throw 'Missing or out-of-order response frame.'
        }
        $offsets.Add((Get-Milliseconds $f.CompositorTicks $f.ReceiptTicks))
        $observations.Add([pscustomobject]@{
            Trial=$number; Mode=$mode; Sequence=[long]$f.Sequence; Choice=[int]$f.Choice
            CompositorMs=Get-Milliseconds $origin $f.CompositorTicks
            ReceiptMs=Get-Milliseconds $origin $f.ReceiptTicks
            CheckedMs=Get-Milliseconds $origin $f.CheckedTicks
        })
        if ($lastFrame) {
            $dt = Get-Milliseconds $lastFrame.CompositorTicks $f.CompositorTicks
            if ($dt -le 0) { throw 'Invalid compositor order.' }
            $intervals.Add($dt)
            $missed += [long]$f.Sequence - [long]$lastFrame.Sequence - 1
        }
        $lastFrame = $f
        if ($f.Choice -eq '-1') { continue }
        if ($last -and $last.Choice -ne $f.Choice) {
            $i = $changes.Count
            $s = $send[$i]; $r = $receive[$i]
            if (!$s -or !$r -or [int]$s.Action -ne $i+1 -or [int]$r.Action -ne $i+1 -or
                [long]$s.StartTicks -le 0 -or [long]$s.AcceptedTicks -lt [long]$s.StartTicks -or
                [int]$f.Choice -ne (($i+1)%2) -or [long]$r.ReceivedTicks -lt [long]$s.StartTicks -or
                [long]$r.DecodedCueTicks -lt [long]$r.ReceivedTicks -or
                [long]$f.CompositorTicks -lt [long]$r.ReceivedTicks -or [long]$f.ReceiptTicks -lt [long]$r.ReceivedTicks -or
                [long]$s.ReleaseTicks -le [long]$s.AcceptedTicks -or
                ($i -lt 29 -and ([long]$f.CompositorTicks -ge [long]$send[$i+1].StartTicks -or
                    [long]$f.CheckedTicks -ge [long]$send[$i+1].StartTicks -or
                    [long]$r.DecodedCueTicks -ge [long]$send[$i+1].StartTicks -or
                    [long]$s.ReleaseTicks -ge [long]$send[$i+1].StartTicks))) {
                throw "Response has invalid order at trial $number action $($i+1)."
            }
            $row = [pscustomobject]@{
                Trial=$number; Mode=$mode; Action=$i+1; Choice=[int]$f.Choice
                StartMs=Get-Milliseconds $origin $s.StartTicks
                ChangedSequence=[long]$f.Sequence; PriorSequence=[long]$last.Sequence
                DispatchMs=Get-Milliseconds $s.StartTicks $s.AcceptedTicks
                LocalReceiveMs=Get-Milliseconds $s.StartTicks $r.ReceivedTicks
                VideoReturnMs=Get-Milliseconds $r.ReceivedTicks $f.CompositorTicks
                AudioDecodeMs=Get-Milliseconds $s.StartTicks $r.DecodedCueTicks
                VideoMinusAudioMs=Get-Milliseconds $r.DecodedCueTicks $f.CompositorTicks
                LastPreviousMs=Get-Milliseconds $s.StartTicks $last.CompositorTicks
                FirstChangedMs=Get-Milliseconds $s.StartTicks $f.CompositorTicks
                ObservationGapMs=Get-Milliseconds $last.CompositorTicks $f.CompositorTicks
                ReceiptMs=Get-Milliseconds $s.StartTicks $f.ReceiptTicks
                ReceiptMinusCompositorMs=Get-Milliseconds $f.CompositorTicks $f.ReceiptTicks
                ObservedMs=Get-Milliseconds $s.StartTicks $f.CheckedTicks
                ObserverWorkMs=Get-Milliseconds $f.ReceiptTicks $f.CheckedTicks
                NeutralMs=Get-Milliseconds $s.StartTicks $s.ReleaseTicks
                SkippedFrames=([long]$f.Sequence-[long]$last.Sequence-1)
            }
            $changes.Add($row); $all.Add($row)
        }
        $last = $f
    }
    if ($changes.Count -ne 30) { throw "Expected exactly 30 changes for $mode." }
    $duration = Get-Milliseconds $frames[0].CompositorTicks $frames[-1].CompositorTicks
    [pscustomobject]@{
        Trial=$number; Mode=$mode; Actions=$changes.Count; Observed=$frames.Count; Skipped=$missed
        Fps=[math]::Round(($frames.Count-1)*1000/$duration,3); Frequency=$freq
        ReceiptBeforeCompositor=@($offsets | Where-Object { $_ -lt 0 }).Count
        OffsetMin=($offsets | Measure-Object -Minimum).Minimum; OffsetMax=($offsets | Measure-Object -Maximum).Maximum
        OffsetP50=Get-Percentile $offsets.ToArray() .5; ReceiptP50=Get-Percentile $changes.ReceiptMs .5
        ObservedP50=Get-Percentile $changes.ObservedMs .5; ObservedP95=Get-Percentile $changes.ObservedMs .95
        FrameP50=Get-Percentile $intervals.ToArray() .5; FrameP95=Get-Percentile $intervals.ToArray() .95
        Median=Get-Percentile $changes.FirstChangedMs .5; P95=Get-Percentile $changes.FirstChangedMs .95
        Min=Get-Percentile $changes.FirstChangedMs .01; Max=Get-Percentile $changes.FirstChangedMs 1
        PriorMedian=Get-Percentile $changes.LastPreviousMs .5; Gap95=Get-Percentile $changes.ObservationGapMs .95
        AudioP50=Get-Percentile $changes.AudioDecodeMs .5; AudioP95=Get-Percentile $changes.AudioDecodeMs .95
        SkewP50=Get-Percentile $changes.VideoMinusAudioMs .5; SkewP95=Get-Percentile $changes.VideoMinusAudioMs .95
        LocalP50=Get-Percentile $changes.LocalReceiveMs .5; DispatchP50=Get-Percentile $changes.DispatchMs .5
    }
}
if (!$all.Count) { throw 'No response trials found.' }
$observations | Export-Csv -LiteralPath "$Prefix-frames.csv" -NoTypeInformation
$all | Export-Csv -LiteralPath "$Prefix-actions.csv" -NoTypeInformation
$summary | Export-Csv -LiteralPath "$Prefix-summary.csv" -NoTypeInformation
$summary | Select-Object Trial,Mode,Actions,Observed,Skipped,Fps,Median,P95,Gap95,LocalP50
