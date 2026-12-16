#Requires -Version 7.5
# Run after building DesktopBenchmarks and the fixture-only Release. See README.md.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Studio,
    [Parameter(Mandatory)][string]$GStreamerRoot,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_-]{1,48}$')][string]$Batch,
    [string]$GamePacks = 'artifacts/benchmarks/fixtures/one/GamePacks',
    [ValidateRange(30,900)][int]$Seconds = 600,
    [ValidateRange(1,10)][int]$Pairs = 3,
    [switch]$Outage,
    [string]$Evidence = (Join-Path $env:TEMP 'AccessRelay-HdPlayback')
)
$ErrorActionPreference = 'Stop'
$bench = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'bin/Release/net10.0-windows10.0.26100.0/DesktopBenchmarks.exe')).Path
$file = (Resolve-Path -LiteralPath $Studio).Path
$packs = (Resolve-Path -LiteralPath $GamePacks).Path
$bin = Split-Path -Parent $file
if (!(Test-Path -LiteralPath (Join-Path $bin 'Fixtures/bars-320x180.h264')) -or
    ![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $bin 'AccessRelayStudio.dll'))).Contains('PlaybackFixture')) {
    throw 'The fixture-only desktop build is required.'
}
if (Test-Path -LiteralPath "artifacts/benchmarks/runs/$Batch") { throw 'Use a fresh batch.' }
$work = (New-Item -ItemType Directory -Path (Join-Path $Evidence $Batch)).FullName
$old = $env:GSTREAMER_1_0_ROOT_MSVC_X86_64
try {
    $env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = (Resolve-Path -LiteralPath $GStreamerRoot).Path
    $order = 0
    for ($pair = 1; $pair -le $Pairs; $pair++) {
        $modes = if ($pair % 2) { 'auto','cpu' } else { 'cpu','auto' }
        foreach ($mode in $modes) {
            ++$order
            $fixture = (New-Item -ItemType Directory -Path (Join-Path $work "$order-$mode")).FullName
            Copy-Item -LiteralPath $packs -Destination "$fixture/GamePacks" -Recurse
            $null = New-Item -Path "$fixture/fixture-hd" -ItemType File
            do { $port = Get-Random -Minimum 18000 -Maximum 35000 }
            while (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue)
            $flags = @()
            if ($mode -eq 'cpu') { $flags += '--cpu-color' }
            if ($Outage) {
                $flags += '--outage'
                $null = New-Item -Path "$fixture/fixture-watch-cut" -ItemType File
            }
            & $bench --studio $file --fixture $fixture --profile one --scenario hd-workload --label $mode --order $order --batch $Batch --workload-seconds $Seconds --player-port $port --trace --gpu-samples @flags
            if ($LASTEXITCODE) { throw "Investigate playback trial $order before continuing." }
        }
    }
} finally {
    $env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = $old
    "Local recordings in $work"
}
