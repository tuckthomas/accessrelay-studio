#Requires -Version 5.1
# Run from the repository root. Never copy fixture data, file paths, device names or process IDs to a report.
[CmdletBinding()]
param(
    [string[]]$Directory = 'artifacts/benchmarks/runs',
    [string]$Csv = 'artifacts/benchmarks/measurements.csv',
    [string]$IdleCsv = 'artifacts/benchmarks/idle.csv',
    [string]$PagesCsv,
    [string]$StartupCsv,
    [string]$PresentationCsv
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/BenchmarkPaths.ps1"
function Get-Median([double[]]$Numbers) {
    if ($Numbers.Count) {
        [Array]::Sort($Numbers)
        ($Numbers[[Math]::Floor(($Numbers.Count - 1) / 2)] + $Numbers[[Math]::Floor($Numbers.Count / 2)]) / 2
    }
}
function Get-RoundedValue($Number) {
    if ($null -ne $Number) { [Math]::Round($Number, 4) }
}
$idleRows = [Collections.Generic.List[object]]::new()
$pageRows = [Collections.Generic.List[object]]::new()
$startupRows = [Collections.Generic.List[object]]::new()
$presentationRows = [Collections.Generic.List[object]]::new()
$rows = foreach ($file in Get-ChildItem -LiteralPath $Directory -Filter '*.json' -File | Sort-Object Name) {
    $r = ConvertFrom-BenchmarkJson (Get-Content -Raw -Encoding UTF8 -LiteralPath $file.FullName)
    if ($r.Id -ne $file.BaseName) { throw "Unexpected run file $($file.Name)" }
    if ($PagesCsv -and $r.Pages.Count) {
        $points = @($r.Samples | Where-Object Phase -eq 'pages')
        $index = 0
        $sequence = 0
        foreach ($visit in $r.Pages) {
            if ($visit.Page -notin 'Open Studio','Controller','Capture','Model Training','Audio & Captions','Add-ons',
                'Settings','Dashboard','Player Home','Settled') { throw 'Unexpected page label.' }
            $observed = $null
            if ($null -ne $visit.ElapsedMs -and $points.Count) {
                while ($index + 1 -lt $points.Count -and $points[$index + 1].Ms -le $visit.ElapsedMs) { $index++ }
                if ($points[$index].Ms -le $visit.ElapsedMs) { $observed = $points[$index] }
            }
            $pageRows.Add([pscustomobject]@{
                Id = $r.Id
                Sequence = ++$sequence
                Page = $visit.Page
                ElapsedMs = Get-RoundedValue $visit.ElapsedMs
                VisitMs = if ($visit.Page -ne 'Settled') { Get-RoundedValue $visit.Ms }
                HostHandles = $visit.HostHandles
                HostThreads = $visit.HostThreads
                PreviousSampleMs = Get-RoundedValue $observed.Ms
                Processes = $observed.Count
                PrivateCommitBytes = $observed.PrivateCommit
                PrivateWsBytes = $observed.PrivateWs
            })
        }
    }
    $idle = @($r.Samples | Where-Object Phase -eq 'idle')
    $start = $r.Samples | Where-Object Phase -eq 'idle-start'
    $startup = @($r.Samples | Where-Object Phase -eq 'launch')
    # Initial calibration did not capture browser exit codes. Exclude an early browser loss even on a clean host exit.
    $browser = $r.Processes | Where-Object Pid -eq $r.Browser
    $launched = @($r.Processes | Where-Object Owner -ne 'resident')
    $rechecked = $null -ne $r.HostExitMs -and $r.Samples.Count -gt 0 -and $r.Samples[-1].Ms -ge ($r.HostExitMs + 5000)
    $outcome = $r.Outcome
    if ($outcome -in 'success','resident','close-timeout' -and $browser -and $null -ne $browser.ExitMs -and
        ($browser.ExitMs -lt $r.CloseMs -or ($null -ne $browser.ExitCode -and $browser.ExitCode -ne 0) -or
         ($null -eq $browser.ExitCode -and $browser.ExitMs -lt ($r.HostExitMs - 1000)))) {
        $outcome = 'browser-exit'
    }
    if ($outcome -eq 'success' -and ($r.Unreadable.Count -or $r.Ambiguous.Count)) { $outcome = 'ownership-review' }
    if ($PresentationCsv -and $r.App -eq 'Studio') {
        foreach ($mode in 'visible','minimized','restored','detached','returned') {
            $points = @($r.Samples | Where-Object Phase -eq "mode-$mode")
            if (!$points.Count) { continue }
            $duration = $points[-1].Ms - $points[0].Ms
            $complete = $outcome -eq 'success' -and $points.Count -eq 7 -and $duration -gt 0 -and
                !@($points | Where-Object { $null -eq $_.PrivateWs -or $null -eq $_.PrivateCommit }).Count
            $presentationRows.Add([pscustomobject]@{
                Order = $r.Order
                Label = $r.Label
                Mode = $mode
                Outcome = $outcome
                Samples = $points.Count
                ElapsedMs = Get-RoundedValue $duration
                PrivateWsBytes = if ($complete) { Get-Median $points.PrivateWs }
                PrivateCommitBytes = if ($complete) { Get-Median $points.PrivateCommit }
                CpuPct = if ($complete) {
                    Get-RoundedValue (100 * ($points[-1].CpuTicks - $points[0].CpuTicks) / 10000 / $duration / $r.LogicalCpus)
                }
                Processes = if ($complete) { Get-Median ($points | ForEach-Object { $_.Count }) }
            })
        }
    }
    if ($StartupCsv -and $r.App -in 'Studio','Native') {
        # Keep launch, frame and input clocks explicit. Only extract fixed numeric events.
        $tracePath = [IO.Path]::ChangeExtension($file.FullName, '.jsonl')
        $events = @{}
        if ($r.Trace -and (Test-Path -LiteralPath $tracePath -PathType Leaf)) {
            foreach ($line in [IO.File]::ReadLines($tracePath)) {
                $phaseEvent = ConvertFrom-BenchmarkJson $line
                $stage = $phaseEvent.stage
                if ($stage -in 'webview.initialize','webview.preferences','webview.preferences.started',
                    'webview.preferences.applied','webview.preferences.deferred','webview.preferences.cancelled',
                    'desktop.firstFrame','home.frame' -and !$events.ContainsKey($stage)) {
                    $events[$stage] = $phaseEvent
                }
            }
        }
        $frame = $events['home.frame']
        $startupRows.Add([pscustomobject]@{
            Order = $r.Order
            App = $r.App
            Label = $r.Label
            Profile = $r.Profile
            Scenario = $r.Scenario
            Outcome = $outcome
            Trace = $r.Trace
            WebViewInitializeMs = Get-RoundedValue $events['webview.initialize'].details.elapsedMs
            PreferenceMigrationMs = Get-RoundedValue $events['webview.preferences'].details.elapsedMs
            MigrationOutcome = if ($events['webview.preferences.cancelled']) { 'cancelled' }
                elseif ($events['webview.preferences.deferred']) { 'deferred' }
                elseif ($events['webview.preferences.applied']) { 'applied' }
                elseif ($events['webview.preferences.started']) { 'unfinished' }
            SettingsCopied = $events['webview.preferences.applied'].details.copied
            InAppFirstFrameMs = Get-RoundedValue $events['desktop.firstFrame'].details.elapsedMs
            LaunchToFrameSignalMs = if ($frame) {
                Get-RoundedValue ([DateTimeOffset]::Parse($frame.utc) - [DateTimeOffset]::Parse($r.Utc)).TotalMilliseconds
            }
            LaunchToContentMs = Get-RoundedValue $r.ContentMs
            LaunchToKeyboardFocusMs = Get-RoundedValue $r.InteractiveMs
        })
    }
    # Never award a clean shutdown on the strength of an earlier phase.
    $clean = $outcome -eq 'success'
    # A documented close-to-tray can still provide a complete launch or idle trace.
    $usable = $clean -or ($r.App -eq 'Xbox' -and $outcome -in 'resident','close-timeout' -and
        $null -ne $r.WindowGoneMs -and $r.Residual.Count -gt 0 -and !$r.Unreadable.Count -and !$r.Ambiguous.Count -and
        (!$browser -or $null -eq $browser.ExitCode -or $browser.ExitCode -eq 0) -and
        ($null -eq $r.ExitCode -or $r.ExitCode -eq 0))
    # A watch-only measurement observes a running editor. No startup, input or exit is scored.
    $openIdle = $outcome -eq 'observed-open' -and $r.App -eq 'Studio' -and $r.Scenario -eq 'open-idle' -and
        !$r.Probe -and !$r.Trace -and !$r.Resume -and $r.Passive -and $r.Idle -and !$r.KeyCount -and $null -eq $r.CloseMs -and $null -eq $r.HostExitMs -and
        $null -eq $r.InteractiveMs -and $null -eq $r.ShutdownMs -and !$r.Unreadable.Count -and !$r.Ambiguous.Count -and
        $null -eq $r.ContentMs -and $null -eq $r.VisibleMs -and $null -eq $r.Failure -and $null -eq $r.ExitCode -and
        $browser -and $null -eq $browser.ExitMs -and ($r.Processes | Where-Object { $_.Pid -eq $r.Host -and $null -eq $_.ExitMs }) -and
        !($r.Processes | Where-Object { $null -ne $_.ExitCode -and $_.ExitCode -ne 0 })
    $validPoints = ($usable -or $openIdle) -and $idle.Count -gt 0 -and $null -ne $start -and $start.Visible -and
        $null -ne $start.PrivateWs -and $idle[-1].Ms -gt $start.Ms -and
        !($idle | Where-Object { !$_.Visible -or $null -eq $_.PrivateWs -or $null -eq $_.PrivateCommit })
    $fullIdle = $validPoints -and $idle.Count -eq 120 -and !$r.Probe
    # Keep the older short diagnostic observations out of the full idle distribution.
    $shortProbe = $validPoints -and $idle.Count -eq 30 -and ($r.Probe -or
        ($null -eq $r.Probe -and $start.Ms - $r.ContentMs -lt 30000))
    if ($fullIdle) {
        foreach ($point in @($start) + $idle) {
            $idleRows.Add([pscustomobject]@{
                Id = $r.Id
                ElapsedMs = Get-RoundedValue ($point.Ms - $start.Ms)
                Foreground = $point.Foreground
                CpuTicks = $point.CpuTicks - $start.CpuTicks
                LogicalCpus = $r.LogicalCpus
                Count = $point.Count
                HostWsBytes = $point.HostWs
                ResidentWsBytes = $point.ResidentWs
                PrivateWsBytes = $point.PrivateWs
                PrivateCommitBytes = $point.PrivateCommit
            })
        }
    }
    [pscustomobject]@{
        Id = $r.Id
        Utc = $r.Utc
        Label = $r.Label
        App = $r.App
        Resume = [bool]$r.Resume
        Build = $r.Build
        StudioFingerprint = $r.StudioFingerprint
        RegisteredHost = $r.RegisteredHost
        HostImage = $r.HostImage
        Observer = if ($r.AccessibleHome) { Get-ObserverDigest $r.Action }
        XboxHelpers = if ($r.AccessibleHome) {
            (@($r.PreExisting | Where-Object Name -in 'XboxPcAppFT.exe','XboxPcTray.exe' | Sort-Object Name |
                ForEach-Object { $_.Name }) -join '+')
        }
        LabsRevision = $r.LabsRevision
        BootId = $r.BootId
        Attempt = $r.Attempt
        Passive = [bool]$r.Passive
        AccessibleHome = [bool]$r.AccessibleHome
        Channel = $r.Channel
        Profile = $r.Profile
        Scenario = $r.Scenario
        Order = $r.Order
        Trace = $r.Trace
        Outcome = $outcome
        InteractiveVerified = $usable -and $null -ne $r.InteractiveMs
        IdleVerified = $fullIdle
        ProcessStartMs = Get-RoundedValue $r.ProcessStartMs
        VisibleMs = Get-RoundedValue $r.VisibleMs
        ContentMs = Get-RoundedValue $r.ContentMs
        AccessibleReadyMs = Get-RoundedValue $r.AccessibleReadyMs
        WaitForForeground = [bool]$r.WaitForForeground
        ForegroundWaitMs = Get-RoundedValue $r.ForegroundWaitMs
        InputGuard = $r.InputGuard
        KeyMs = if ($null -ne $r.KeyMs) { Get-RoundedValue $r.KeyMs } else { Get-RoundedValue $r.TabMs }
        KeyCount = $r.KeyCount
        InteractiveMs = Get-RoundedValue $r.InteractiveMs
        LaunchPeakBytes = if ($usable) { ($startup | Measure-Object PrivateWs -Maximum).Maximum }
        IdleSamples = $idle.Count
        IdleStartForeground = if ($fullIdle) { $start.Foreground }
        IdleDurationMs = if ($fullIdle) { Get-RoundedValue ($idle[-1].Ms - $start.Ms) }
        IdleForegroundSamples = if ($fullIdle -and $null -ne $start.Foreground -and
            !($idle | Where-Object { $null -eq $_.Foreground })) { @($idle | Where-Object Foreground).Count }
        ProbePrivateWsBytes = if ($shortProbe) { Get-Median $idle.PrivateWs }
        ProbeCpuPct = if ($shortProbe) {
            Get-RoundedValue (100 * ($idle[-1].CpuTicks - $start.CpuTicks) / 10000 / ($idle[-1].Ms - $start.Ms) / $r.LogicalCpus)
        }
        IdlePrivateWsBytes = if ($fullIdle) { Get-Median $idle.PrivateWs }
        IdleHostWsBytes = if ($fullIdle) { Get-Median $idle.HostWs }
        IdleResidentWsBytes = if ($fullIdle -and $null -ne $start.ResidentWs) { Get-Median $idle.ResidentWs }
        IdleCommitBytes = if ($fullIdle) { Get-Median $idle.PrivateCommit }
        IdleCpuPct = if ($fullIdle) {
            Get-RoundedValue (100 * ($idle[-1].CpuTicks - $start.CpuTicks) / 10000 / ($idle[-1].Ms - $start.Ms) / $r.LogicalCpus)
        }
        HostExitMs = Get-RoundedValue $r.HostExitMs
        RecheckedAfterHostExit = $rechecked
        WindowGoneAfterMs = if ($null -ne $r.CloseMs -and $null -ne $r.WindowGoneMs) { Get-RoundedValue ($r.WindowGoneMs - $r.CloseMs) }
        HostExitedAfterMs = if ($null -ne $r.CloseMs -and $null -ne $r.HostExitMs) { Get-RoundedValue ($r.HostExitMs - $r.CloseMs) }
        LastNewExitAfterMs = if ($null -ne $r.CloseMs -and $null -ne $r.HostExitMs -and $launched.Count -and
            !($launched | Where-Object { $null -eq $_.ExitMs -or $_.ExitCode -ne 0 })) {
            Get-RoundedValue (($launched | Measure-Object ExitMs -Maximum).Maximum - $r.CloseMs)
        }
        ShutdownMs = Get-RoundedValue $r.ShutdownMs
        Processes = $r.Processes.Count
        NonzeroExits = @($r.Processes | Where-Object { $null -ne $_.ExitCode -and $_.ExitCode -ne 0 }).Count
        Residual = if ($null -ne $r.CloseMs -or $rechecked) { $r.Residual.Count }
        PreExistingResidual = @($r.Processes | Where-Object { $_.Owner -eq 'resident' -and $null -eq $_.ExitMs }).Count
        Unreadable = $r.Unreadable.Count
        Ambiguous = $r.Ambiguous.Count
        ExitCode = $r.ExitCode
        BrowserExitCode = $browser.ExitCode
        BrowserExitedAfterMs = if ($null -ne $browser.ExitMs -and $null -ne $r.CloseMs) { Get-RoundedValue ($browser.ExitMs - $r.CloseMs) }
    }
}
if (!$rows) { throw 'No runs found.' }
$rows | Export-Csv -NoTypeInformation -LiteralPath $Csv
if ($idleRows.Count) { $idleRows | Export-Csv -NoTypeInformation -LiteralPath $IdleCsv }
if ($PresentationCsv -and $presentationRows.Count) { $presentationRows | Export-Csv -NoTypeInformation -LiteralPath $PresentationCsv }
if ($StartupCsv -and $startupRows.Count) { $startupRows | Export-Csv -NoTypeInformation -LiteralPath $StartupCsv }
if ($PagesCsv -and $pageRows.Count) { $pageRows | Export-Csv -NoTypeInformation -LiteralPath $PagesCsv }
foreach ($group in $rows | Group-Object Build, Label, Profile, Scenario, Trace, AccessibleHome, StudioFingerprint, LabsRevision) {
    $success = @($group.Group | Where-Object Outcome -eq success)
    foreach ($metric in 'VisibleMs','ContentMs','AccessibleReadyMs','ForegroundWaitMs','InteractiveMs','LaunchPeakBytes','IdlePrivateWsBytes','IdleCommitBytes','IdleCpuPct','WindowGoneAfterMs','HostExitedAfterMs','LastNewExitAfterMs','ShutdownMs','Residual') {
        $valid = if ($metric -eq 'Residual') { $group.Group }
            elseif ($metric -eq 'ShutdownMs') { $success }
            else { $group.Group | Where-Object { $_.Outcome -eq 'success' -or $_.InteractiveVerified -or $_.IdleVerified } }
        $values = [double[]]@($valid | ForEach-Object { if ($null -ne $_.$metric) { $_.$metric } } | Sort-Object)
        if ($values.Count -eq 0) { continue }
        [pscustomobject]@{
            Label = $group.Group[0].Label
            Profile = $group.Group[0].Profile
            Build = $group.Group[0].Build
            StudioFingerprint = $group.Group[0].StudioFingerprint
            LabsRevision = $group.Group[0].LabsRevision
            AccessibleHome = $group.Group[0].AccessibleHome
            Scenario = $group.Group[0].Scenario
            Metric = $metric
            N = $values.Count
            FailedRuns = $group.Count - $values.Count
            Median = Get-RoundedValue (Get-Median $values)
            P95 = $values[[Math]::Ceiling(.95 * $values.Count) - 1]
            Low = $values[0]
            High = $values[-1]
        }
    }
}
