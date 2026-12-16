#Requires -Version 7.5
# Run manually from the repository root with prepared profiles. Never close an existing process here.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Control,
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_-]{1,48}$')][string]$Batch,
    [Parameter(Mandatory)][ValidateSet('setup','warm','content','probe','idle','trace')][string]$Scenario,
    [Parameter(Mandatory)][ValidateRange(1,100)][int]$Blocks,
    [ValidateRange(1,100)][int]$FirstBlock = 1,
    [string]$FixtureRoot = 'artifacts/benchmarks/fixtures',
    [ValidateSet('empty','one','all15')][string]$Profile = 'all15',
    [ValidatePattern('^[a-zA-Z0-9_-]{1,40}$')][string]$ControlLabel = 'shipping',
    [ValidatePattern('^[a-zA-Z0-9_-]{1,40}$')][string]$CandidateLabel = 'full',
    [switch]$WaitForForeground,
    [switch]$IncludeNative
)
$ErrorActionPreference = 'Stop'
if ($WaitForForeground -and $Scenario -ne 'warm') { throw 'Foreground wait applies to keyboard launches only.' }
$bench = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'bin/Release/net10.0-windows10.0.26100.0/DesktopBenchmarks.exe')).Path
$apps = @((Resolve-Path -LiteralPath $Control).Path,(Resolve-Path -LiteralPath $Candidate).Path)
$labels = @($ControlLabel,$CandidateLabel,'native')
if (@($labels | Sort-Object -Unique).Count -ne 3) { throw 'Choose distinct labels. Native is reserved for the candidate native Home.' }
$fixture = (Resolve-Path -LiteralPath (Join-Path $FixtureRoot $Profile)).Path
$expected = @{empty=0; one=1; all15=15}[$Profile]
$packs = @(Get-ChildItem -LiteralPath "$fixture/GamePacks" -Directory | Where-Object { Test-Path -LiteralPath "$($_.FullName)/pack.json" })
if ($packs.Count -ne $expected -or !(Test-Path -LiteralPath "$fixture/ControllerProfiles" -PathType Container)) {
    throw 'Fixture does not match the selected profile.'
}
$runPath = [IO.Path]::GetFullPath("artifacts/benchmarks/runs/$Batch")
if (Test-Path -LiteralPath $runPath) { throw 'Use a fresh batch to keep interrupted attempts.' }
foreach ($file in $apps) {
    $bin = Split-Path -Parent $file
    if ([IO.Path]::GetFileName($file) -ine 'AccessRelayStudio.exe' -or
        (Test-Path -LiteralPath "$bin/Fixtures/bars-320x180.h264") -or
        [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes("$bin/AccessRelayStudio.dll")).Contains('PlaybackFixture')) {
        throw 'Supply ordinary Studio publications.'
    }
}
# All six build orders occur once in six blocks. Two-build blocks alternate AB and BA.
$first = $FirstBlock - 1
if ($first + $Blocks -gt 100) { throw 'The last block must be 100 or lower.' }
$order = $first * (2 + [int]$IncludeNative.IsPresent)
for ($block = $first; $block -lt $first + $Blocks; ++$block) {
    $sequence = if ($IncludeNative) { @('012','210','120','021','201','102')[$block % 6] }
        else { @('01','10')[$block % 2] }
    foreach ($step in $sequence.ToCharArray()) {
        if (Get-Process -Name AccessRelayStudio,AccessRelayStudio.Mcp -ErrorAction SilentlyContinue) {
            throw 'Studio already running. Inspect ownership before continuing.'
        }
        $slot = [int]::Parse($step.ToString())
        $order++
        $options = @('--studio',$apps[[math]::Min(1,$slot)],'--fixture',$fixture,'--label',$labels[$slot],
            '--profile',$Profile,'--scenario',$Scenario,'--order',$order,'--batch',$Batch)
        if ($slot -eq 2) { $options += '--native-home' }
        if ($WaitForForeground) { $options += '--wait-for-foreground' }
        switch ($Scenario) {
            'setup' { $options += '--content-only' }
            'content' { $options += '--content-only' }
            'probe' { $options += '--probe' }
            'idle' { $options += '--idle' }
            'trace' { $options += @('--trace','--content-only') }
        }
        & $bench @options
        if ($LASTEXITCODE) { throw "Inspect $Batch attempt $order before any further runs." }
    }
}
