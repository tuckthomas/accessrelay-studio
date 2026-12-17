#Requires -Version 7.5
# Stress check only. Concurrent launches do not belong in the timing matrix.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Studio,
    [ValidateRange(1,20)][int]$Pairs = 6,
    [switch]$Prior,
    [switch]$Single,
    [switch]$ReuseProfile,
    [switch]$SharedProfile,
    [switch]$BrowserFallback,
    [ValidateRange(0,10000)][int[]]$FrameAgeMs,
    [string]$EvidenceRoot = (Join-Path $env:TEMP 'AccessRelay-StartupChecks')
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'VerificationWindow.ps1')
if ($Single -and $SharedProfile) { throw 'A shared profile requires two windows.' }
if ($BrowserFallback -and $Prior) { throw 'The fallback check requires the updated browser observer.' }
$useFrameAge = $PSBoundParameters.ContainsKey('FrameAgeMs')
if ($useFrameAge -and (!$Single -or $FrameAgeMs.Count -ne $Pairs)) {
    throw 'Supply one first-frame age per single-window trial.'
}
$exe = (Resolve-Path -LiteralPath $Studio).Path
$bin = Split-Path -Parent $exe
if ([IO.Path]::GetFileName($exe) -ine 'AccessRelayStudio.exe' -or
    (Test-Path -LiteralPath "$bin/Fixtures/bars-320x180.h264") -or
    ![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes("$bin/AccessRelayStudio.dll")).Contains('BenchmarkTrace')) {
    throw 'Supply a trusted production Studio build with isolated verification support.'
}
$root = (New-Item -ItemType Directory -Path (Join-Path $EvidenceRoot ([guid]::NewGuid().ToString('N')))).FullName
Write-Output "Local evidence in $root"
$version = (Get-FileHash -LiteralPath "$bin/AccessRelayStudio.dll").Hash
for ($pair = 1; $pair -le $Pairs; $pair++) {
    $apps = @()
    $helpers = @{}
    $owners = @{}
    $roles = @{}
    $failure = $null
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        $profile = if ($ReuseProfile) { 1 } else { $pair }
        $slots = if ($Single) { 1 } else { 1,2 }
        foreach ($slot in $slots) {
            if ($SharedProfile -and $slot -eq 2) {
                # The first window must own the browser before a second client attaches.
                while (!(Test-Path -LiteralPath $apps[0].Trace) -or
                    !(Select-String -LiteralPath $apps[0].Trace -SimpleMatch 'desktop.firstFrame' -Quiet)) {
                    if ($apps[0].App.HasExited -or $watch.Elapsed.TotalSeconds -ge 30) { throw 'First window failed.' }
                    Start-Sleep -Milliseconds 80
                }
            }
            $folder = if ($SharedProfile) { 'shared' } else { $slot }
            $fixture = (New-Item -ItemType Directory -Path "$root/$profile-$folder" -Force).FullName
            $trace = "$root/$pair-$slot.jsonl"
            $arguments = @('--ui-verification-data', ('"' + $fixture + '"'), '--ui-offline')
            if ($BrowserFallback) { $arguments += '--verify-browser-fallback' }
            $app = Start-Process -FilePath $exe -WorkingDirectory $bin -WindowStyle Hidden -PassThru -ArgumentList $arguments -Environment @{ACCESSRELAY_BENCHMARK_TRACE=$trace}
            $apps += [pscustomobject]@{ App=$app; Trace=$trace; Slot=$slot; Frame=$false; Queued=$false; Error=''; Requested=$false }
            $null = $app.Handle
        }
        foreach ($item in $apps) {
            $app = $item.App
            while (!$app.HasExited -and $watch.Elapsed.TotalSeconds -lt 30) {
                $app.Refresh()
                if ((Test-StudioVerificationHost $app) -and (Test-Path -LiteralPath $item.Trace) -and
                    (Select-String -LiteralPath $item.Trace -SimpleMatch 'desktop.firstFrame' -Quiet)) {
                    $item.Frame = $true
                    $item.Queued = Select-String -LiteralPath $item.Trace -SimpleMatch 'desktop.queued' -Quiet
                    break
                }
                Start-Sleep -Milliseconds 80
            }
            if (!$item.Frame) { $item.Error = 'startup' }
            elseif (!$Prior -and !$item.Queued) { $item.Error = 'missing-dispatch' }
        }
        # Pin only descendants of these two launches. Do not close other hosts or other browsers.
        $tree = @{}
        foreach ($item in $apps) {
            $tree[$item.App.Id] = $item.App.StartTime.ToUniversalTime()
            $owners[$item.App.Id] = $item
        }
        $rows = @(Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'" -Property ProcessId,ParentProcessId,CreationDate,CommandLine |
            Where-Object CreationDate | Sort-Object CreationDate)
        do {
            $before = $tree.Count
            foreach ($row in $rows) {
                $id = [int]$row.ProcessId
                $parent = [int]$row.ParentProcessId
                $born = $row.CreationDate.ToUniversalTime()
                if ($tree.ContainsKey($id) -or !$tree.ContainsKey($parent) -or $born -lt $tree[$parent]) { continue }
                $tree[$id] = $born
                $owners[$id] = if ($SharedProfile) { $apps[-1] } else { $owners[$parent] }
                $roles[$id] = if ($row.CommandLine -match '(?:^|\s)--type=([a-z-]+)\b') { $Matches[1] } else { 'browser' }
                $process = Get-Process -Id $id -ErrorAction SilentlyContinue
                if ($process -and $process.ProcessName -eq 'msedgewebview2' -and
                    [math]::Abs(($process.StartTime.ToUniversalTime() - $born).TotalMilliseconds) -lt 1) {
                    $null = $process.Handle
                    $helpers[$id] = $process
                }
            }
        } while ($before -lt $tree.Count)
        foreach ($item in $apps) {
            if ($SharedProfile -and $item.Slot -eq 2) {
                if (@($roles.Values | Where-Object { $_ -eq 'browser' }).Count -ne 1) { $item.Error = 'separate-browser' }
                continue
            }
            if ($item.Frame -and !$rows.Where({[int]$_.ParentProcessId -eq $item.App.Id -and $helpers.ContainsKey([int]$_.ProcessId)}).Count) {
                $item.Error = 'no-browser'
            }
        }
        if ($useFrameAge -and $apps[0].Frame) {
            # This is an experiment about the request time. It does not change
            # the clock from accepted close to the final process exit.
            $entry = Get-Content -LiteralPath $apps[0].Trace | ConvertFrom-Json |
                Where-Object stage -eq 'desktop.firstFrame' | Select-Object -First 1
            if (!$entry.ticks) { throw 'Missing first-frame timestamp.' }
            $elapsed = [Diagnostics.Stopwatch]::GetElapsedTime([long]$entry.ticks).TotalMilliseconds
            $left = $FrameAgeMs[$pair - 1] - $elapsed
            if ($left -gt 0) { Start-Sleep -Milliseconds ([math]::Ceiling($left)) }
        }
    } catch { $failure = $_ }
    finally {
        foreach ($item in $apps) {
            $p = $item.App
            $p.Refresh()
            if (!$p.HasExited -and (Test-StudioVerificationHost $p) -and $p.Path -eq $exe) {
                $item | Add-Member -NotePropertyName RequestedAt -NotePropertyValue ([datetime]::UtcNow)
                $item.Requested = $p.CloseMainWindow()
                if ($SharedProfile -and $item.Slot -eq 1 -and $apps.Count -eq 2 -and $apps[1].Frame) {
                    if (!$p.WaitForExit(3000)) { $item.Error = 'waited-for-another-window' }
                    $apps[1].App.Refresh()
                    if ($apps[1].App.HasExited -or !$apps[1].App.Responding -or
                        !($helpers.Values | Where-Object { $roles[$_.Id] -eq 'browser' -and !$_.HasExited })) {
                        $item.Error = 'shared-window-loss'
                    }
                }
            }
        }
        foreach ($item in $apps) {
            if (!$item.App.WaitForExit(30000)) { $item.Error = 'host-timeout' }
            elseif (!$item.Requested -or $item.App.ExitCode -ne 0) { $item.Error = 'unexpected-exit' }
        }
        Start-Sleep -Seconds 5
        $residual = @($helpers.Values | Where-Object { !$_.HasExited }).Count
        $late = [Diagnostics.Stopwatch]::StartNew()
        # Preserve the five-second failure, then track late shutdown instead of
        # releasing the handles without learning when the browsers exited.
        foreach ($p in $helpers.Values) {
            $null = $p.WaitForExit([Math]::Max(0, [int](25000 - $late.ElapsedMilliseconds)))
        }
        $remaining = @($helpers.Values | Where-Object { !$_.HasExited }).Count
        $lastHost = ($apps.App | Where-Object HasExited | Sort-Object ExitTime | Select-Object -Last 1).ExitTime
        $lastBrowser = ($helpers.Values | Where-Object HasExited | Sort-Object ExitTime | Select-Object -Last 1).ExitTime
        $lag = if ($lastBrowser -and $lastHost) { [math]::Round(($lastBrowser - $lastHost).TotalMilliseconds, 1) }
        $bad = @($helpers.Values | Where-Object { $_.HasExited -and $_.ExitCode -ne 0 }).Count
        $exitCodes = @($helpers.Values | Where-Object HasExited | ForEach-Object {
            if ($null -eq $_.ExitCode) { 'unavailable' } else { [string]$_.ExitCode }
        } | Group-Object | Sort-Object Name | ForEach-Object { "$($_.Name) x $($_.Count)" }) -join ', '
        $lifetimes = foreach ($p in $helpers.Values) {
            $owner = $owners[$p.Id]
            $finished = if ($p.HasExited) { $p.ExitTime.ToUniversalTime() } else { $null }
            [pscustomobject]@{ Pair=$pair; Slot=$owner.Slot; Role=$roles[$p.Id]
                LifetimeMs=if ($finished) { [math]::Round(($finished - $p.StartTime.ToUniversalTime()).TotalMilliseconds,1) }
                AfterRequestMs=if ($finished -and $owner.RequestedAt) { [math]::Round(($finished - $owner.RequestedAt).TotalMilliseconds,1) }
                AfterHostMs=if ($finished -and $owner.App.HasExited) { [math]::Round(($finished - $owner.App.ExitTime.ToUniversalTime()).TotalMilliseconds,1) }
                ExitCode=if ($finished) { $p.ExitCode } }
        }
        if ($lifetimes) { $lifetimes | Export-Csv -LiteralPath "$root/helpers.csv" -NoTypeInformation -Append }
        $results = foreach ($item in $apps) {
            $profileEvents = if (Test-Path -LiteralPath $item.Trace) {
                Get-Content -LiteralPath $item.Trace | ConvertFrom-Json |
                    Where-Object stage -like 'webview.*' | ForEach-Object stage
            }
            $owned = @($lifetimes | Where-Object Slot -eq $item.Slot)
            $ownResidual = @($owned | Where-Object { $null -eq $_.AfterHostMs -or $_.AfterHostMs -gt 5000 }).Count
            if ($ownResidual -and !$item.Error) { $item.Error = 'late-helper' }
            $expectedExit = if ($SharedProfile -and $item.Slot -eq 1) { $profileEvents -contains 'webview.shared' }
                else { $profileEvents -contains 'webview.released' -or $profileEvents -contains 'webview.processesExited' }
            if ($BrowserFallback -and (!$profileEvents -or $profileEvents -notcontains 'webview.observer.unavailable' -or
                $profileEvents -contains 'webview.processesExited') -and !$item.Error) { $item.Error = 'fallback-not-used' }
            if (!$Prior -and $item.Frame -and !$item.Error -and !$expectedExit) {
                $item.Error = 'profile-release'
            }
            [pscustomobject]@{ Pair=$pair; Slot=$item.Slot; HostHash=$version; Queued=$item.Queued; Frame=$item.Frame
                CloseRequested=$item.Requested; HostExit=$item.App.ExitCode; Error=$item.Error
                RequestedFrameAgeMs=if ($useFrameAge) { $FrameAgeMs[$pair - 1] }
                PairHelpers=$helpers.Count; NonzeroHelpers=$bad; ExitCodes=$exitCodes; ResidualAfter5s=$residual
                LastBrowserAfterHostMs=$lag; Remaining=$remaining; Helpers=$owned.Count; OwnResidual=$ownResidual
                ProfileReleased=$profileEvents -contains 'webview.released'; Shared=$profileEvents -contains 'webview.shared'
                ProcessesExited=$profileEvents -contains 'webview.processesExited'
                ObserverUnavailable=$profileEvents -contains 'webview.observer.unavailable'
                NewProfileWait=$profileEvents -contains 'webview.newProfile'
                HostMs=if ($item.RequestedAt -and $item.App.HasExited) {
                    [math]::Round(($item.App.ExitTime.ToUniversalTime() - $item.RequestedAt).TotalMilliseconds,1)
                }
                LastHelperMs=($owned | Measure-Object -Property AfterRequestMs -Maximum).Maximum }
        }
        $results | Export-Csv -LiteralPath "$root/results.csv" -NoTypeInformation -Append
        foreach ($p in @($apps.App) + @($helpers.Values)) { if ($p) { $p.Dispose() } }
    }
    if ($failure) { throw $failure }
    if ($residual -or $bad -or @($results | Where-Object Error).Count) { throw "Inspect pair $pair." }
    Write-Output "PASS round $pair. Verified $($apps.Count) launches through close and $($helpers.Count) browser exits."
}
