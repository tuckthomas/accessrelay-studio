#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][string]$GStreamerRoot,
    [Parameter(Mandatory)][string]$Csv,
    [ValidateRange(1,100)][int]$Pairs = 10
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
. (Join-Path $PSScriptRoot '../Benchmarks/Measure-PlayerMemory.ps1')
$dir = (Resolve-Path -LiteralPath $Directory).Path
$gst = (Resolve-Path -LiteralPath $GStreamerRoot).Path
if (Test-Path -LiteralPath $Csv) { throw 'Select a new output CSV.' }
$work = Join-Path $env:TEMP ('AccessRelay-PlayerTrial-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
$media = @('jit','aot') | ForEach-Object { (Get-FileHash -LiteralPath "$dir/$_/Fixtures/bars-320x180.h264").Hash }
if ($media[0] -ne $media[1]) { throw 'Fixtures differ.' }
$frequency = [Diagnostics.Stopwatch]::Frequency
function Get-Interval([long]$A,[long]$B) { [math]::Round(1000 * ($B-$A)/$frequency,3) }
function Invoke-LocalPlayer([int]$Pair,[string]$Mode,[int]$Position) {
    $folder = Join-Path $dir $Mode
    $exe = Join-Path $folder 'AccessRelay.PlayerExperiment.exe'
    $trial = (New-Item -ItemType Directory -Path (Join-Path $work "$Pair-$Mode")).FullName
    $file = Join-Path $trial 'stages.csv'
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute = $false
    $start.WindowStyle = 'Hidden'
    $start.WorkingDirectory = $folder
    $start.Environment['GSTREAMER_1_0_ROOT_MSVC_X86_64'] = $gst
    $start.ArgumentList.Add('--loopback')
    $start.ArgumentList.Add($trial)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $origin = [Diagnostics.Stopwatch]::GetTimestamp()
    $proc = [Diagnostics.Process]::Start($start)
    $observed = $null
    $verified = $false
    try {
        do {
            if ($proc.HasExited -or $timer.Elapsed.TotalSeconds -gt 7) { throw 'No local player window.' }
            $proc.Refresh()
            if ($proc.MainWindowHandle -and $proc.MainWindowTitle -eq 'AccessRelay local player') {
                $observed = [Diagnostics.Stopwatch]::GetTimestamp()
                $element = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
                $verified = $element.Current.ProcessId -eq $proc.Id -and $element.Current.Name -eq 'AccessRelay local player'
            } else { Start-Sleep -Milliseconds 5 }
        } until ($observed)
        if (!$verified) { throw 'Unexpected accessible name or owner.' }
        $initialMemory = [StudioPrivateMemory]::Read($proc)
        $play = $null
        [IO.File]::WriteAllText((Join-Path $trial 'connect'), '')
        while (!$proc.HasExited -and $timer.Elapsed.TotalSeconds -lt 50) {
            $stream = [IO.File]::Open($file, 'Open','Read','ReadWrite')
            $reader = [IO.StreamReader]::new($stream)
            try { if ($reader.ReadToEnd() -match '(?m)^playing,') { break } }
            finally { $reader.Dispose() }
            Start-Sleep -Milliseconds 20
        }
        if (!$proc.HasExited) {
            Start-Sleep -Milliseconds 700
            $play = [StudioPrivateMemory]::Read($proc)
        }
        if (!$proc.WaitForExit(12000)) { throw 'Player did not release.' }
        $last = [Diagnostics.Stopwatch]::GetTimestamp()
        $rows = Import-Csv -LiteralPath $file
        $t = @{}
        foreach ($step in $rows) { $t[$step.Stage] = [long]$step.Ticks }
        if ($proc.ExitCode -or !$t.verified -or !$t.wire -or !$play -or $rows[0].Value -ne $Mode) {
            throw "Unexpected player result for $Mode. Stages available at $file"
        }
        $size = (Get-ChildItem -LiteralPath $folder -File -Recurse | Where-Object Extension -NE '.pdb' | Measure-Object Length -Sum).Sum
        $row = [pscustomobject]@{
            Pair=$Pair; Mode=$Mode; Position=$Position; FilesBytes=$size; MediaSha256=$media[0]
            ExeSha256=(Get-FileHash -LiteralPath $exe).Hash; WindowNameVerified=$verified
            ManagedEntryMs=Get-Interval $origin $t.entry; WindowMs=Get-Interval $origin $t.window
            ObservedWindowMs=Get-Interval $origin $observed; HomePrivateBytes=$initialMemory[0]; HomeCommitBytes=$initialMemory[1]
            ConnectAtMs=Get-Interval $origin $t.connect; ReceiverMs=Get-Interval $t.connect $t.receiver
            SenderMs=Get-Interval $t.receiver $t.sender; SdpMs=Get-Interval $t.sender $t.descriptions
            IceMs=Get-Interval $t.descriptions $t.candidates; HandshakeMs=Get-Interval $t.candidates $t.handshake
            VideoMs=Get-Interval $t.connect $t.video; AudioMs=Get-Interval $t.connect $t.audio
            LaunchToPlayingMs=Get-Interval $origin $t.playing; PlayingPrivateBytes=$play[0]; PlayingCommitBytes=$play[1]
            Decoder=($rows | Where-Object Stage -eq 'playing').Value
            RenderedFrames=($rows | Where-Object Stage -eq 'verified').Value
            ReleaseToExitMs=Get-Interval $t.verified $last; ExitCode=$proc.ExitCode
        }
        $row | Export-Csv -LiteralPath $Csv -NoTypeInformation -Append
        "$Pair $Mode ready $($row.WindowMs) ms, video $($row.VideoMs) ms, released $($row.ReleaseToExitMs) ms"
    } finally {
        if (!$proc.HasExited) { $null = $proc.WaitForExit(12000) }
        $proc.Dispose()
    }
}
Write-Output "Evidence root $work"
for ($pair=1; $pair -le $Pairs; $pair++) {
    $order = if ($pair % 2) { 'jit','aot' } else { 'aot','jit' }
    Invoke-LocalPlayer $pair $order[0] 1
    Invoke-LocalPlayer $pair $order[1] 2
}
