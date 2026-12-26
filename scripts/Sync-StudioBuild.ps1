#Requires -Version 7.5
# Shared build gate for the beta publisher, desktop UI and Windows host.
[CmdletBinding()]
param(
    [switch]$VerifyOnly,
    [switch]$Rebuild,
    [switch]$SkipVirtualDeviceTests,
    [switch]$GuardOnly,
    [switch]$ProbeOnly,
    [string]$InstallDirectory,
    [string]$BuildOutput,
    [string]$PublishOutput
)

$ErrorActionPreference = 'Stop'
# Only the in-app publisher may ask the requesting Studio window to restart.
# Do not pass this one-time request to build tools or the replacement app.
$restartPipe = $env:STUDIO_LOCAL_RESTART_PIPE
$env:STUDIO_LOCAL_RESTART_PIPE = $null
. (Join-Path $PSScriptRoot 'StudioLocal.ps1')
$allowReceipt = $InstallDirectory -or $GuardOnly -or $VerifyOnly
if ($ProbeOnly) {
    try {
        if (Get-StudioLocalEnrollment) { 'Local' }
    } catch [System.Security.SecurityException], [UnauthorizedAccessException] {
        # Ordinary builds must not silently install anything without enrollment.
        if ($GuardOnly -and $env:STUDIO_LOCAL_STAGE -eq '1' -and (Get-StudioLocalEnrollment -AllowReceipt)) { 'Local' }
    }
    return
}
$enrollment = Get-StudioLocalEnrollment -AllowReceipt:$allowReceipt
if (!$enrollment) {
    if ($InstallDirectory -or $VerifyOnly -or $Rebuild) { throw 'No Local Studio installation is enrolled on this PC.' }
    return
}
$source = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
Assert-StudioTarget $enrollment $source $InstallDirectory @($BuildOutput, $PublishOutput)
if ($GuardOnly) { return }

$install = $enrollment.Install
$project = Join-Path $source 'src/AccessRelayStudio'
$interface = Join-Path $project 'DesktopUi/dist'
$cache = Join-Path $source 'artifacts/LocalStudio'
$receipt = Join-Path $cache 'installed.json'
$update = Join-Path $install '.studio-update'
foreach ($folder in $cache, $update) {
    if ((Resolve-StudioPath $folder) -ne $folder) { throw "Unexpected redirect at $folder." }
    if (!$VerifyOnly) { [void][IO.Directory]::CreateDirectory($folder) }
}

function Confirm-StudioBuild($State) {
    if (![IO.File]::Exists($receipt)) { throw 'No verified local build yet.' }
    $last = Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json -AsHashtable
    if ($last.Source -ne $source -or $last.Install -ne $install -or $last.Hash -cne $State.Hash) {
        throw 'The installation is behind the working tree.'
    }
    Assert-StudioFiles $install $last.Files $interface
    if ($VerifyOnly -and $BuildOutput) {
        # Check the caller's MSBuild output independently of the verified beta.
        foreach ($name in $last.Files.Keys -like 'DesktopUi\*') {
            $item = Get-StudioAppPath $BuildOutput $name
            if (![IO.File]::Exists($item) -or (Get-StudioFileHash $item) -cne $last.Files[$name]) {
                throw "The Windows build output has a missing or stale UI file. Check $item."
            }
        }
    }
    Assert-StudioUnchanged $source $State
    Write-Host "Verified $($last.Files.Count) files in $install against $($State.Count) working-tree paths ($($State.Hash.Substring(0,12)))."
}

function Remove-StudioScratch([string]$Parent, [string]$Path) {
    # Only this invocation's randomly named, direct child may be removed.
    if ([IO.Path]::GetDirectoryName($Path) -ne $Parent -or [IO.Path]::GetFileName($Path) -cnotmatch '^build-[a-f0-9]{16}$' -or
        (Resolve-StudioPath $Path) -ne $Path) { throw "Unexpected scratch path $Path." }
    if ([IO.Directory]::Exists($Path)) { Remove-Item -LiteralPath $Path -Recurse -Force }
}

function Build-StudioPackage([string]$Stage, [string]$Build, [hashtable]$RetainedDrivers) {
    $viewer = Join-Path $project 'Viewer'
    $pnpmScript = Join-Path $PSScriptRoot 'Invoke-StudioPnpm.ps1'
    $previous = $env:STUDIO_LOCAL_STAGE
    try {
        $env:STUDIO_LOCAL_STAGE = '1'
        foreach ($folder in (Join-Path $project 'DesktopUi'), $viewer) {
            & $pnpmScript --dir $folder install --frozen-lockfile
            if ($LASTEXITCODE) { throw "Cannot restore dependencies in $folder." }
        }
        & (Join-Path $PSScriptRoot 'Build-DesktopUi.ps1')
        # Vite must finish before MSBuild evaluates the bundle glob. Never reuse intermediate assemblies.
        & dotnet publish (Join-Path $project 'AccessRelayStudio.csproj') -c Release --artifacts-path $Build -o $Stage -v:minimal -m:1 -p:UseSharedCompilation=false -p:StudioLocalStage=true -p:RequireVirtualMicrophone=false
        if ($LASTEXITCODE) { throw 'The local Studio publish failed.' }
        & $pnpmScript --dir $viewer run bundle "--outfile=$(Join-Path $Stage 'Scene/Viewer/viewer.bundle.js')"
        if ($LASTEXITCODE) { throw 'The controller viewer build failed.' }
        if ([IO.File]::Exists((Join-Path $install 'VirtualController/AccessRelay.VirtualXboxHost.exe')) -or
            [IO.File]::Exists((Join-Path $install 'VirtualMicrophone/AccessRelay.VirtualMicHost.exe')) -or
            [IO.File]::Exists((Join-Path $Stage 'VirtualController/AccessRelay.VirtualXboxHost.exe')) -or
            [IO.File]::Exists((Join-Path $Stage 'VirtualMicrophone/AccessRelay.VirtualMicHost.exe'))) {
            & (Join-Path $PSScriptRoot 'Build-VirtualDevices.ps1') -LocalStageDirectory $Stage -RetainedDrivers $RetainedDrivers -TargetDirectory (Join-Path $cache 'devices') -SkipVirtualDeviceTests:$SkipVirtualDeviceTests
        }
    } finally { $env:STUDIO_LOCAL_STAGE = $previous }
}

