#Requires -Version 5.1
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
    [Parameter(ParameterSetName='Xbox')][ValidatePattern('^[a-zA-Z0-9._-]{1,64}$')][string]$LabsRevision,
    [Parameter(ParameterSetName='Xbox')][switch]$ConfirmedLabsGroup,
    [Parameter(ParameterSetName='Studio')][Parameter(ParameterSetName='Xbox')][switch]$FirstLaunch,
    [Parameter(Mandatory,ParameterSetName='Studio')][Parameter(Mandatory,ParameterSetName='Xbox')]
    [ValidatePattern('^[a-zA-Z0-9._-]{1,48}$')][string]$Label,
    [Parameter(Mandatory,ParameterSetName='Studio')][Parameter(Mandatory,ParameterSetName='Xbox')]
    [ValidatePattern('^[a-zA-Z0-9._-]{1,48}$')][string]$Profile,
    [Parameter(Mandatory,ParameterSetName='Studio')][Parameter(Mandatory,ParameterSetName='Xbox')]
    [ValidateRange(1,10000)][int]$Order,
    [ValidatePattern('^[a-zA-Z0-9_-]{1,48}$')][string]$Batch = 'cold'
)
$ErrorActionPreference = 'Stop'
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
$active = @(Get-Process -Name AccessRelay*,DesktopBenchmarks,XboxPcApp,XboxPcAppCE,XboxPcAppFeO,XboxPcAppFT,XboxPcTray,XboxPartyChatHost -ErrorAction SilentlyContinue)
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
    return [pscustomobject]@{BootUtc=$boot; Eligible=($blocked.Count -eq 0); FirstLaunchConfirmationRequired=$true; Reasons=($blocked -join ', ')}
}
if ($blocked.Count) { throw "Cannot count a cold launch ($($blocked -join ', '))." }
if (!$FirstLaunch) { throw 'Use -FirstLaunch only after a Windows restart with neither app opened since boot.' }
. "$PSScriptRoot/BenchmarkPaths.ps1"
$bench = Get-BenchmarkRunner
$attempt = [guid]::NewGuid().ToString('N')
$arguments = @('--scenario','cold','--order',$Order,'--label',$Label,'--batch',$Batch,'--profile',$Profile,
    '--accessible-home','--boot-id',$boot.Ticks.ToString(),'--attempt',$attempt)
if ($PSCmdlet.ParameterSetName -eq 'Studio') {
    if (!(Test-Path -LiteralPath $Studio -PathType Leaf) -or !(Test-Path -LiteralPath $Fixture -PathType Container)) {
        throw 'An executable and an existing isolated data folder are required.'
    }
    $arguments += @('--studio',(Resolve-Path -LiteralPath $Studio).Path,'--fixture',(Resolve-Path -LiteralPath $Fixture).Path)
    if ($NativeHome) { $arguments += '--native-home' }
} else {
    if ($Channel -eq 'labs') {
        if (!$ConfirmedLabsGroup -or !$LabsRevision) { throw 'Confirm Xbox Labs in PC Gaming and supply the in-app revision.' }
        & $bench --check-xbox $Xbox.ToString() labs
        if ($LASTEXITCODE) { throw 'The designated Labs host is not registered for this package.' }
        $arguments += @('--labs-revision',$LabsRevision)
    } else {
        if ($ConfirmedLabsGroup -or $LabsRevision) { throw 'Use Labs metadata only with -Channel labs.' }
        & $bench --check-xbox $Xbox.ToString()
        if ($LASTEXITCODE) { throw 'Unexpected Xbox installation.' }
    }
    $arguments += @('--xbox',$Xbox.ToString(),'--channel',$Channel,'--content',$Content,'--from',$From,'--to',$To)
}
# Reserve before starting. Failed or interrupted attempts consume this boot too.
$null = [IO.Directory]::CreateDirectory((Split-Path -Parent $receipt))
$claim = [IO.File]::Open($receipt, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $header = "BootUtc,LaunchRequestUtc,Label,Batch,Order,Profile,Attempt,EventRecordId,FirstLaunch"
    $row = "$($boot.ToString('O')),$([datetime]::UtcNow.ToString('O')),$Label,$Batch,$Order,$Profile,$attempt,$($event.RecordId),True"
    $bytes = [Text.Encoding]::UTF8.GetBytes($header + [Environment]::NewLine + $row)
    $claim.Write($bytes, 0, $bytes.Length)
} finally { $claim.Dispose() }
& $bench @arguments
if ($LASTEXITCODE) { throw "Review the failed cold attempt $Order. Keep the boot receipt." }
