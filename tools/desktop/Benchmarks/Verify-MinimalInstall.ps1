#Requires -Version 7.5
# Rehearse the self-contained distribution in a fresh directory. Never touch the source installation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Release,
    [Parameter(Mandatory)][string]$SourceHelper,
    [Parameter(Mandatory)][string]$GamePacks,
    [string]$EvidenceRoot = (Join-Path $env:TEMP 'AccessRelay-PortableCheck')
)
$ErrorActionPreference = 'Stop'
$source = (Get-Item -LiteralPath $Release).FullName
$helper = (Get-Item -LiteralPath $SourceHelper).FullName
if ([IO.Path]::GetFileName($helper) -ine 'WindowsVerification.exe') { throw 'Use the synthetic source helper.' }
& (Join-Path $PSScriptRoot 'Test-Release.ps1') -Directory $source
$work = [IO.Path]::GetFullPath((Join-Path $EvidenceRoot ([guid]::NewGuid().ToString('N'))))
if ($work.StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Use a separate evidence root.' }
$bin = (New-Item -ItemType Directory -Path (Join-Path $work 'Run')).FullName
$fixture = (New-Item -ItemType Directory -Path (Join-Path $work 'Profile')).FullName
Copy-Item -LiteralPath $GamePacks -Destination (Join-Path $fixture 'GamePacks') -Recurse
$excluded = 'onnxruntime_providers_cuda.*','onnxruntime_providers_tensorrt.*','DirectML.dll','cudnn*.dll','cublas*.dll','cudart*.dll'
$optional = 'GStreamer','Cuda','CudaRuntime','Python','venv','.venv','InstalledPacks','TrainingResults','TrainingData'
& robocopy $source $bin /E /XJ /R:0 /W:0 /NJH /NJS /NFL /NDL /XF @excluded /XD @optional | Out-Null
if ($LASTEXITCODE -ge 8) { throw "Copy failed $LASTEXITCODE" }
& (Join-Path $PSScriptRoot 'Test-Release.ps1') -Directory $bin
if (Get-ChildItem -LiteralPath $bin -Recurse -File | Where-Object Name -Match '^(?:onnxruntime_providers_(?:cuda|tensorrt)|DirectML|cudnn.*|cublas.*|cudart.*|gstreamer-1\.0-0|python\d*)\.(?:dll|exe)$') {
    throw 'Optional components remained in the test package.'
}
$port = Get-Random -Minimum 18000 -Maximum 35000
if (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) { throw 'Port is occupied.' }
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $bin 'AccessRelayStudio.exe'))
$start.WorkingDirectory = $bin
$start.UseShellExecute = $false
$start.WindowStyle = 'Hidden'
foreach ($arg in '--ui-verification-data',$fixture,'--ui-offline','--ui-debug-port',"$port") { $start.ArgumentList.Add($arg) }
foreach ($name in @($start.Environment.Keys)) {
    if ($name -match '^(?:DOTNET|VCTOOLS|VSINSTALL|MSBUILD|NODE_|PNPM|CUDA|CUDNN|GST_|GSTREAMER|PYTHON|VIRTUAL_ENV|CONDA|WEBVIEW2_)') {
        $null = $start.Environment.Remove($name)
    }
}
$start.Environment['PATH'] = "$env:SystemRoot\System32;$env:SystemRoot"
$start.Environment['ACCESSRELAY_BENCHMARK_TRACE'] = Join-Path $work 'launch.jsonl'
$app = [Diagnostics.Process]::Start($start)
try {
    $deadline = [datetime]::UtcNow.AddSeconds(30)
    do {
        if ($app.HasExited -or [datetime]::UtcNow -gt $deadline) { throw 'No isolated browser.' }
        Start-Sleep -Milliseconds 250
        $listener = @(Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue)
    } until ($listener.Count)
    $owned = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($app.Id) AND Name='msedgewebview2.exe'")
    if (@($listener | Where-Object { $_.LocalAddress -notin '127.0.0.1','::1' -or $_.OwningProcess -notin $owned.ProcessId }).Count) {
        throw 'Refusing a foreign or non-local debugging target.'
    }
    node (Join-Path $PSScriptRoot '../Verify-DesktopBridge.cjs') --endpoint "http://127.0.0.1:$port" --data-root $fixture --source-helper $helper
    if ($LASTEXITCODE) { throw 'Portable installation bridge failed.' }
    $app.Refresh()
    $modules = @($app.Modules)
    foreach ($name in 'coreclr.dll','Microsoft.UI.Xaml.dll','Microsoft.WindowsAppRuntime.dll') {
        $loaded = @($modules | Where-Object ModuleName -EQ $name)
        if ($loaded.Count -ne 1 -or !($loaded[0].FileName.StartsWith($bin + '\', [StringComparison]::OrdinalIgnoreCase))) {
            throw "Did not find the app-local $name"
        }
    }
    if ($modules | Where-Object { $_.FileName -match '\\(?:dotnet|Microsoft Visual Studio|Windows Kits|GStreamer|CUDA)\\' -or
        $_.ModuleName -match '^onnxruntime_providers_(cuda|tensorrt)\.dll$' }) { throw 'Unexpected dependency outside the self-contained app.' }
    Write-Output 'PASS app-local .NET and Windows App SDK with system-only PATH, no optional inference providers or local GStreamer'
} finally {
    if (!$app.HasExited) { $null = $app.CloseMainWindow() }
    if (!$app.WaitForExit(15000) -or $app.ExitCode -ne 0) { throw 'Portable host failed normal close.' }
    Write-Output "Local evidence in $work"
}
exit 0
