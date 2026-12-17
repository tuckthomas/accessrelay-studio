# Four isolated --trace runs in order: Studio & Native with --verify-gameinput, then both without.
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$files = @(Get-ChildItem -LiteralPath $Directory -File -Filter '*.json')
if ($files.Count -ne 4) { throw 'Use a new batch with two forced and two ordinary launches.' }
$seen = @{}
foreach ($file in $files) {
    $run = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
    $trace = @(Get-Content -LiteralPath ($file.FullName + 'l') | ForEach-Object { ConvertFrom-Json $_ })
    $create = @($trace | Where-Object stage -eq 'gameinput.create')
    $detached = @($trace | Where-Object stage -eq 'gameinput.detached')
    $releaseStart = @($trace | Where-Object stage -eq 'gameinput.release.begin')
    $release = @($trace | Where-Object stage -eq 'gameinput.release')
    $pollingEnd = @($trace | Where-Object stage -eq 'runtime.endPolling')
    $close = @($trace | Where-Object stage -eq 'desktop.close.accepted')
    $inputCleanup = @($trace | Where-Object stage -eq 'runtime.input')
    $forced = $run.Order -in 1, 2
    $errors = @(
        if (!$run.Trace -or $file.BaseName -ne $run.Id -or $run.Outcome -ne 'success' -or !$run.Passive) { 'identity or outcome' }
        if ($run.Order -notin 1,2,3,4 -or $seen[$run.Order] -or
            $run.App -ne @('Studio','Native')[(($run.Order - 1) % 2)]) { 'order or app' }
        if ($run.ExitCode -ne 0 -or !$run.HostExitMs -or $run.Residual.Count -or !$run.ShutdownMs -or
            !$run.WindowGoneMs -or $run.Unreadable.Count -or $run.Ambiguous.Count -or $close.Count -ne 1) { 'close' }
        if ($forced) {
            if ($create.Count -ne 1 -or $releaseStart.Count -ne 1 -or $pollingEnd.Count -ne 1 -or
                $create[0].thread -ne $releaseStart[0].thread -or $create[0].thread -ne $pollingEnd[0].thread -or
                $create[0].thread -eq $close[0].thread -or $releaseStart[0].ticks -lt $close[0].ticks) { 'polling ownership' }
            if ($release.Count -gt 1 -or ($release.Count -eq 1 -and
                ($release[0].thread -ne $create[0].thread -or $release[0].ticks -lt $releaseStart[0].ticks))) { 'native release' }
            # Only a detached reference can still be in Release at process exit.
            if ($detached.Count) {
                if ($detached.Count -ne 1 -or $detached[0].thread -ne $create[0].thread -or
                    $detached[0].ticks -lt $close[0].ticks -or $detached[0].ticks -gt $pollingEnd[0].ticks -or
                    $releaseStart[0].ticks -lt $pollingEnd[0].ticks -or $trace.stage -contains 'runtime.join') { 'input detach' }
            } elseif ($release.Count -ne 1 -or $release[0].ticks -gt $pollingEnd[0].ticks) { 'synchronous release' }
            if ($inputCleanup.Count -ne 1 -or $inputCleanup[0].thread -ne $close[0].thread -or
                $inputCleanup[0].ticks -lt $pollingEnd[0].ticks) { 'HWND retirement' }
        } elseif ($create.Count -or $detached.Count -or $releaseStart.Count -or $release.Count) { 'ordinary disconnected launch used GameInput' }
        if ($run.HostExitMs - $run.WindowGoneMs -gt 1000) { 'host remained running after window closed' }
        if ($forced -and $run.WindowGoneMs - $run.CloseMs -gt 1000 -and $run.CloseResponsesMs.Count -lt 3) { 'missing replies' }
    )
    if ($errors.Count) { throw "$($file.BaseName) failed $($errors -join ', ')" }
    $seen[$run.Order] = $true
    $max = ($run.CloseResponsesMs | Measure-Object -Maximum).Maximum
    [pscustomobject]@{
        Shell = $run.App
        Forced = $forced
        Detached = $detached.Count -eq 1
        NativeReleaseMs = if ($release.Count) { [math]::Round($release[0].details.elapsedMs, 2) }
        Replies = $run.CloseResponsesMs.Count
        WorstReplyMs = if ($null -ne $max) { [math]::Round($max, 2) }
        VisibleUntilMs = [math]::Round(($run.WindowGoneMs - $run.CloseMs), 2)
        HostExitMs = [math]::Round(($run.HostExitMs - $run.CloseMs), 2)
        TreeExitMs = [math]::Round($run.ShutdownMs, 2)
        Residual = $run.Residual.Count
    }
}
