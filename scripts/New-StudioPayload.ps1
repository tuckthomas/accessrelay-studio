#Requires -Version 7.5
# Shared by offline Windows Setup and signed updates. Use only a fresh release publish.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Release,
    [Parameter(Mandatory)][string]$Archive
)
$ErrorActionPreference = 'Stop'
$source = (Get-Item -LiteralPath $Release).FullName.TrimEnd('\')
$repository = Split-Path -Parent $PSScriptRoot
if ((Test-Path -LiteralPath $Archive) -or [IO.Path]::GetFullPath($Archive).StartsWith("$source\", 'OrdinalIgnoreCase')) {
    throw 'Choose a new archive outside the publish directory.'
}
foreach ($item in 'InstalledPacks','GamePacks','Plugins','VoiceProfiles','MarketplaceCache','.studio-update','CaptureModels','TrainingPython','TrainingResults','TrainingData','ControllerProfiles','NeuralVoice','DialogueSeparation','Narration','CudaRuntime',
    'RemotePlay\GStreamer','WebCache','Fixtures','Diagnostics','Profiles','Preferences') {
    if (Test-Path -LiteralPath (Join-Path $source $item)) { throw 'Use a fresh publish, without installed add-ons, fixtures or user data.' }
}
foreach ($item in 'AccessRelayStudio.exe','AccessRelayUpdater.exe','AccessRelay.VoiceHost.exe','AccessRelayStudio.dll','AccessRelayStudio.Runtime.dll','DesktopUi\index.html',
    'Assets\DialogueSeparation\mrx.int8.onnx','Assets\DialogueSeparation\MRX.LICENSE.txt','Assets\DialogueSeparation\README.md',
    'Assets\SpeakerDetection\segmentation.onnx', 'Assets\SpeakerDetection\embedding.onnx', 'Assets\SpeakerDetection\README.md',
    'SpeakerHost\Notices\pyannote-segmentation.LICENSE.txt', 'SpeakerHost\Notices\3D-Speaker.LICENSE.txt',
    'SpeakerHost\AccessRelay.SpeakerHost.exe', 'SpeakerHost\sherpa-onnx-c-api.dll', 'SpeakerHost\onnxruntime.dll',
    'WebView2Loader.dll','Microsoft.WindowsAppRuntime.dll','Microsoft.UI.Xaml.dll','coreclr.dll','Mcp\AccessRelayStudio.Mcp.exe') {
    if (!(Test-Path -LiteralPath (Join-Path $source $item) -PathType Leaf)) { throw "Incomplete Windows release. Missing $item." }
}
$files = @(Get-ChildItem -LiteralPath $source -Force -Recurse)
if ($files | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) { throw 'Do not package links.' }
$zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in $files | Where-Object { !$_.PSIsContainer } | Sort-Object FullName) {
        $relative = [IO.Path]::GetRelativePath($source, $file.FullName).Replace('\','/')
        if ($file.Extension -in '.pdb','.log','.key','.pfx','.user','.snk','.pem','.env','.p12','.dmp' -or
            $relative -in 'diagnostics-contact.txt','VirtualMicrophone/AccessRelay.VirtualMicUsbId.txt') { continue }
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $relative,
            [IO.Compression.CompressionLevel]::Fastest)
    }
    foreach ($notice in 'LICENSE','THIRD-PARTY-NOTICES.md') {
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,(Join-Path $repository $notice),"Notices/$notice")
    }
} finally { $zip.Dispose() }
