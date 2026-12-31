#Requires -Version 7.5
[CmdletBinding(DefaultParameterSetName='Publish')]
param(
    [Parameter(ParameterSetName='Guard', Mandatory)][switch]$GuardOnly,
    [Parameter(ParameterSetName='Guard', Mandatory)][string]$BuildOutput,
    [Parameter(ParameterSetName='Guard', Mandatory)][string]$PublishOutput
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'StudioLocal.ps1')
$source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$project = Join-Path $source 'src\AccessRelayStudio'
$root = Join-Path $source 'artifacts\Experimental'
$work = Join-Path $root 'staging'
$stage = Join-Path $work 'App'
$live = Join-Path $root 'App'
$old = Join-Path $root 'previous'
$enrollment = Get-StudioLocalEnrollment
if ($enrollment -and $source -eq $enrollment.Source) {
    throw 'Use a separate checkout for Experimental. This checkout delivers Stable.'
}
foreach ($path in $root,$work,$stage,$live,$old,(Join-Path $root 'Data'),(Join-Path $root 'publish.lock')) {
    if ((Resolve-StudioPath $path) -ne $path) { throw "Unexpected redirection at $path." }
    if ($enrollment) {
        $stable = [IO.Path]::TrimEndingDirectorySeparator((Resolve-StudioPath $enrollment.Install))
        if ($path -eq $stable -or $path.StartsWith($stable + '\', [StringComparison]::OrdinalIgnoreCase) -or
            $stable.StartsWith($path + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Experimental and Stable installation paths must be disjoint.'
        }
    }
}
if ($GuardOnly) {
    $output = [IO.Path]::TrimEndingDirectorySeparator((Resolve-StudioPath $BuildOutput))
    if ($env:STUDIO_EXPERIMENTAL_STAGE -ne $work -or
        !$output.StartsWith($work + '\obj\', [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::TrimEndingDirectorySeparator((Resolve-StudioPath $PublishOutput)) -ne $stage) {
        throw 'Use scripts/Publish-Experimental.ps1 to build this channel.'
    }
    return
}

function Assert-ExperimentalPackage([string]$Path) {
    foreach ($relative in 'AccessRelayStudio.exe','AccessRelayStudio.dll','AccessRelay.MediaEngine.dll',
        'DesktopUi/index.html','DesktopUi/preferences.html','Scene/Viewer/viewer.bundle.js','SDL3.dll',
        'e_sqlite3.dll','onnxruntime.dll','Notices/XalNode-LICENSE.txt','Notices/Lua-LICENSE.txt',
        'VirtualController/AccessRelay.VirtualXboxHost.exe','VirtualMicrophone/AccessRelay.VirtualMicHost.exe') {
        $file = [IO.Path]::GetFullPath((Join-Path $Path $relative))
        if ((Resolve-StudioPath $file) -ne $file -or !(Test-Path -LiteralPath $file -PathType Leaf) -or
            (Get-Item -LiteralPath $file).Length -eq 0) { throw "Missing or redirected Experimental component $relative." }
    }
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $Path 'AccessRelayStudio.dll')).ProductName -ne 'AccessRelay Studio Experimental') {
        throw 'Refusing to activate a package from another channel.'
    }
}

function Remove-ExperimentalOutput([string]$Path) {
    if ($Path -notin $work,$old -or (Resolve-StudioPath $Path) -ne $Path) { throw 'Unexpected scratch path.' }
    if (!(Test-Path -LiteralPath $Path)) { return }
    if (Get-ChildItem -LiteralPath $Path -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1) {
        throw "Refusing to remove a linked tree at $Path."
    }
    Remove-Item -LiteralPath $Path -Recurse -Force
}

[void][IO.Directory]::CreateDirectory($root)
$lease = [IO.File]::Open((Join-Path $root 'publish.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
$previous = @{}
try {
    if (Get-Process -Name AccessRelayStudio -ErrorAction SilentlyContinue) {
        throw 'Close Studio before publishing Experimental. No process was stopped.'
    }
    if (Test-Path -LiteralPath $old) {
        Assert-ExperimentalPackage $old
        if (!(Test-Path -LiteralPath $live)) { [IO.Directory]::Move($old,$live) }
        else { Assert-ExperimentalPackage $live; Remove-ExperimentalOutput $old }
    }
    if (Test-Path -LiteralPath $live) { Assert-ExperimentalPackage $live }
    if (Test-Path -LiteralPath $work) {
        if (!(Test-Path -LiteralPath (Join-Path $work '.studio-experimental'))) { throw 'Unknown staging directory.' }
        Remove-ExperimentalOutput $work
    }
    [void][IO.Directory]::CreateDirectory($work)
    [IO.File]::WriteAllText((Join-Path $work '.studio-experimental'), 'scratch')
    try {
        foreach ($name in 'STUDIO_LOCAL_STAGE','STUDIO_EXPERIMENTAL_STAGE','TEMP','TMP','CARGO_BUILD_JOBS') {
            $previous[$name] = [Environment]::GetEnvironmentVariable($name)
        }
        $env:STUDIO_LOCAL_STAGE = '1'
        $env:STUDIO_EXPERIMENTAL_STAGE = $work
        $env:TEMP = $env:TMP = [IO.Directory]::CreateDirectory((Join-Path $work 'temp')).FullName
        $env:CARGO_BUILD_JOBS = '1'
        $pnpm = Join-Path $PSScriptRoot 'Invoke-StudioPnpm.ps1'
        $viewer = Join-Path $project 'Viewer'
        foreach ($folder in (Join-Path $project 'DesktopUi'),$viewer) {
            & $pnpm --dir $folder install --frozen-lockfile
            if ($LASTEXITCODE) { throw "Cannot restore $folder." }
        }
        & (Join-Path $PSScriptRoot 'Build-DesktopUi.ps1')
        & dotnet publish (Join-Path $project 'AccessRelayStudio.csproj') -c Release -m:1 --artifacts-path (Join-Path $work 'obj') -o $stage -p:StudioExperimental=true -p:UseSharedCompilation=false
        if ($LASTEXITCODE) { throw 'Experimental publish failed.' }
        & $pnpm --dir $viewer run bundle "--outfile=$(Join-Path $stage 'Scene/Viewer/viewer.bundle.js')"
        if ($LASTEXITCODE) { throw 'Viewer bundle failed.' }
        & (Join-Path $PSScriptRoot 'Build-VirtualDevices.ps1') -LocalStageDirectory $stage -TargetDirectory (Join-Path $work 'devices')
        Assert-ExperimentalPackage $stage
        if (Test-Path -LiteralPath $live) { [IO.Directory]::Move($live,$old) }
        try { [IO.Directory]::Move($stage,$live) }
        catch {
            if (Test-Path -LiteralPath $old) { [IO.Directory]::Move($old,$live) }
            throw
        }
        Remove-ExperimentalOutput $old
        Write-Host "Experimental is ready in $live. Its profiles and add-ons live in the sibling Data directory."
    } finally {
        foreach ($entry in $previous.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key,$entry.Value) }
        Remove-ExperimentalOutput $work
    }
} finally { $lease.Dispose() }
