#Requires -Version 7.5
# Reduce to a fixed allowlist. Do not export the initial process list, user data, bridge payloads or filenames.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][string]$Prefix,
    [ValidateRange(0,10)][int]$Pairs = 0
)
$ErrorActionPreference = 'Stop'
$points = [Collections.Generic.List[object]]::new()
$results = [Collections.Generic.List[object]]::new()
$cadence = [Collections.Generic.List[object]]::new()
function Get-Metric([object[]]$Rows, [string]$Key, [double]$Fraction = .5) {
    $values = [double[]]@($Rows.$Key | Where-Object { $null -ne $_ -and "$_" -ne '' })
    if (!$values.Count) { return $null }
    [array]::Sort($values)
    if ($Fraction -eq .5) { return [math]::Round(($values[[math]::Floor(($values.Count-1)/2)] + $values[[math]::Floor($values.Count/2)])/2,4) }
    [math]::Round($values[[math]::Ceiling($Fraction * $values.Count)-1],4)
}
function Get-RowAt([object[]]$Rows, [double]$Ms, [ref]$Index) {
    # Match each media report to at most one nearby external measurement.
    # UI transitions occasionally cause late or bunched bridge samples.
    $candidate = $Index.Value + 1
    while ($candidate + 1 -lt $Rows.Count -and
        [math]::Abs($Rows[$candidate + 1].Ms - $Ms) -lt [math]::Abs($Rows[$candidate].Ms - $Ms)) { $candidate++ }
    if ($candidate -lt $Rows.Count -and [math]::Abs($Ms - $Rows[$candidate].Ms) -le 750) {
        $Index.Value = $candidate
        return $Rows[$candidate]
    }
}
foreach ($file in Get-ChildItem -LiteralPath $Directory -File -Filter '*.json' | Sort-Object Name) {
    $run = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -DateKind Utc
    if ($run.Failure -or $run.Residual.Count -or $run.ExitCode -ne 0 -or $run.Ambiguous.Count -or $run.Unreadable.Count -or
        @($run.Processes | Where-Object { $null -eq $_.ExitCode -or $_.ExitCode -ne 0 }).Count) {
        if ($Pairs) { throw "Trial $($run.Order) was not a clean exit. Keep the attempt and inspect the batch." }
        Write-Warning "Excluded run $($run.Order) $($run.Failure). Review exit and ownership."
        continue
    }
    $stem = Join-Path $Directory $file.BaseName
    $events = @(Get-Content -LiteralPath "$stem-playback.jsonl" | ForEach-Object { ConvertFrom-Json $_ -DateKind Utc })
    $stats = @($events | Where-Object stage -eq 'sample')
    if (!$stats.Count -or $events[-1].stage -ne 'stopped' -or
        @($stats | Where-Object { $_.output -or $_.controller -or $_.inputChanges -or $_.releases -or $_.width -ne 1920 -or $_.height -ne 1080 }).Count) {
        throw "Ineligible local workload at $($run.Order)"
    }
    $surface = ($events | Where-Object stage -eq 'surface').surface
    if ($Pairs) {
        $index = $results.Count
        $expected = @('auto','cpu','cpu','auto')[$index % 4]
        $expectedConversion = if ($expected -eq 'cpu') { 'CPU' } else { 'D3D12 GPU' }
        if ($run.Label -ne $expected -or $run.Order -ne $index + 1 -or $stats.Count -ne 601 -or
            $stats[0].i -ne 0 -or $stats[-1].i -ne 600 -or $stats[-1].elapsedMs -lt 600000 -or
            $surface -ne 'canvas' -or 'viewer-sharing' -notin $events.stage -or 'restored-sharing' -notin $events.stage -or
            'cut' -in $events.stage -or $stats[-1].recordedFrames -le 0 -or !$stats[-1].finalized -or
            @($stats | Where-Object { $_.conversion -ne $expectedConversion }).Count) {
            throw "Unmatched route, recording, preview or duration in trial $($run.Order)."
        }
        for ($index = 0; $index -lt $stats.Count; $index++) {
            if ($stats[$index].i -ne $index) { throw 'Nonconsecutive media observation.' }
        }
    }
    $first = $null
    $connection = 0
    $trace = Get-Content -LiteralPath "$stem.jsonl" | Where-Object { $_.Contains('"xbox.cadence"') } |
        ForEach-Object { ConvertFrom-Json $_ -DateKind Utc }
    foreach ($item in $trace) {
        $v = $item.details
        if ($v.stages.receiver) { $connection++ }
        if (!$first) { $first = $v }
        $cadence.Add([pscustomobject]@{
            Trial=$run.Order; Route=$run.Label; Session=$connection; Ms=[math]::Round(($item.utc-$run.Utc).TotalMilliseconds,2)
            VideoCount=$v.video.Intervals; VideoP50=$v.video.MedianMs; VideoP95=$v.video.P95Ms; VideoMax=$v.video.MaxMs
            VideoOver50=$v.video.Over50Ms; VideoOverflow=$v.video.Overflow
            AudioCount=$v.audio.Intervals; AudioP50=$v.audio.MedianMs; AudioP95=$v.audio.P95Ms; AudioMax=$v.audio.MaxMs
            AudioOver50=$v.audio.Over50Ms; AudioOverflow=$v.audio.Overflow; LatestPtsDeltaMs=$v.latestPtsDeltaMs
        })
    }
    if ($Pairs -and ($connection -ne 1 -or !$first.FirstRenderedMs -or !$first.audio.FirstMs -or !$first.video.FirstMs)) {
        throw "Missing timing or duplicate connection in trial $($run.Order)."
    }
    $cpu = @($run.Samples | Where-Object Phase -eq 'workload')
    $gpu = @($run.AdapterSamples | Where-Object Phase -eq 'workload')
    $c = -1; $g = -1
    foreach ($entry in $stats) {
        $ms = ($entry.utc - $run.Utc).TotalMilliseconds
        $p = Get-RowAt $cpu $ms ([ref]$c)
        $a = Get-RowAt $gpu $ms ([ref]$g)
        $pct = if ($p -and $c -gt 0) {
            $previous = $cpu[$c-1]
            [math]::Round(100 * ($p.CpuTicks-$previous.CpuTicks) / (10000 * ($p.Ms-$previous.Ms) * $run.LogicalCpus),5)
        }
        $points.Add([pscustomobject]@{
            Trial=$run.Order; Route=$run.Label; Phase=$entry.phase; Second=$entry.i; Ms=[math]::Round($ms,2)
            SampleMs=$p.Ms; Processes=$p.Count; CpuPct=$pct; PrivateBytes=$p.PrivateWs; CommitBytes=$p.PrivateCommit
            DedicatedBytes=$a.DedicatedBytes; SharedBytes=$a.SharedBytes; GpuMaxPct=$a.BusiestEnginePercent
            DecodePct=$a.DecodePercent; EncodePct=$a.EncodePercent; ThreeDPct=$a.ThreeDPercent; CopyPct=$a.CopyPercent
            Rendered=$entry.rendered; Audio=$entry.buffers; Decoder=$entry.decoder; Conversion=$entry.conversion
            SurfaceMemory=$entry.memory; RenderDrops=$entry.renderDrops; DecoderDrops=$entry.decoderDrops
            PacketLoss=$entry.lost; LossPct=$entry.loss; DecodedFps=$entry.fps; DecodeMs=$entry.decodeMs; JitterMs=$entry.jitterMs
            BufferMs=$entry.bufferMs; RttMs=$entry.rttMs; Observations=$entry.captureFrames; Replaced=$entry.droppedObservations
            AgeP95Ms=$entry.frameAgeP95; ProcessingP95Ms=$entry.processingP95; ReadbackP95Ms=$entry.readbackP95
            MissedDeadlines=$entry.deadlines; Releases=$entry.releases; InputChanges=$entry.inputChanges; Armed=$entry.output
            Recorded=$entry.recordedFrames; Skipped=$entry.lostRecording; Finalized=$entry.finalized
        })
    }
    $connect = @($events | Where-Object stage -eq 'connect')[0]
    $handshake = @($events | Where-Object stage -eq 'handshake')[0]
    $at = ($connect.utc-$run.Utc).TotalMilliseconds
    # The receiver starts after the command and is authorized before the
    # command returns. The unobserved dispatch time lies within that slack.
    $slack = if ($first.stages.authorized -and $handshake.elapsedMs) {
        $handshake.elapsedMs - $first.stages.authorized
    }
    if ($Pairs -and ($null -eq $slack -or $slack -lt 0)) { throw 'Inconsistent connection clocks.' }
    $results.Add([pscustomobject]@{
        Trial=$run.Order; Route=$run.Label; Seconds=$stats[-1].i; Surface=$surface; HomeMs=$run.ContentMs
        RunId=$run.Id; Build=$run.Build; Profile=$run.Profile; StartedUtc=$run.Utc.ToString('O')
        Processes=$run.Processes.Count; HostAfterCloseMs=($run.HostExitMs-$run.CloseMs); WindowAfterCloseMs=($run.WindowGoneMs-$run.CloseMs)
        OpenPageMs=($events | Where-Object stage -eq 'live-gameplay').elapsedMs
        PageToListMs=($events | Where-Object stage -eq 'console').elapsedMs
        ConnectAtMs=$at; HandshakeMs=$handshake.elapsedMs
        LaunchToRenderCheckMinMs=if ($first.FirstRenderedMs) { $at+$first.FirstRenderedMs }
        LaunchToRenderCheckMaxMs=if ($first.FirstRenderedMs -and $null -ne $slack) { $at+$first.FirstRenderedMs+$slack }
        InitializedMs=$first.stages.initialized; ConversionMs=$first.stages.conversion; ParsedMs=$first.stages.parsed
        DevicesMs=$first.stages.devices; ReceiverMs=$first.stages.receiver; ProvisionedMs=$first.stages.provisioned
        OfferMs=$first.stages.offer; AnswerMs=$first.stages.answer; CandidatesMs=$first.stages.candidates; AuthorizedMs=$first.stages.authorized
        DecodedVideoMs=$first.video.FirstMs; DecodedAudioMs=$first.audio.FirstMs; FirstRenderedMs=$first.FirstRenderedMs
        ReportedMs=@($events | Where-Object stage -eq 'reported')[0].elapsedMs
        Frames=$stats[-1].rendered; AudioBuffers=$stats[-1].buffers; Observations=$stats[-1].captureFrames
        Replaced=$stats[-1].droppedObservations; RenderDrops=$stats[-1].renderDrops; PacketsLost=$stats[-1].lost
        Recorded=(Get-Metric $stats recordedFrames 1); Skipped=(Get-Metric $stats lostRecording 1)
        PeakPrivateBytes=Get-Metric $cpu PrivateWs 1; PeakCommitBytes=Get-Metric $cpu PrivateCommit 1
        DedicatedPeak=Get-Metric $gpu DedicatedBytes 1; SharedPeak=Get-Metric $gpu SharedBytes 1
        ShutdownMs=$run.ShutdownMs; Exit=$run.ExitCode; Residual=$run.Residual.Count
    })
}
if (!$points.Count) { throw 'No scored playback samples.' }
if ($Pairs -and ($results.Count -ne 2*$Pairs -or @($results.Build | Sort-Object -Unique).Count -ne 1 -or
    @($results.Profile | Sort-Object -Unique).Count -ne 1)) { throw 'Incomplete paired series or changed build or profile.' }
