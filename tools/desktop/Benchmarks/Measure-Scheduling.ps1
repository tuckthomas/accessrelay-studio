#Requires -Version 7.5
# An isolated fake controller routes only to the second local WebRTC peer.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceHelper,
    [Parameter(Mandatory)][string]$GStreamerRoot,
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][string]$Prefix,
    [ValidateRange(1,30)][int]$Pairs = 3
)
$ErrorActionPreference = 'Stop'
$observer = (Resolve-Path -LiteralPath $SourceHelper).Path
if ([IO.Path]::GetFileName($observer) -ine 'WindowsVerification.exe') { throw 'Use the playback verification project.' }
if ((Test-Path -LiteralPath $Directory) -or (Test-Path -LiteralPath "$Prefix-actions.csv") -or
    (Test-Path -LiteralPath "$Prefix-trials.csv")) { throw 'Choose a fresh directory and output prefix.' }
$root = (New-Item -ItemType Directory -Path $Directory).FullName
$previousGst = $env:GSTREAMER_1_0_ROOT_MSVC_X86_64
$actions = [Collections.Generic.List[object]]::new()
$trials = [Collections.Generic.List[object]]::new()
try {
    $env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = (Resolve-Path -LiteralPath $GStreamerRoot).Path
    for ($trial = 1; $trial -le 2*$Pairs; ++$trial) {
        $mode = @('auto','cpu','cpu','auto')[($trial-1) % 4]
        $expected = if ($mode -eq 'auto') { 'D3D12 GPU' } else { 'CPU' }
        $report = "$root/$trial-$mode.json"
        & $observer --xbox-webrtc-schedule $mode $report *> "$root/$trial-$mode.log"
        if ($LASTEXITCODE) { throw "Schedule trial $trial failed. Review the local log." }
        $data = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
        if ($data.ColorConversion -ne $expected -or $data.Width -ne 1920 -or $data.Height -ne 1080 -or
            $data.events.Count -ne 30 -or $data.AutomatedReleases -ne 30 -or $data.MissedDeadlines -or
            $data.RejectedPredictions -or $data.CancelledAttempts -or $data.ControllerWrites.Rejected) {
            throw "Conversion, capture or scheduling mismatch on trial $trial."
        }
        $i = 0; $last = 0
        foreach ($entry in $data.events) {
            $i++
            if ($i -ne $entry.Action -or $entry.Frame -le $last -or $entry.AgeMs -lt 0 -or
                $null -eq $entry.AnchorLatenessMs -or $null -eq $entry.ReadbackMs -or $entry.Reports -lt 3) {
                throw "Missing or invalid action $i in trial $trial."
            }
            $last = $entry.Frame
            $actions.Add([pscustomobject]@{
                Trial=$trial; Mode=$mode; Action=$i; Frame=$entry.Frame; Reports=$entry.Reports
                AgeMs=$entry.AgeMs; ReadbackMs=$entry.ReadbackMs; StartLatenessMs=$entry.StartLatenessMs
                AnchorLatenessMs=$entry.AnchorLatenessMs; Eligible=$entry.EligibleForFeedback
            })
        }
        $trials.Add([pscustomobject]@{
            Trial=$trial; Mode=$mode; Route=$expected; DecodedFps=$data.DecodedFps
            Published=$data.LatestSequence; Dropped=$data.DroppedFrames; Completed=$data.AutomatedReleases
            Missed=$data.MissedDeadlines; Cancelled=$data.CancelledAttempts; Rejected=$data.RejectedPredictions
            AcceptedWrites=$data.ControllerWrites.Accepted; RejectedWrites=$data.ControllerWrites.Rejected
            WriteSamples=$data.ControllerWrites.Samples; WriteP95Ms=$data.ControllerWrites.P95Ms
            Inputs=$data.locks.InputPoll.TotalSamples; InputP95Ms=$data.locks.InputPoll.P95Ms
            Submissions=$data.locks.VisionSubmission.TotalSamples; SubmissionP95Ms=$data.locks.VisionSubmission.P95Ms
            DeadlineCalls=$data.locks.ReleaseDeadline.TotalSamples; DeadlineP95Ms=$data.locks.ReleaseDeadline.P95Ms
        })
    }
    $actions | Export-Csv -LiteralPath "$Prefix-actions.csv" -NoTypeInformation
    $trials | Export-Csv -LiteralPath "$Prefix-trials.csv" -NoTypeInformation
    $trials | Select-Object Trial,Mode,Published,Dropped,Completed,Missed,AcceptedWrites,WriteP95Ms,DeadlineP95Ms
} finally { $env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = $previousGst }
