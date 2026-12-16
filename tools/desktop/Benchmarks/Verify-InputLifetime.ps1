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
    $release = @($trace | Where-Object stage -eq 'gameinput.release')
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
            if ($create.Count -ne 1 -or $release.Count -ne 1 -or $create[0].thread -ne $release[0].thread -or
                $release[0].thread -eq $close[0].thread -or $release[0].utc -lt $close[0].utc) { 'polling ownership' }
            if ($inputCleanup.Count -ne 1 -or $inputCleanup[0].thread -ne $close[0].thread -or
                $inputCleanup[0].utc -lt $release[0].utc) { 'HWND retirement' }
            if ($release[0].details.elapsedMs -gt 1000 -and
                ($run.CloseResponsesMs.Count -lt 3 -or !($trace.stage -contains 'desktop.close.waitingForInput') -or
                $run.WindowGoneMs - $run.CloseMs -lt $release[0].details.elapsedMs)) { 'hidden window or missing replies' }
        } elseif ($create.Count -or $release.Count) { 'ordinary disconnected launch used GameInput' }
    )
    if ($errors.Count) { throw "$($file.BaseName) failed $($errors -join ', ')" }
    $seen[$run.Order] = $true
    $max = ($run.CloseResponsesMs | Measure-Object -Maximum).Maximum
    [pscustomobject]@{
        Shell = $run.App
        Forced = $forced
        NativeReleaseMs = if ($forced) { [math]::Round($release[0].details.elapsedMs, 2) }
        Replies = $run.CloseResponsesMs.Count
        WorstReplyMs = if ($null -ne $max) { [math]::Round($max, 2) }
        VisibleUntilMs = [math]::Round(($run.WindowGoneMs - $run.CloseMs), 2)
        TreeExitMs = [math]::Round($run.ShutdownMs, 2)
        Residual = $run.Residual.Count
    }
}
