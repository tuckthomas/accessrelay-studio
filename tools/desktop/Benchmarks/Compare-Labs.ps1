#Requires -Version 5.1
# Read saved trials. Do not launch anything or treat accessible controls as a keyboard response.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_-]{1,48}$')][string]$Batch,
    [switch]$ProgressOnly
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/BenchmarkPaths.ps1"
. "$PSScriptRoot/MatchedEstimate.ps1"
$root = [IO.Path]::GetFullPath('artifacts/benchmarks')
$folder = "$root/runs/$Batch"
$manifest = @(Import-Csv -LiteralPath "$folder/comparison.csv")
if ($manifest.Count -ne 1 -or $manifest[0].Batch -cne $Batch -or $manifest[0].ConfirmedLabsGroup -ne 'True' -or
    !$manifest[0].LabsRevision -or !$manifest[0].LabsVersion -or !$manifest[0].Observer) {
    throw 'The original group-confirmed comparison manifest is required.'
}
$settings = $manifest[0]
$scenario = $settings.Scenario
$goal = Get-TargetPairs $scenario
$output = "$root/reports/$Batch"
$null = [IO.Directory]::CreateDirectory($output)
$records = @()
if (Get-ChildItem -LiteralPath $folder -Filter '*.json' -File | Select-Object -First 1) {
    & "$PSScriptRoot/Summarize.ps1" -Directory $folder -Csv "$output/attempts.csv" -IdleCsv "$output/idle.csv" | Out-Null
    $records = @(Import-Csv -LiteralPath "$output/attempts.csv" | Sort-Object { [int]$_.Order })
}
$receipts = if ($scenario -eq 'cold') { @(Get-ColdReceipts $Batch) }
$ordered = @{}
$eligible = @{}
$times = @{}
foreach ($claim in $receipts) {
    $number = [int]$claim.Order
    if ($number -le 0 -or $times.ContainsKey($number)) { throw 'Duplicate or invalid cold position.' }
    $times[$number] = [DateTimeOffset]::Parse($claim.LaunchRequestUtc)
}
foreach ($row in $records) {
    $number = [int]$row.Order
    $product = Get-LaunchProduct $number
    if ($number -le 0 -or $ordered.ContainsKey($number) -or $product -ne $row.App -or $row.Scenario -ne $scenario -or
        $row.Passive -ne 'True' -or $row.AccessibleHome -ne 'True' -or $row.Trace -ne 'False' -or $row.Resume -ne 'False' -or
        $row.KeyCount -ne '0' -or $row.KeyMs -or $row.InteractiveMs) { throw "Invalid method or sequence at launch $number." }
    $ordered[$number] = $row
    if ($scenario -eq 'cold') {
        Assert-ColdReceipt $row $receipts
        if ($row.XboxHelpers) { throw 'A resident Xbox helper invalidates a cold trial.' }
    } elseif ($row.BootId -or $row.Attempt) { throw 'Unexpected boot claim.' }
    $times[$number] = [DateTimeOffset]::Parse($row.Utc)
    if ($product -eq 'Xbox') {
        if ($row.Channel -ne 'labs' -or $row.Label -ne 'labs' -or $row.Build -cne $settings.LabsVersion -or
            $row.LabsRevision -cne $settings.LabsRevision -or $row.RegisteredHost -ine 'XboxPcAppFeO.exe' -or
            $row.Observer -cne $settings.Observer -or $row.Profile -ne 'returning') {
            throw "The Xbox package, channel or method changed at launch $number."
        }
    } elseif ($row.Channel -ne 'beta' -or $row.Label -ne 'full' -or $row.Profile -ne $settings.StudioProfile) {
        throw "Unexpected Studio identity at launch $number."
    }
    $clean = $row.Outcome -eq 'success' -and $row.Residual -eq '0'
    $existingOnly = $product -eq 'Xbox' -and $scenario -ne 'cold' -and $row.XboxHelpers -and
        $row.Outcome -eq 'resident' -and [int]$row.Residual -gt 0 -and $row.Residual -eq $row.PreExistingResidual
    $eligible[$number] = ($clean -or $existingOnly) -and $row.ExitCode -eq '0' -and $row.NonzeroExits -eq '0' -and
        $row.Ambiguous -eq '0' -and $row.Unreadable -eq '0' -and $row.RecheckedAfterHostExit -eq 'True' -and
        $row.LastNewExitAfterMs -and $row.WindowGoneAfterMs -and $row.HostExitedAfterMs -and
        [double]$row.VisibleMs -gt 0 -and [double]$row.ContentMs -ge [double]$row.VisibleMs -and
        [double]$row.AccessibleReadyMs -ge [double]$row.ContentMs -and [double]$row.LaunchPeakBytes -gt 0 -and
        (($product -eq 'Studio' -and $row.StudioFingerprint -match '^[A-F0-9]{64}$' -and $row.BrowserExitCode -eq '0') -or
         ($product -eq 'Xbox' -and $row.HostImage -ieq $row.RegisteredHost -and (!$row.BrowserExitCode -or $row.BrowserExitCode -eq '0'))) -and
        ($(if ($scenario -eq 'idle') {
            $row.IdleVerified -eq 'True' -and $row.IdleSamples -eq '120' -and $row.IdleStartForeground -eq 'True' -and
            $row.IdleForegroundSamples -eq '120' -and [double]$row.IdleDurationMs -ge 119000 -and [double]$row.IdleDurationMs -le 121000
        } else { $row.IdleSamples -eq '0' }))
}
if (@($records | Where-Object { $_.App -eq 'Studio' -and $_.StudioFingerprint } | Group-Object Build,StudioFingerprint,Observer).Count -gt 1 -or
    @($records | Group-Object XboxHelpers).Count -gt 1) { throw 'Build, observer or resident helpers changed. Keep each configuration in a separate batch.' }