function Publish-StudioWorkingTree($State, [int]$Attempt) {
    $id = 'build-' + [guid]::NewGuid().ToString('N').Substring(0, 16)
    $scratch = Join-Path $cache $id
    $work = Join-Path $update $id
    $stage = Join-Path $scratch 'app'
    $finished = $false
    [void](New-Item -Path $scratch -ItemType Directory)
    try {
        Write-Host "Building Studio from $($state.Count) paths in $source ($($state.Hash.Substring(0,12)))."
        $retainedDrivers = @{}
        Build-StudioPackage $stage (Join-Path $scratch 'obj') $retainedDrivers | Out-Host
        # A parallel edit invalidates the entire staging area, even if HEAD did not move.
        $latest = Get-StudioSourceState $source
        if ($latest.Hash -cne $state.Hash) {
            if ($Attempt -ge 3) { throw 'Studio sources kept changing across three builds. The installation was left alone.' }
            Write-Host 'Studio sources changed during compilation. Discarding this build and retrying from the working tree.'
            return $false
        }
        foreach ($name in 'AccessRelayStudio.exe', 'AccessRelayStudio.dll', 'AccessRelayUpdater.exe') {
            $version = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $stage $name)).ProductVersion
            if (!$version.EndsWith('+' + $state.Commit)) { throw "Unexpected source revision for $name." }
        }
        $payload = Get-StudioPayload $stage $install
        foreach ($name in $retainedDrivers.Keys) {
            if ($payload.Changes.Contains($name) -or $payload.Files[$name] -cne $retainedDrivers[$name]) {
                throw "The retained USB/IP driver changed while building. Check $name."
            }
        }
        Assert-StudioFiles $stage $payload.Files $interface -Staged
        Assert-StudioCompilerInputs $source $stage
        Assert-StudioUnchanged $source $state
        Assert-StudioTarget (Get-StudioLocalEnrollment -AllowReceipt:$allowReceipt) $source $install @()
        [void](New-Item -Path $work -ItemType Directory)
        Install-StudioPayload $install $stage $work $payload {
            Assert-StudioFiles $install $payload.Files $interface
            Assert-StudioUnchanged $source $state
            Assert-StudioTarget (Get-StudioLocalEnrollment -AllowReceipt:$allowReceipt -StagedFiles $payload.Files) $source $install @()
        } -RestartPipe $restartPipe
        $record = [ordered]@{
            Source = $source; Install = $install; Commit = $state.Commit; Hash = $state.Hash
            Machine = [Environment]::MachineName; User = [Environment]::UserName
            UpdatedUtc = [datetime]::UtcNow; Files = $payload.Files
        }
        $pending = Join-Path $scratch 'installed.json'
        $record | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $pending
        [IO.File]::Move($pending, $receipt, $true)
        $finished = $true
        Write-Host "Updated $($payload.Changes.Count) files. Kept $($payload.Retained) files from the newer installed .NET runtime."
        Confirm-StudioBuild $state
        return $true
    } finally {
        if ($finished) { Remove-StudioScratch $update $work }
        Remove-StudioScratch $cache $scratch
    }
}

$lock = Join-Path $update 'update.lock'
if ((Resolve-StudioPath $lock) -ne $lock) { throw 'Unexpected Studio update lock path.' }
if ($VerifyOnly -and ![IO.File]::Exists($receipt)) { throw 'No verified local build yet.' }
$wait = [Diagnostics.Stopwatch]::StartNew()
$queued = $false
do {
    try {
        $lease = if ($VerifyOnly) { [IO.File]::Open($lock, 'Open', 'Read', 'Read') }
                 else { [IO.File]::Open($lock, 'OpenOrCreate', 'ReadWrite', 'None') }
        break
    } catch [IO.IOException] {
        if (($_.Exception.HResult -band 0xffff) -ne 32) { throw }
        if ($VerifyOnly -or $wait.Elapsed.TotalMinutes -ge 6) { throw 'Another Studio update is in progress.' }
        if (!$queued) { Write-Host 'Waiting for the active Studio update to finish.' }
        $queued = $true
        Start-Sleep -Milliseconds 500
    }
} while ($true)
try {
    Assert-StudioTarget (Get-StudioLocalEnrollment -AllowReceipt:$allowReceipt) $source $install @()
    $state = Get-StudioSourceState $source
    if (!$Rebuild -or $queued) {
        try {
            Confirm-StudioBuild $state
            return
        } catch {
            if ($VerifyOnly) { throw }
            Write-Host "$($_.Exception.Message) Rebuilding the enrolled Studio installation."
        }
    }
    foreach ($attempt in 1..3) {
        if ($attempt -gt 1) { $state = Get-StudioSourceState $source }
        if (Publish-StudioWorkingTree $state $attempt) { return }
    }
    throw 'No local installation was verified.'
} finally { $lease.Dispose() }
