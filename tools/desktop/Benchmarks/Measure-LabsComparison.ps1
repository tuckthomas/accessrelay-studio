#Requires -Version 5.1
# Manually launched on a dedicated desktop. Never enroll, change settings or restart Windows.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('cold','warm','idle')][string]$Scenario,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_-]{1,48}$')][string]$Batch,
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$Fixture,
    [ValidateSet('all15','returning')][string]$StudioProfile = 'all15',
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+\.\d+$')][string]$LabsVersion,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9._-]{1,64}$')][string]$LabsRevision,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$Content,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$From,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$To,
    [switch]$ConfirmedLabsGroup,
    [switch]$FirstLaunch,
    [ValidateRange(1,100)][int]$Blocks = 1
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/BenchmarkPaths.ps1"
if (!$ConfirmedLabsGroup) { throw 'Confirm the Xbox Labs group in PC Gaming and the current in-app build before recording.' }
if ($From -eq $To -or @($Content,$From,$To | Where-Object { $_ -match '^\s*$|^--|[\r\n]' }).Count) {
    throw 'Use a stable populated Home label and two distinct, non-personal control names.'
}
if ($Scenario -eq 'cold') {
    if (!$FirstLaunch -or $Blocks -ne 1) { throw 'Cold trials require -FirstLaunch and one invocation per restart.' }
    $state = & "$PSScriptRoot/Measure-Cold.ps1" -CheckOnly
    if (!$state.Eligible) { throw "Cannot count a cold launch ($($state.Reasons))." }
} elseif ($FirstLaunch) { throw '-FirstLaunch is only for cold trials.' }
$bench = Get-BenchmarkRunner
$exe = (Resolve-Path -LiteralPath $Candidate).Path
$data = (Resolve-Path -LiteralPath $Fixture).Path
$bin = Split-Path -Parent $exe
if ([IO.Path]::GetFileName($exe) -ine 'AccessRelayStudio.exe' -or
    !(Test-Path -LiteralPath "$bin/DesktopUi/index.html" -PathType Leaf) -or
    (Test-Path -LiteralPath "$bin/Fixtures/bars-320x180.h264") -or
    !(Test-Path -LiteralPath "$data/ControllerProfiles" -PathType Container)) {
    throw 'Use a full Studio release and a prepared isolated returning profile.'
}
if ($StudioProfile -eq 'all15' -and @(Get-ChildItem -LiteralPath "$data/GamePacks" -Directory |
    Where-Object { Test-Path -LiteralPath "$($_.FullName)/pack.json" -PathType Leaf }).Count -ne 15) {
    throw 'The all15 profile requires 15 prepared game packs. Choose returning for another prepared profile.'
}
& $bench --check-xbox $LabsVersion labs
if ($LASTEXITCODE) { throw 'The registered app is not the designated Labs host. No sample was collected.' }
$root = [IO.Path]::GetFullPath('artifacts/benchmarks')
$folder = Join-Path $root "runs/$Batch"
$null = [IO.Directory]::CreateDirectory($folder)
$lock = [IO.File]::Open("$root/measurement.lock", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    # Hash only the measurement controls here. File contents are read after timing.
    $observer = "$Content / $From and $To / passive"
    $settings = [pscustomobject]@{
        Batch = $Batch
        Scenario = $Scenario
        StudioProfile = $StudioProfile
        LabsVersion = $LabsVersion
        LabsRevision = $LabsRevision
        ConfirmedLabsGroup = 'True'
        Observer = Get-ObserverDigest $observer
        Windows = [Environment]::OSVersion.Version.ToString()
        LogicalCpus = [Environment]::ProcessorCount
    }
    $manifest = "$folder/comparison.csv"
    if (Test-Path -LiteralPath $manifest) {
        $saved = @(Import-Csv -LiteralPath $manifest)
        if ($saved.Count -ne 1) { throw 'Review the comparison manifest.' }
        foreach ($key in $settings.PSObject.Properties.Name) {
            if ($settings.$key -cne $saved[0].$key) { throw "Use a new batch after a change to $key." }
        }
    } else {
        if (Get-ChildItem -LiteralPath $folder -Force | Select-Object -First 1) { throw 'Choose an unused batch.' }
        $settings | Export-Csv -LiteralPath $manifest -NoTypeInformation -NoClobber
    }
    $progress = & "$PSScriptRoot/Compare-Labs.ps1" -Batch $Batch -ProgressOnly
    $first = $progress.NextOrder
    $last = if ($Scenario -eq 'cold') { $first } else { 2 * ([math]::Floor(($first - 1) / 2) + $Blocks) }
    for ($order = $first; $order -le $last; $order++) {
        $product = Get-LaunchProduct $order
        if ($Scenario -eq 'cold') {
            $parameters = @{ Batch=$Batch; Order=$order; FirstLaunch=$true }
            if ($product -eq 'Studio') {
                & "$PSScriptRoot/Measure-Cold.ps1" @parameters -Studio $exe -Fixture $data -Label full -Profile $StudioProfile
            } else {
                & "$PSScriptRoot/Measure-Cold.ps1" @parameters -Xbox $LabsVersion -Channel labs -Label labs -Profile returning -ConfirmedLabsGroup -LabsRevision $LabsRevision -Content $Content -From $From -To $To
            }
        } else {
            $arguments = @('--order',$order,'--batch',$Batch,'--scenario',$Scenario,'--accessible-home')
            if ($Scenario -eq 'idle') { $arguments += '--idle' }
            if ($product -eq 'Studio') {
                $arguments += @('--studio',$exe,'--fixture',$data,'--label','full','--profile',$StudioProfile)
            } else {
                $arguments += @('--xbox',$LabsVersion,'--channel','labs','--labs-revision',$LabsRevision,'--label','labs',
                    '--profile','returning','--content',$Content,'--from',$From,'--to',$To)
            }
            & $bench @arguments
            $result = $LASTEXITCODE
            if ($result) {
                $runFile = @(Get-ChildItem -LiteralPath $folder -Filter '*.json' -File | Sort-Object Name)[-1]
                if (!$runFile) { throw "Launch $order did not produce a sample." }
                $run = ConvertFrom-BenchmarkJson (Get-Content -Raw -Encoding UTF8 -LiteralPath $runFile.FullName)
                $existing = @($run.Processes | Where-Object { $_.Owner -eq 'resident' -and $null -eq $_.ExitMs })
                if ($product -ne 'Xbox' -or $run.Order -ne $order -or $run.Outcome -ne 'resident' -or
                    !$existing.Count -or $existing.Count -ne $run.Residual.Count -or
                    ($existing | Where-Object { $_.Pid -notin $run.Residual -or $_.Name -notin 'XboxPcAppFT.exe','XboxPcTray.exe' })) {
                    throw "Stopped at launch $order. The attempt stays in the batch."
                }
            }
        }
    }
    & "$PSScriptRoot/Compare-Labs.ps1" -Batch $Batch
} finally { $lock.Dispose() }
