#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
$rows = [Collections.Generic.List[object]]::new()
$review = [Collections.Generic.List[object]]::new()
foreach ($file in Get-ChildItem -LiteralPath $Directory -Filter '*.json' -File | Sort-Object Name) {
    $run = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
    if ($run.Failure) { Write-Warning "Attempt $($run.Order) excluded, $($run.Failure), $($run.KeyCount) keys"; continue }
    $events = if ($run.ScopedKeyboard) { $run.ScopedCalibration } else { $run.Calibration }
    if ($events.Count -ne 30 -or $run.KeyCount -ne 30 -or $run.TimerHz -le 0) { throw 'Incomplete focus calibration.' }
    $frames = Import-Csv -LiteralPath (Join-Path $Directory ($file.BaseName + '-frames.csv'))
    $hz = $run.TimerHz
    $first = $events[0].KeyTicks
    function ConvertTo-RelativeMs([long]$Base,[long]$Value) { [math]::Round(1000 * ($Value - $Base) / $hz,4) }
    $lastTick = 0L
    foreach ($frame in $frames) {
        $tick = [long]$frame.CompositorTicks
        if ($tick -le $lastTick -or [long]$frame.CheckedTicks -lt [long]$frame.ReceiptTicks) { throw 'Unexpected compositor clock.' }
        $lastTick = $tick
        $review.Add([pscustomobject]@{
            Run=$run.Order; Sequence=$frame.Sequence; SinceFirstKeyMs=ConvertTo-RelativeMs $first $tick
            ReceiptMinusCompositorMs=ConvertTo-RelativeMs $tick $frame.ReceiptTicks
            CheckMs=ConvertTo-RelativeMs $frame.ReceiptTicks $frame.CheckedTicks
            MatchedPixels=$frame.Matches; Center=$frame.Center
        })
    }
    for ($i = 0; $i -lt $events.Count; ++$i) {
        $e = $events[$i]
        $key = $e.KeyTicks
        $next = if ($i -lt $events.Count - 1) { $events[$i+1].KeyTicks } else { [long]::MaxValue }
        $before = $frames | Where-Object { [long]$_.CompositorTicks -lt $key } | Select-Object -Last 1
        $after = $frames | Where-Object { [long]$_.CompositorTicks -ge $key -and [long]$_.CompositorTicks -lt $next -and
            $_.Center -eq '1' -and [int]$_.Matches -ge 9 } | Select-Object -First 1
        if (!$before -or $before.Matches -ne '0' -or !$after) { throw "No distinct outline for $($e.Attempt)" }
        $rows.Add([pscustomobject]@{
            Run=$run.Order; Action=$e.Attempt; KeyMs=ConvertTo-RelativeMs $first $key
            Source=if ($run.ScopedKeyboard) { 'isolated browser' } else { 'foreground' }
            Frame=$after.Sequence; ReceiptMs=ConvertTo-RelativeMs $key $after.ReceiptTicks
            CompositorMs=ConvertTo-RelativeMs $key $after.CompositorTicks
            ContentLookupMs=$e.ContentLookupMs; FocusCheckMs=$e.FocusCheckMs
            UiaFocused=if ($run.ScopedKeyboard) { $e.UiaFocused } else { $true }
            DriverRoundTripMs=$e.PipeMs
            DomObservedMs=if ($run.ScopedKeyboard) { ConvertTo-RelativeMs $key $e.DomTicks }
            AccessibleMs=if (!$run.ScopedKeyboard) { ConvertTo-RelativeMs $key $e.AccessibleTicks }
            OutlineMs=if (!$run.ScopedKeyboard) { ConvertTo-RelativeMs $key $e.OutlineTicks }
        })
    }
}
if (!$rows.Count) { throw 'No successful calibrations.' }
$rows | Export-Csv -LiteralPath "$Destination-focus.csv" -NoTypeInformation
$review | Export-Csv -LiteralPath "$Destination-frames.csv" -NoTypeInformation
"Confirmed $($rows.Count) changes in $($review.Count) frames. UIA focus present for $(@($rows | Where-Object UiaFocused).Count)."
foreach ($field in 'CompositorMs','ReceiptMs','ContentLookupMs','FocusCheckMs','DriverRoundTripMs','DomObservedMs','AccessibleMs','OutlineMs','ReceiptMinusCompositorMs','CheckMs') {
    $source = if ($field -in 'ReceiptMinusCompositorMs','CheckMs') { $review } else { $rows }
    $values = @($source.$field | Where-Object { $null -ne $_ } | Sort-Object)
    if (!$values.Count) { continue }
    $median = ($values[[math]::Floor(($values.Count-1)/2)] + $values[[math]::Floor($values.Count/2)])/2
    "$field $median / $($values[[math]::Ceiling($values.Count*0.95)-1]) ms"
}
