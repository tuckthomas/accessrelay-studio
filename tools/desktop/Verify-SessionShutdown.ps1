# Drives an isolated Studio using a private WebView, generated capture window and silent WAV.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Studio,
    [Parameter(Mandatory)][string]$SourceHelper,
    [string]$EvidenceRoot = (Join-Path $env:TEMP 'AccessRelay-SessionChecks'),
    [string]$ReopenStudio = $Studio,
    [switch]$LocalPlayer,
    [switch]$ExerciseGameInput
)
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot 'Verify-GameplayWindow.cjs'
$root = [IO.Path]::GetFullPath((Join-Path $EvidenceRoot ([guid]::NewGuid().ToString('N'))))
$null = New-Item -ItemType Directory -Path $root
$fixture = (New-Item -ItemType Directory -Path (Join-Path $root 'fixture')).FullName
$source = (Resolve-Path -LiteralPath $SourceHelper).Path
if ([IO.Path]::GetFileName($source) -ine 'WindowsVerification.exe') { throw 'Expected the synthetic preview source.' }
if (!('StudioCloseRequest' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class StudioCloseRequest {
    [DllImport("user32")] static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32")] static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    public static bool Request(IntPtr hwnd, int host) {
        int pid;
        return GetWindowThreadProcessId(hwnd, out pid) != 0 && pid == host &&
            PostMessageW(hwnd, 0x10, IntPtr.Zero, IntPtr.Zero);
    }
}
"@
}
. (Join-Path $PSScriptRoot 'Benchmarks/Assert-DiagnosticFrames.ps1')
. (Join-Path $PSScriptRoot 'Benchmarks/VerificationWindow.ps1')
$originalTrace = $env:ACCESSRELAY_BENCHMARK_TRACE
try {
    foreach ($attempt in 1, 2) {
        $file = (Resolve-Path -LiteralPath $(if ($attempt -eq 1) { $Studio } else { $ReopenStudio })).Path
        if ([IO.Path]::GetFileName($file) -ine 'AccessRelayStudio.exe') { throw 'Expected Studio.' }
        $port = Get-Random -Minimum 18000 -Maximum 35000
        if (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) { throw 'Test port occupied.' }
        $env:ACCESSRELAY_BENCHMARK_TRACE = Join-Path $root "trace-$attempt.jsonl"
        $studioArgs = @('--ui-verification-data', ('"' + $fixture + '"'), '--ui-offline', '--ui-debug-port', $port)
        if ($LocalPlayer) {
            $bin = Split-Path -Parent $file
            if (!(Test-Path -LiteralPath (Join-Path $bin 'Fixtures/bars-320x180.h264')) -or
                ![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $bin 'AccessRelayStudio.dll'))).Contains('PlaybackFixture')) {
                throw 'The test-only player build is required.'
            }
            $studioArgs += '--verify-local-player'
        }
        if ($ExerciseGameInput) { $studioArgs += '--verify-gameinput' }
        $studioProcess = Start-Process -WindowStyle Hidden -PassThru -FilePath $file -WorkingDirectory (Split-Path -Parent $file) -ArgumentList $studioArgs
        $exitTime = $null
        try {
            $deadline = [datetime]::UtcNow.AddSeconds(45)
            do {
                Start-Sleep -Milliseconds 250
                $studioProcess.Refresh()
                if ($studioProcess.HasExited) { throw "Isolated Studio exited during initialization with code $($studioProcess.ExitCode)." }
                if ([datetime]::UtcNow -gt $deadline) { throw 'Timed out waiting for the isolated Studio window and listener.' }
                $listener = Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue
            } until ($listener -and (Test-StudioVerificationHost $studioProcess))
            $hwnd = $studioProcess.MainWindowHandle
            $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($studioProcess.Id) AND Name='msedgewebview2.exe'")
            if (@($listener | Where-Object { $_.LocalAddress -notin '127.0.0.1','::1' -or $_.OwningProcess -notin $children.ProcessId }).Count) {
                throw 'Refusing an unrelated or non-local debugger.'
            }
            $out = Join-Path $root "session-$attempt.log"
            $err = Join-Path $root "session-$attempt.err"
            $params = @(('"' + $script + '"'), '--endpoint', "http://127.0.0.1:$port", '--source-helper', ('"' + $source + '"'),
                '--data-root', ('"' + $fixture + '"'), '--shutdown')
            if ($LocalPlayer) { $params += '--local-player' }
            if ($attempt -eq 2) { $params += '--reopen' }
            $driver = Start-Process -WindowStyle Hidden -PassThru -FilePath (Get-Command node).Source -ArgumentList $params -RedirectStandardOutput $out -RedirectStandardError $err
            $deadline = [datetime]::UtcNow.AddSeconds(100)
            $sent = 0
            while (!$driver.WaitForExit(50)) {
                if ([datetime]::UtcNow -gt $deadline) { throw 'Close check timed out.' }
                $marker = Join-Path $fixture "close-$($sent+1).request"
                if ($sent -lt 3 -and (Test-Path -LiteralPath $marker)) {
                    if ($studioProcess.HasExited -or ![StudioCloseRequest]::Request($hwnd, $studioProcess.Id)) { throw 'Owned window rejected WM_CLOSE.' }
                    $sent++
                    if ($sent -eq 3) { $exitTime = [Diagnostics.Stopwatch]::StartNew() }
                    Move-Item -LiteralPath $marker -Destination (Join-Path $root "request-$attempt-$sent")
                }
            }
            Get-Content -LiteralPath $out
            if ($driver.ExitCode -ne 0 -or $sent -ne 3) {
                Get-Content -LiteralPath $err -Tail 12
                throw "Close assertion failed. Evidence in $root"
            }
            if (!$studioProcess.WaitForExit(15000) -or $studioProcess.ExitCode -ne 0) { throw 'Studio failed to exit cleanly.' }
            $exitTime.Stop()
            $manifest = @(Get-ChildItem (Join-Path $fixture 'VisionDiagnostics') -Recurse -File -Filter diagnostic.json)
            if ($manifest.Count -ne $attempt) { throw 'A saved recording is missing.' }
            foreach ($m in $manifest) { Assert-DiagnosticFrames $m.FullName }
            $trace = @(Get-Content -LiteralPath $env:ACCESSRELAY_BENCHMARK_TRACE | ForEach-Object { ConvertFrom-Json $_ })
            if (@($trace | Where-Object stage -eq 'desktop.close.accepted').Count -ne 1) { throw 'Incorrect accepted close count.' }
            if ($LocalPlayer -and (@($trace | Where-Object stage -eq 'fixture.create').Count -ne 1 -or
                @($trace | Where-Object stage -eq 'fixture.delete').Count -ne 1)) { throw 'Unbalanced local sessions.' }
            if ($ExerciseGameInput) {
                $created = @($trace | Where-Object stage -eq 'gameinput.create')
                $released = @($trace | Where-Object stage -eq 'gameinput.release.begin')
                $detached = @($trace | Where-Object stage -eq 'gameinput.detached')
                $finished = @($trace | Where-Object stage -eq 'gameinput.release')
                if ($created.Count -ne 1 -or $released.Count -ne 1 -or $created[0].thread -ne $released[0].thread -or
                    $detached.Count -gt 1 -or $finished.Count -gt 1 -or (!$detached.Count -and !$finished.Count) -or
                    ($detached.Count -and ($detached[0].thread -ne $created[0].thread -or
                        $detached[0].ticks -gt $released[0].ticks))) { throw 'Unbalanced real input lifetime.' }
            }
            Write-Output "PASS trial $attempt. Host exited by $($exitTime.ElapsedMilliseconds) ms after the third WM_CLOSE including prompt and driver work."
        } finally {
            if (!$studioProcess.HasExited) {
                $null = $studioProcess.CloseMainWindow()
                if (!$studioProcess.WaitForExit(15000)) { Write-Warning 'Isolated host is still waiting for a normal close.' }
            }
        }
    }
} finally {
    $env:ACCESSRELAY_BENCHMARK_TRACE = $originalTrace
    Write-Output "Local evidence in $root"
}
