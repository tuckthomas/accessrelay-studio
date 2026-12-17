#Requires -Version 7.5
# Run from the repository root after confirming Insiders in PC Gaming and the in-app version.
# Normal close must exit the Xbox host. The operator controls the reversible tray preference.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+\.\d+$')][string]$InsidersVersion,
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_-]{1,34}$')][string]$Batch,
    [Parameter(Mandatory)][ValidateSet('warm','idle')][string]$Scenario,
    [Parameter(Mandatory)][ValidateRange(1,100)][int]$Blocks,
    [ValidateRange(1,100)][int]$FirstBlock = 1,
    [string]$FixtureRoot = 'artifacts/benchmarks/fixtures',
    [string]$Control
)
$ErrorActionPreference = 'Stop'
$last = $FirstBlock + $Blocks - 1
if ($last -gt 100) { throw 'The last block must be 100 or lower.' }
if ($Scenario -eq 'idle' -and !$Control) { throw 'Idle blocks also require the shipping Studio control.' }
$bench = (Resolve-Path -LiteralPath "$PSScriptRoot/bin/Release/net10.0-windows10.0.26100.0/DesktopBenchmarks.exe").Path
$exe = (Resolve-Path -LiteralPath $Candidate).Path
$bin = Split-Path -Parent $exe
$fixture = (Resolve-Path -LiteralPath "$FixtureRoot/all15").Path
if ([IO.Path]::GetFileName($exe) -ine 'AccessRelayStudio.exe' -or
    (Test-Path -LiteralPath "$bin/Fixtures/bars-320x180.h264") -or
    [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes("$bin/AccessRelayStudio.dll")).Contains('PlaybackFixture') -or
    !(Test-Path -LiteralPath "$fixture/ControllerProfiles" -PathType Container) -or
    @(Get-ChildItem -LiteralPath "$fixture/GamePacks" -Directory | Where-Object { Test-Path -LiteralPath "$($_.FullName)/pack.json" }).Count -ne 15) {
    throw 'Use the ordinary production release and the prepared all15 fixture.'
}
$root = [IO.Path]::GetFullPath('artifacts/benchmarks/runs')
if (Test-Path -LiteralPath "$root/$Batch") { throw 'Choose an unused batch.' }
for ($i = $FirstBlock; $i -le $last; $i++) {
    if (Test-Path -LiteralPath "$root/$Batch-studio-$i") { throw 'Choose an unused batch.' }
}
$xbox = @('--xbox',$InsidersVersion,'--channel','insiders','--label','insiders','--profile','returning',
    '--content','Featured','--from','Home','--to','Library','--batch',$Batch)
$studio = @('--studio',$exe,'--fixture',$fixture,'--label','full','--profile','all15','--batch',$Batch,
    '--wait-for-foreground','--scenario','warm')
for ($i = $FirstBlock; $i -le $last; $i++) {
    # Alternate which product goes first. The idle Studio trio uses its own six-order rotation.
    $order = 2 * ($i - 1)
    $sequence = if ($i % 2) { 'Xbox','Studio' } else { 'Studio','Xbox' }
    foreach ($product in $sequence) {
        if (Get-Process -Name AccessRelayStudio,AccessRelayStudio.Mcp,XboxPcAppCE,XboxPcApp,XboxPcAppFeO,DesktopBenchmarks -ErrorAction SilentlyContinue) {
            throw 'A host is already running. Check the desktop and process ownership.'
        }
        $order++
        if ($product -eq 'Studio') {
            if ($Scenario -eq 'idle') {
                & "$PSScriptRoot/Measure-StudioMatrix.ps1" -Control $Control -Candidate $exe -Batch "$Batch-studio-$i" -Scenario idle -Blocks 1 -FirstBlock $i -IncludeNative -FixtureRoot $FixtureRoot
            } else {
                & $bench @studio --order $order
                if ($LASTEXITCODE) { throw "Inspect Studio block $i before continuing." }
            }
            continue
        }
        $options = if ($Scenario -eq 'idle') { '--scenario','fresh-idle','--order',$i,'--idle' }
            else { '--scenario','fresh-host','--order',$order }
        & $bench @xbox @options
        $code = $LASTEXITCODE
        $runs = @(Get-ChildItem -LiteralPath "$root/$Batch" -File -Filter '*-insiders-*.json' | Sort-Object Name)
        if ($runs.Count -ne ($i - $FirstBlock + 1)) { throw "Missing Xbox attempt for block $i." }
        $run = Get-Content -Raw -LiteralPath $runs[-1].FullName | ConvertFrom-Json -DateKind String
        # Xbox can keep a previously running package helper. Do not convert that to a clean shutdown.
        $existing = @($run.Processes | Where-Object { $_.Owner -eq 'resident' -and $null -eq $_.ExitMs })
        $resident = $code -eq 1 -and $run.Outcome -eq 'resident' -and $existing.Count -gt 0 -and
            $existing.Count -eq $run.Residual.Count -and !($existing | Where-Object { $_.Pid -notin $run.Residual -or $_.Name -notin 'XboxPcAppFT.exe','XboxPcTray.exe' })
        $clean = $code -eq 0 -and $run.Outcome -eq 'success' -and !$run.Residual.Count
        if ((!$resident -and !$clean) -or $run.Unreadable.Count -or $run.Ambiguous.Count -or $run.ExitCode -ne 0 -or
            !$run.HostExitMs -or $run.Samples[-1].Ms -lt $run.HostExitMs + 5000 -or !$run.ContentMs -or
            ($Scenario -eq 'warm' -and !$run.InteractiveMs) -or
            ($run.Processes | Where-Object { $_.Owner -ne 'resident' -and ($null -eq $_.ExitMs -or $_.ExitCode -ne 0) })) {
            throw "Review Xbox trial in block $i. Original result retained."
        }
    }
}