for ($i = 1; $i -le $times.Count; $i++) {
    if (!$times.ContainsKey($i) -or ($i -gt 1 -and $times[$i] -le $times[$i - 1])) { throw 'Missing or reordered launch.' }
}
$pairs = @(for ($i = 1; $i -lt $times.Count; $i += 2) {
    if (!$eligible[$i] -or !$eligible[$i + 1]) { continue }
    $first = $ordered[$i]
    $second = $ordered[$i + 1]
    if ($first.App -eq 'Xbox') { [pscustomobject]@{Baseline=$first; Test=$second} }
    else { [pscustomobject]@{Baseline=$second; Test=$first} }
})
$progress = [pscustomobject]@{
    Batch=$Batch; Scenario=$scenario; NextOrder=($times.Count + 1); NextApp=(Get-LaunchProduct ($times.Count + 1))
    Attempts=$times.Count; MissingResults=($times.Count - $records.Count)
    FailedOrIncomplete=($times.Count - @($eligible.Values | Where-Object { $_ }).Count)
    CompletePairs=$pairs.Count; RequiredPairs=$goal
}
if ($ProgressOnly -or $pairs.Count -lt $goal) { return $progress }
$metrics = if ($scenario -eq 'idle') { 'IdlePrivateWsBytes','IdleCommitBytes','IdleCpuPct','LastNewExitAfterMs' }
    else { 'VisibleMs','ContentMs','AccessibleReadyMs','LaunchPeakBytes','WindowGoneAfterMs','LastNewExitAfterMs' }
$results = foreach ($metric in $metrics) {
    $estimate = Get-PairedEstimate $pairs $metric
    if ($estimate.Pairs -ne $pairs.Count) { throw "Missing metric $metric." }
    $labs = [double[]]$pairs.Baseline.$metric
    $studio = [double[]]$pairs.Test.$metric
    [array]::Sort($labs)
    [array]::Sort($studio)
    $rank = [math]::Ceiling(.95 * $pairs.Count) - 1
    [pscustomobject]@{
        Batch=$Batch; Scenario=$scenario; Metric=$metric; Pairs=$pairs.Count
        Attempts=$times.Count; FailedOrIncomplete=$progress.FailedOrIncomplete; MissingResults=$progress.MissingResults
        ExcludedOrPending=($times.Count - 2 * $pairs.Count)
        LabsVersion=$settings.LabsVersion; LabsRevision=$settings.LabsRevision
        StudioBuild=$pairs[0].Test.Build; StudioFingerprint=$pairs[0].Test.StudioFingerprint
        Profile=$settings.StudioProfile; PreExistingXboxHelpers=$pairs[0].Baseline.XboxHelpers
        LabsMedian=$estimate.ControlMedian; StudioMedian=$estimate.CandidateMedian
        LabsP95=$labs[$rank]; StudioP95=$studio[$rank]
        PairedLabsMinusStudio=$estimate.Saved; Low95=$estimate.Low95; High95=$estimate.High95
        PairedSavingPct=$estimate.SavedPct
    }
}
$results | Export-Csv -LiteralPath "$output/paired-$($times.Count).csv" -NoTypeInformation
$results
