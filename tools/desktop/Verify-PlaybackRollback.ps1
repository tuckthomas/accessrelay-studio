#Requires -Version 7.5
# Use an isolated local playback result from Measure-Playback.ps1 and two shipping publications.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Previous,
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$RecordingFixture,
    [Parameter(Mandatory)][string]$SourceHelper,
    [string]$EvidenceRoot = (Join-Path $env:TEMP 'AccessRelay-PlaybackRollback')
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Benchmarks/Assert-DiagnosticFrames.ps1')
. (Join-Path $PSScriptRoot 'Benchmarks/VerificationWindow.ps1')
$helper = (Resolve-Path -LiteralPath $SourceHelper).Path
if ([IO.Path]::GetFileName($helper) -ine 'WindowsVerification.exe') { throw 'Use the Windows verification helper.' }
$seed = (Resolve-Path -LiteralPath $RecordingFixture).Path
$scenario = Get-Content -Raw -LiteralPath $env:ACCESSRELAY_GAME_FIXTURE | ConvertFrom-Json
if ($scenario.gameId -cnotmatch '^[a-z0-9][a-z0-9-]{0,59}$') { throw 'Invalid fixture game identifier.' }
$profile = @(Get-ChildItem -LiteralPath "$seed/Plugins/$($scenario.gameId)/Profiles" -Filter '*.json' -File)
if (!(Test-Path -LiteralPath "$seed/fixture-hd") -or $profile.Count -ne 1 -or
    (Get-Content -LiteralPath $profile[0].FullName -Raw | ConvertFrom-Json).profile.name -ne 'Local playback qualification') {
    throw 'Use a synthetic result from Measure-Playback.ps1.'
}
$old = (Resolve-Path -LiteralPath $Previous).Path
$new = (Resolve-Path -LiteralPath $Candidate).Path
foreach ($file in $old,$new) {
    $folder = Split-Path -Parent $file
    if ([IO.Path]::GetFileName($file) -ine 'AccessRelayStudio.exe' -or
        [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes("$folder/AccessRelayStudio.dll")).Contains('PlaybackFixture')) {
        throw 'Use production publications without fixture support.'
    }
}
if ((Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $old) 'AccessRelayStudio.dll')).Hash -eq
    (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $new) 'AccessRelayStudio.dll')).Hash) {
    throw 'The two applications are the same build.'
}
$root = (New-Item -ItemType Directory -Path (Join-Path $EvidenceRoot ([guid]::NewGuid().ToString('N')))).FullName
$fixture = (New-Item -ItemType Directory -Path (Join-Path $root 'fixture')).FullName
[IO.File]::WriteAllText("$fixture/fixture-rollback", "synthetic-account-v1")
$verifier = Join-Path $PSScriptRoot 'Verification/DesktopEvidenceVerification.csproj'
dotnet build $verifier -c Release -v:q | Out-Host
if ($LASTEXITCODE) { throw 'Account verifier build failed.' }
$areas = 'ControllerProfiles','Preferences','Plugins','Vision','VisionDiagnostics','GamePacks'
foreach ($area in $areas) {
    $from = Get-Item -LiteralPath (Join-Path $seed $area)
    if ($from.LinkType -or (Get-ChildItem -LiteralPath $from.FullName -Recurse -Attributes ReparsePoint)) {
        throw 'A fixture must contain only plain files and directories.'
    }
    Copy-Item -LiteralPath $from.FullName -Destination (Join-Path $fixture $area) -Recurse
}
function Test-Clip {
    $clips = @(Get-ChildItem -LiteralPath "$fixture/VisionDiagnostics" -Recurse -File -Filter diagnostic.json)
    if ($clips.Count -ne 1) { throw 'Expected one complete recording.' }
    Assert-DiagnosticFrames $clips[0].FullName
}
function Get-ContentHashes {
    $result = @{}
    foreach ($area in ($areas + 'Calibration')) {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $fixture $area) -File -Recurse) {
            $result[[IO.Path]::GetRelativePath($fixture,$file.FullName)] = (Get-FileHash -LiteralPath $file.FullName).Hash
        }
    }
    return $result
}
function Invoke-ProfileVisit([string]$Name, [string]$Target) {
    $mode = if ($Name -eq 'before') { 'seed' } else { 'read' }
    do { $port = Get-Random -Minimum 18000 -Maximum 35000 }
    while (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue)
    $env:ACCESSRELAY_BENCHMARK_TRACE = Join-Path $root "$Name.jsonl"
    $dir = Split-Path -Parent $Target
    dotnet run --project $verifier -c Release --no-build -- --rollback-account (Split-Path -Parent $old) $dir $fixture | Out-Host
    if ($LASTEXITCODE) { throw "Account compatibility failed on $Name." }
    $start = [Diagnostics.Stopwatch]::StartNew()
    $app = Start-Process -FilePath $Target -WorkingDirectory $dir -PassThru -WindowStyle Hidden -ArgumentList @(
        '--ui-verification-data', ('"' + $fixture + '"'), '--ui-offline', '--ui-debug-port', $port)
    $null = $app.Handle
    try {
        do {
            Start-Sleep -Milliseconds 100
            $app.Refresh()
            if ($app.HasExited -or $start.Elapsed.TotalSeconds -gt 45) { throw "Failed to reach the isolated host in $Name." }
            $listener = @(Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue)
        } until ($listener.Count -and (Test-StudioVerificationHost $app))
        $browserIds = @($listener.OwningProcess | Sort-Object -Unique)
        $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($app.Id) AND Name='msedgewebview2.exe'")
        if ($browserIds.Count -ne 1 -or $browserIds[0] -notin $children.ProcessId -or
            @($listener | Where-Object LocalAddress -notin '127.0.0.1','::1').Count) {
            throw 'Refusing an unrelated WebView.'
        }
        $browser = Get-Process -Id $browserIds[0]
        $null = $browser.Handle
        node (Join-Path $PSScriptRoot 'Verify-DesktopBridge.cjs') --endpoint "http://127.0.0.1:$port" --data-root $fixture --playback-roundtrip $mode --browser-pid $browser.Id | Out-Host
        if ($LASTEXITCODE) { throw "Profile check failed on $Name." }
        $stop = [Diagnostics.Stopwatch]::StartNew()
        if (!$app.CloseMainWindow()) { throw "Close request failed on $Name." }
        if (!$app.WaitForExit(30000)) { throw "Host did not exit on $Name." }
        if (!$browser.WaitForExit(5000)) { throw "Browser did not exit on $Name." }
        if ($app.ExitCode -ne 0 -or $browser.ExitCode -ne 0) {
            throw "Unexpected exit on $Name. Host $($app.ExitCode), browser $($browser.ExitCode)."
        }
        $stop.Stop()
        $op = if ($mode -eq 'seed') { 'create' } else { 'read' }
        & $helper --rollback-calibration $fixture $op | Out-Host
        if ($LASTEXITCODE) { throw "Calibration test failed on $Name." }
        Test-Clip | Out-Host
        return [pscustomobject]@{
            Visit=$Name; HostSha256=(Get-FileHash -LiteralPath "$dir/AccessRelayStudio.dll").Hash
            HostExit=$app.ExitCode; BrowserExit=$browser.ExitCode; CloseMs=$stop.ElapsedMilliseconds
        }
    } finally {
        if (!$app.HasExited) {
            $null = $app.CloseMainWindow()
            if (!$app.WaitForExit(15000)) { Write-Warning 'Test app awaiting normal close.' }
        }
    }
}
$originalTrace = $env:ACCESSRELAY_BENCHMARK_TRACE
try {
    Test-Clip
    $initial = $null
    foreach ($name in 'before','upgrade','rollback','reinstall') {
        $target = if ($name -in 'before','rollback') { $old } else { $new }
        $visit = Invoke-ProfileVisit $name $target
        $actual = Get-ContentHashes
        if (!$initial) { $initial = $actual }
        if ($actual.Count -ne $initial.Count) { throw "File count changed on $name." }
        foreach ($key in $initial.Keys) {
            if ($actual[$key] -ne $initial[$key]) { throw "Content changed in $($key.Split([IO.Path]::DirectorySeparatorChar)[0]) on $name." }
        }
        $visit | Add-Member -NotePropertyName FilesVerified -NotePropertyValue $actual.Count
        $visit | Export-Csv -LiteralPath "$root/visits.csv" -NoTypeInformation -Append
        Write-Output "PASS $name verified $($actual.Count) profile, add-on, calibration, preference and recording files."
    }
} finally {
    $env:ACCESSRELAY_BENCHMARK_TRACE = $originalTrace
    Write-Output "Local evidence in $root"
}
