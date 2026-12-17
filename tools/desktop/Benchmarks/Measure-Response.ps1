#Requires -Version 7.5
# Local test builds only. No console, real account, physical controller or virtual device.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Studio,
    [Parameter(Mandatory)][string]$GStreamerRoot,
    [Parameter(Mandatory)][string]$SourceHelper,
    [Parameter(Mandatory)][string]$Directory,
    [string]$PlayerDirectory,
    [ValidateSet('full','native','jit','aot')][string[]]$Modes = @('full','native'),
    [ValidateRange(1,30)][int]$Pairs = 1,
    [switch]$TimingOnly
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
. (Join-Path $PSScriptRoot 'PlayerWindows.ps1')
. (Join-Path $PSScriptRoot 'Measure-PlayerMemory.ps1')
$exe = (Resolve-Path -LiteralPath $Studio).Path
$bin = Split-Path -Parent $exe
$observer = (Resolve-Path -LiteralPath $SourceHelper).Path
if ([IO.Path]::GetFileName($observer) -ine 'WindowsVerification.exe' -or
    [IO.Path]::GetFileName($exe) -ine 'AccessRelayStudio.exe' -or
    !(Test-Path -LiteralPath "$bin/Fixtures/bars-320x180.h264") -or
    ![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes("$bin/AccessRelayStudio.dll")).Contains('PlaybackFixture')) {
    throw 'Use the local media test builds.'
}
if (($Modes -contains 'jit' -or $Modes -contains 'aot') -and (!$PlayerDirectory -or $TimingOnly)) {
    throw 'Only use the minimal players for response trials. For 320x180 timing use PlayerExperiment/Measure.ps1.'
}
if (Test-Path -LiteralPath $Directory) { throw 'Use a fresh evidence directory.' }
$root = (New-Item -ItemType Directory -Path $Directory).FullName
$previousGst = $env:GSTREAMER_1_0_ROOT_MSVC_X86_64
$previousTrace = $env:ACCESSRELAY_BENCHMARK_TRACE
function Test-ActiveLog([string]$File, [string]$Pattern) {
    if (!(Test-Path -LiteralPath $File)) { return $false }
    $stream = [IO.File]::Open($File, 'Open', 'Read', 'ReadWrite')
    $reader = [IO.StreamReader]::new($stream)
    try { return $reader.ReadToEnd() -match $Pattern }
    finally { $reader.Dispose() }
}
function Measure-ResponseTrial([string]$Mode, [int]$Trial, [int]$Pair) {
    $minimal = $Mode -in 'jit','aot'
    $folder = (New-Item -ItemType Directory -Path "$root/$Trial-$Mode").FullName
    $fixture = (New-Item -ItemType Directory -Path "$folder/profile").FullName
    $env:ACCESSRELAY_BENCHMARK_TRACE = "$folder/trace.jsonl"
    $port = 0
    if ($minimal) {
        $target = (Resolve-Path -LiteralPath "$PlayerDirectory/$Mode/AccessRelay.PlayerExperiment.exe").Path
        $response = $fixture
        $startInfo = [Diagnostics.ProcessStartInfo]::new($target)
        $startInfo.UseShellExecute = $false
        $startInfo.WindowStyle = 'Hidden'
        $startInfo.WorkingDirectory = Split-Path -Parent $target
        $startInfo.ArgumentList.Add('--response')
        $startInfo.ArgumentList.Add($response)
    } else {
        $target = $exe
        $options = @('--ui-verification-data',('"' + $fixture + '"'),'--ui-offline','--verify-local-player')
        if (!$TimingOnly) {
            $response = (New-Item -ItemType Directory -Path "$fixture/Response").FullName
            $null = New-Item -ItemType File -Path "$fixture/fixture-response"
        }
        if ($Mode -eq 'native') { $options += '--native-home' }
        else {
            do { $port = Get-Random -Minimum 18000 -Maximum 35000 }
            while (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue)
            $options += @('--ui-debug-port',$port)
        }
    }
    $working = Split-Path -Parent $target
    $start = [Diagnostics.Stopwatch]::GetTimestamp()
    $studioProcess = if ($minimal) { [Diagnostics.Process]::Start($startInfo) }
        else { Start-Process -PassThru -FilePath $target -WorkingDirectory $working -WindowStyle Hidden -ArgumentList $options }
    $null = $studioProcess.Handle
    $open = $null; $list = $null; $connect = $null
    try {
        $hwnd = Wait-PlayerCondition 'test process window' {
            $studioProcess.Refresh()
            if (($minimal -and $studioProcess.MainWindowTitle -ceq 'AccessRelay response verification') -or
                (!$minimal -and (Test-StudioVerificationHost $studioProcess))) { $studioProcess.MainWindowHandle }
        }
        if ($minimal) {
            if ($studioProcess.MainWindowTitle -cne 'AccessRelay response verification') { throw 'Unexpected experiment window.' }
            $player = $hwnd
            $null = New-Item -Path "$response/connect" -ItemType File
            $null = Wait-PlayerCondition 'minimal player decoding' {
                Test-ActiveLog "$response/stages.csv" '(?m)^playing,'
            }
        } else {
            if ($Mode -eq 'native') {
                $null = Wait-NativeButton 'Connect'
                $t = [Diagnostics.Stopwatch]::StartNew()
                Invoke-NativeButton 'Connect'
                $null = Wait-NativeButton 'Disconnect'
                $connect = $t.Elapsed.TotalMilliseconds
            } else {
                $listener = @(Wait-PlayerCondition 'isolated editor' { Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue })
                $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($studioProcess.Id) AND Name='msedgewebview2.exe'")
                if (@($listener | Where-Object { $_.LocalAddress -notin '127.0.0.1','::1' -or $_.OwningProcess -notin $children.ProcessId }).Count) {
                    throw 'Refusing an unrelated debugger.'
                }
                node (Join-Path $PSScriptRoot '../Verify-PlayerHandoff.cjs') "http://127.0.0.1:$port" $fixture connect
                if ($LASTEXITCODE) { throw 'Failed to connect through the full editor.' }
                $editor = Get-Content -LiteralPath "$fixture/editor.json" -Raw | ConvertFrom-Json
                $open = $editor.openMs; $list = $editor.listMs; $connect = $editor.connectionMs
            }
            $player = Wait-OnePlayer
            $null = Wait-PlayerCondition 'reported video and audio' {
                Test-ActiveLog $env:ACCESSRELAY_BENCHMARK_TRACE '"xbox\.cadence"'
            }
        }
        if (!$TimingOnly) {
            $null = New-Item -ItemType File -Path "$response/observe-local"
            & $observer --player-frames $studioProcess.Id $player.ToInt64() $response
            if ($LASTEXITCODE -or !(Test-Path -LiteralPath "$response/dispatch.done")) { throw 'Incomplete response observation.' }
        } else {
            # Keep stack sampling outside the first-render measurement.
            Start-Sleep -Milliseconds 1200
            Measure-PlayerMemory $studioProcess "$Trial-$Mode" "$root/memory.csv"
        }
        if (!$minimal) {
            if ((Wait-OnePlayer) -ne $player -or ![PlayerWindowProbe]::Close($player,$studioProcess.Id)) {
                throw 'Player ownership changed.'
            }
            $null = Wait-PlayerCondition 'player window release' { @(Get-PlayerWindows).Count -eq 0 }
            if ($Mode -eq 'native') { $null = Wait-NativeButton 'Connect' }
            $null = Wait-PlayerCondition 'one complete local connection' {
                Test-ActiveLog $env:ACCESSRELAY_BENCHMARK_TRACE '"fixture\.delete"'
            }
            if (!$studioProcess.CloseMainWindow()) { throw 'Verification close rejected.' }
        }
        if (!$studioProcess.WaitForExit(20000) -or $studioProcess.ExitCode) { throw "Unexpected $Mode exit." }
        if ($minimal) {
            $marks = Import-Csv -LiteralPath "$response/stages.csv"
            if (@($marks | Where-Object Stage -eq 'verified').Count -ne 1) { throw 'The minimal player lost audio, video or output state.' }
        } else {
            $trace = Get-Content -LiteralPath $env:ACCESSRELAY_BENCHMARK_TRACE | ForEach-Object { ConvertFrom-Json $_ }
            $cadence = @($trace | Where-Object stage -eq 'xbox.cadence')
            $d = $cadence[0].details
            if (!$d.originTicks -or !$d.FirstRenderedMs -or !$d.video.FirstMs -or !$d.audio.FirstMs -or
                @($trace | Where-Object stage -eq 'fixture.create').Count -ne 1 -or
                @($trace | Where-Object stage -eq 'fixture.delete').Count -ne 1 -or
                @($trace | Where-Object stage -eq 'fixture.response.failed').Count) { throw 'Missing connection evidence.' }
            $homeStage = if ($Mode -eq 'native') { 'native.ready' } else { 'desktop.firstFrame' }
            $homeTime = $trace | Where-Object stage -eq $homeStage | Select-Object -First 1
            $discovery = @($trace | Where-Object stage -eq 'xbox.refresh')
            $available = @($trace | Where-Object stage -eq 'xbox.listReady')
            $attempt = @($trace | Where-Object stage -eq 'xbox.connect')
            if (!$homeTime.ticks -or $discovery.Count -ne 1 -or $available.Count -ne $discovery.Count -or $attempt.Count -ne 1 -or
                $homeTime.ticks -lt $start -or $available[0].ticks -lt $discovery[0].ticks -or
                $attempt[0].ticks -lt $available[-1].ticks -or $d.originTicks -lt $attempt[0].ticks) { throw 'Inconsistent connection trace.' }
            $ms = 1000 / [Diagnostics.Stopwatch]::Frequency
            if ($Mode -eq 'native') { $list = ($available[0].ticks - $discovery[0].ticks) * $ms }
            $toStart = ($d.originTicks - $start) * $ms
            $setup = ($d.originTicks - $attempt[0].ticks) * $ms
            [pscustomobject]@{
                Trial=$Trial; Pair=$Pair; Mode=$Mode; OpenMs=$open; ListMs=$list; ConnectCommandMs=$connect
                HomeSignalMs=(($homeTime.ticks-$start)*$ms); LaunchToListMs=(($available[0].ticks-$start)*$ms)
                RefreshCount=$available.Count; FirstDiscoveryMs=(($available[0].ticks-$discovery[0].ticks)*$ms)
                LaunchToConnectMs=(($attempt[0].ticks-$start)*$ms); ConnectToReceiverMs=$setup
                ConnectToRenderMs=($setup+$d.FirstRenderedMs); ConnectToAudioMs=($setup+$d.audio.FirstMs)
                LaunchToAudioMs=($toStart+$d.audio.FirstMs)
                ToReceiverStartMs=$toStart; InitializeMs=$d.stages.initialized; ProvisionedMs=$d.stages.provisioned
                AuthorizedMs=$d.stages.authorized; DecodedMs=$d.video.FirstMs; AudioMs=$d.audio.FirstMs
                RenderMs=$d.FirstRenderedMs; LaunchToRenderMs=($toStart+$d.FirstRenderedMs); Exit=$studioProcess.ExitCode
            } | Export-Csv -LiteralPath "$root/timing.csv" -NoTypeInformation -Append
        }
        Write-Output "PASS $Mode trial $Trial"
    } finally {
        if (!$studioProcess.HasExited) {
            if (!$minimal) { $null = $studioProcess.CloseMainWindow() }
            if (!$studioProcess.WaitForExit(65000)) { Write-Warning 'Verification host did not exit in time.' }
        }
        $studioProcess.Dispose()
    }
}
try {
    $env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = (Resolve-Path -LiteralPath $GStreamerRoot).Path
    $trial = 0
    for ($block = 1; $block -le $Pairs; ++$block) {
        $order = $Modes.Clone()
        if ($block % 2 -eq 0) { [array]::Reverse($order) }
        foreach ($mode in $order) {
            ++$trial
            Measure-ResponseTrial $mode $trial $block
        }
    }
} finally {
    $env:ACCESSRELAY_BENCHMARK_TRACE = $previousTrace
    $env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = $previousGst
    Write-Output "Local evidence in $root"
}
