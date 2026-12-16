#Requires -Version 7.5
# Observe only the given verification host and its WebView2 children. Never export IDs or command lines.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$HostId,
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$Csv,
    [ValidateRange(1, 120)][int]$Minutes = 60
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Csv) { throw 'Use a new output file.' }
$expected = (Get-Item -LiteralPath $Executable).FullName
$studio = Get-Process -Id $HostId
if ($studio.Path -ne $expected -or $studio.ProcessName -ne 'AccessRelayStudio' -or
    (Get-CimInstance Win32_Process -Filter "ProcessId=$HostId").CommandLine -notmatch '--ui-verification-data') {
    throw 'Expected an isolated Studio host.'
}
$start = $studio.StartTime.ToUniversalTime()
$paths = '\GPU Process Memory(*)\Dedicated Usage','\GPU Process Memory(*)\Shared Usage'
$until = $start.AddMinutes($Minutes).AddMinutes(2)
while (!$studio.HasExited -and [datetime]::UtcNow -lt $until) {
    $children = Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'"
    $browserIds = @($children | Where-Object { $_.ParentProcessId -eq $HostId -and $_.CreationDate.ToUniversalTime() -ge $start } |
        Select-Object -ExpandProperty ProcessId)
    $ids = @($HostId) + $browserIds + @($children | Where-Object { $_.ParentProcessId -in $browserIds -and $_.CreationDate.ToUniversalTime() -ge $start } |
        Select-Object -ExpandProperty ProcessId)
    if ($studio.HasExited) { break }
    $live = @(Get-Process -Id $ids -ErrorAction SilentlyContinue)
    $points = @((Get-Counter -Counter $paths -ErrorAction SilentlyContinue).CounterSamples | Where-Object {
        $_.InstanceName -match '^pid_(\d+)_' -and [int]$Matches[1] -in $ids -and $_.Status -in 0,1
    })
    if ($studio.HasExited) { break }
    $dedicated = @($points | Where-Object Path -Like '*\dedicated usage')
    $shared = @($points | Where-Object Path -Like '*\shared usage')
    [pscustomobject]@{
        ElapsedMs = [math]::Round(([datetime]::UtcNow - $start).TotalMilliseconds)
        Processes = $live.Count
        Handles = ($live | Measure-Object HandleCount -Sum).Sum
        Threads = @($live.Threads).Count
        PrivateCommitBytes = ($live | Measure-Object PrivateMemorySize64 -Sum).Sum
        DedicatedGpuBytes = if ($dedicated.Count) { [int64]($dedicated | Measure-Object CookedValue -Sum).Sum }
        SharedGpuBytes = if ($shared.Count) { [int64]($shared | Measure-Object CookedValue -Sum).Sum }
    } | Export-Csv -LiteralPath $Csv -Append -NoTypeInformation
    if ($studio.WaitForExit(5000)) { break }
}