$results | Export-Csv -LiteralPath "$Prefix-trials.csv" -NoTypeInformation
$points | Export-Csv -LiteralPath "$Prefix-samples.csv" -NoTypeInformation
if ($cadence.Count) { $cadence | Export-Csv -LiteralPath "$Prefix-cadence.csv" -NoTypeInformation }
$summary = foreach ($group in $points | Group-Object Trial,Phase) {
    $p = $group.Group
    $o = [ordered]@{
        Trial=$p[0].Trial; Route=$p[0].Route; Phase=$p[0].Phase; Samples=$p.Count
        TreeMatches=@($p | Where-Object { $null -ne $_.CpuPct }).Count
        AdapterMatches=@($p | Where-Object { $null -ne $_.GpuMaxPct }).Count
    }
    foreach ($key in 'CpuPct','PrivateBytes','CommitBytes','DedicatedBytes','SharedBytes','GpuMaxPct','DecodedFps','DecodeMs',
        'JitterMs','RttMs','AgeP95Ms','ProcessingP95Ms','ReadbackP95Ms') {
        $o[$key] = Get-Metric $p $key
        $o[$key+'P95'] = Get-Metric $p $key .95
    }
    [pscustomobject]$o
}
$summary | Export-Csv -LiteralPath "$Prefix-phases.csv" -NoTypeInformation
if ($Pairs -ge 2) {
    . (Join-Path $PSScriptRoot 'MatchedEstimate.ps1')
    # Never count seconds, moving p95s or individual frames as independent runs.
    $difference = foreach ($phase in 'whole','playback','capture','record','capture-after','detached','reattached') {
        $whole = $phase -eq 'whole'
        $data = if ($whole) { $results } else { $summary | Where-Object Phase -eq $phase }
        $ordered = @($data | Sort-Object Trial)
        if ($ordered.Count -ne 2 * $Pairs) { throw "Incomplete phase $phase." }
        $blocks = for ($i = 0; $i -lt $ordered.Count; $i += 2) {
            $pair = $ordered[$i..($i+1)]
            if ($pair[0].Trial -ne $i + 1 -or $pair[1].Trial -ne $i + 2 -or
                'auto' -notin $pair.Route -or 'cpu' -notin $pair.Route) { throw "Invalid pair for $phase." }
            [pscustomobject]@{ Baseline = $pair | Where-Object Route -eq cpu; Test = $pair | Where-Object Route -eq auto }
        }
        $fields = if ($whole) {
            'OpenPageMs','PageToListMs','FirstRenderedMs','DecodedAudioMs','PeakPrivateBytes','PeakCommitBytes','ShutdownMs'
        } else {
            'CpuPct','GpuMaxPct','PrivateBytes','CommitBytes','ReadbackP95Ms','ProcessingP95Ms','AgeP95Ms','DecodeMs','JitterMs'
        }
        foreach ($field in $fields) {
            $estimate = Get-PairedEstimate $blocks $field
            if (!$estimate) { continue }
            [pscustomobject]@{
                Phase=$phase; Metric=$field; Pairs=$estimate.Pairs
                ControlCpu=$estimate.ControlMedian; CandidateAuto=$estimate.CandidateMedian
                CpuMinusAuto=[math]::Round($estimate.Saved,4); SavedPct=$estimate.SavedPct
                Low95=[math]::Round($estimate.Low95,4); High95=[math]::Round($estimate.High95,4)
            }
        }
    }
    $difference | Export-Csv -LiteralPath "$Prefix-pairs.csv" -NoTypeInformation
}
$results | Select-Object Trial,Route,Seconds,Surface,Frames,Replaced,RenderDrops,Recorded,Skipped,PeakPrivateBytes,ShutdownMs
