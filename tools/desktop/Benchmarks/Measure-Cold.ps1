#Requires -Version 7.5
# Run manually once after a fresh Windows restart. Never restart or change a setting here.
[CmdletBinding(DefaultParameterSetName='Check')]
param(
    [Parameter(Mandatory,ParameterSetName='Check')][switch]$CheckOnly,
    [Parameter(Mandatory,ParameterSetName='Studio')][string]$Studio,
    [Parameter(Mandatory,ParameterSetName='Studio')][string]$Fixture,
    [Parameter(ParameterSetName='Studio')][switch]$NativeHome,
    [Parameter(Mandatory,ParameterSetName='Xbox')][version]$Xbox,
    [Parameter(Mandatory,ParameterSetName='Xbox')][ValidateSet('insiders','retail','labs')][string]$Channel,
    [Parameter(Mandatory,ParameterSetName='Xbox')][string]$Content,
    [Parameter(Mandatory,ParameterSetName='Xbox')][string]$From,
    [Parameter(Mandatory,ParameterSetName='Xbox')][string]$To,
    [Parameter(Mandatory,ParameterSetName='Studio')][Parameter(Mandatory,ParameterSetName='Xbox')]
    [ValidatePattern('^[a-zA-Z0-9._-]{1,48}$')][string]$Label,
    [Parameter(Mandatory,ParameterSetName='Studio')][Parameter(Mandatory,ParameterSetName='Xbox')]
    [ValidatePattern('^[a-zA-Z0-9._-]{1,48}$')][string]$Profile,
    [Parameter(Mandatory,ParameterSetName='Studio')][Parameter(Mandatory,ParameterSetName='Xbox')]
    [ValidateRange(1,10000)][int]$Order,
    [ValidatePattern('^[a-zA-Z0-9_-]{1,48}$')][string]$Batch = 'cold'
)
$ErrorActionPreference = 'Stop'
$bench = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'bin/Release/net10.0-windows10.0.26100.0/DesktopBenchmarks.exe')).Path
$event = Get-WinEvent -FilterHashtable @{
    LogName = 'System'
    ProviderName = 'Microsoft-Windows-Kernel-General'
    Id = 12
} -MaxEvents 1
$boot = $event.TimeCreated.ToUniversalTime()
$lastStart = (Get-CimInstance -ClassName Win32_OperatingSystem).LastBootUpTime.ToUniversalTime()
if ([math]::Abs(($boot - $lastStart).TotalSeconds) -gt 5) { throw 'Windows boot records disagree.' }
$root = [IO.Path]::GetFullPath('artifacts/benchmarks')
$receipt = Join-Path $root "boots/$($boot.Ticks).csv"
$active = @(Get-Process -Name AccessRelayStudio,AccessRelayStudio.Mcp,AccessRelayChooser,AccessRelay.PlayerExperiment,XboxPcApp,XboxPcAppCE,XboxPcAppFeO -ErrorAction SilentlyContinue)
$runs = Join-Path $root 'runs'
$previous = if (Test-Path -LiteralPath $runs) {
    Get-ChildItem -LiteralPath $runs -Filter '*.json' -Recurse -File |
        Where-Object LastWriteTimeUtc -ge $boot | Select-Object -First 1
}
$blocked = @(
    if (Test-Path -LiteralPath $receipt) { 'boot reserved' }
    if ($previous) { 'prior benchmark activity' }
    if ($active.Count) { 'application already running' }
)
if ($CheckOnly) {
    return [pscustomobject]@{BootUtc=$boot; Eligible=($blocked.Count -eq 0); Reasons=($blocked -join ', ')}
}
if ($blocked.Count) { throw "Cannot count a cold launch ($($blocked -join ', '))." }
$arguments = @('--scenario','cold','--order',$Order,'--label',$Label,'--batch',$Batch,'--profile',$Profile)
if ($PSCmdlet.ParameterSetName -eq 'Studio') {
    $arguments += @('--studio',(Resolve-Path -LiteralPath $Studio).Path,'--fixture',(Resolve-Path -LiteralPath $Fixture).Path)
    if ($NativeHome) { $arguments += '--native-home' }
} else {
    $arguments += @('--xbox',$Xbox.ToString(),'--channel',$Channel,'--content',$Content,'--from',$From,'--to',$To)
}
# Reserve before starting. Failed or interrupted attempts consume this boot too.
$null = [IO.Directory]::CreateDirectory((Split-Path -Parent $receipt))
$claim = [IO.File]::Open($receipt, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $header = "BootUtc,LaunchRequestUtc,Label,Batch,Order"
    $row = "$($boot.ToString('O')),$([datetime]::UtcNow.ToString('O')),$Label,$Batch,$Order"
    $claim.Write([Text.Encoding]::UTF8.GetBytes($header + [Environment]::NewLine + $row))
} finally { $claim.Dispose() }
& $bench @arguments
if ($LASTEXITCODE) { throw "Review the failed cold attempt $Order. Keep the boot receipt." }
