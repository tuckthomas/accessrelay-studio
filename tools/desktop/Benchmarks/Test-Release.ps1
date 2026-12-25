#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [ValidateRange(0,128)][int]$ExpectedPacks = 0,
    [string]$ChooserDirectory
)
$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $Directory).FullName
if ((Test-Path -LiteralPath (Join-Path $root 'Fixtures/bars-320x180.h264')) -or
    [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $root 'AccessRelayStudio.dll'))) -match 'PlaybackFixture|LocalPlaybackSender') {
    throw 'A local playback fixture must not be distributed as Studio.'
}
if ([Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $root 'AccessRelayStudio.Runtime.dll'))) -match 'ArmLocalCues|CheckTestAudio|ConfigureTestAudio|ConfigureTestIce') {
    throw 'A local playback fixture runtime must not be distributed as Studio.'
}
$required = @(
    'AccessRelayStudio.exe', 'AccessRelayUpdater.exe', 'AccessRelay.VoiceHost.exe', 'AccessRelayStudio.dll', 'AccessRelayStudio.Engine.dll',
    'AccessRelayStudio.Application.dll', 'AccessRelayStudio.Runtime.dll',
    'Assets/DialogueSeparation/mrx.int8.onnx', 'Assets/DialogueSeparation/MRX.LICENSE.txt',
    'Assets/SpeakerDetection/segmentation.onnx', 'Assets/SpeakerDetection/embedding.onnx', 'Assets/SpeakerDetection/README.md',
    'SpeakerHost/Notices/pyannote-segmentation.LICENSE.txt', 'SpeakerHost/Notices/3D-Speaker.LICENSE.txt',
    'SpeakerHost/AccessRelay.SpeakerHost.exe', 'SpeakerHost/sherpa-onnx-c-api.dll', 'SpeakerHost/onnxruntime.dll',
    'Assets/AccessRelayStudio.ico', 'Assets/AccessRelayStudio.png',
    'DesktopUi/index.html', 'DesktopUi/preferences.html', 'DesktopUi/change-log.json', 'DesktopUi/brand.png', 'DesktopUi/brand.svg',
    'Scene/Viewer/index.html', 'Scene/Viewer/viewer.bundle.js', 'Scene/Viewer/viewer.css',
    'Scene/Model/EliteSeries2Articulated.glb', 'Scene/Model/XboxOne.glb',
    'Scene/Model/DualShock4.glb', 'Scene/Model/SwitchPro.glb', 'RemotePlay/Install-XboxRemotePlay.ps1'
)
foreach ($relative in $required) {
    $file = Get-Item -LiteralPath (Join-Path $root $relative)
    if ($file.PSIsContainer -or !$file.Length) { throw "Missing release file $relative" }
}
$entry = Get-Content -LiteralPath (Join-Path $root 'DesktopUi/index.html') -Raw
$assets = Join-Path $root 'DesktopUi/assets'
$modules = Get-ChildItem -LiteralPath $assets -Filter '*.js' -File
foreach ($name in 'index','ControllerPage','VoicePage','MarketplacePage','SettingsPage',
    'TrainingJobsPanel','GameAddonPage','DetachedGameplayView','ControllerTrainer') {
    $found = @($modules | Where-Object Name -like "$name-*.js")
    if ($found.Count -ne 1 -or !$found[0].Length) { throw "Missing or stale bundle for $name. Publish to an empty directory." }
    if ($entry.Contains($found[0].Name) -ne ($name -eq 'index')) { throw "Unexpected eager bundle for $name" }
    if ($name -eq 'index') { $entryBundle = Get-Content -Raw -LiteralPath $found[0].FullName }
    elseif (!$entryBundle.Contains($found[0].Name)) { throw "Unreferenced bundle for $name." }
}
$preferences = Get-Content -LiteralPath (Join-Path $root 'DesktopUi/preferences.html') -Raw
if ($preferences -match '<script|<iframe|<form|<object|http[s]?://' -or
    !$preferences.Contains("default-src 'none'") -or !$preferences.Contains('<body></body>')) {
    throw 'The migration page must be inert.'
}
# Capture and its preview load with the Dashboard. Old standalone files cannot prove they shipped.
foreach ($feature in 'accessrelay.theme-imported','accessrelay-switch-navigation-v1-imported',
    'app.resourceVisibility','sourceRefresh','trainingConfigure','app.previewFrame','sharedbufferreceived','releaseBuffer') {
    if (!$entryBundle.Contains($feature)) { throw "The Studio entry bundle is missing $feature." }
}
if ($ChooserDirectory) {
    foreach ($file in 'AccessRelayChooser.exe','AccessRelayChooser.dll','AccessRelayChooser.runtimeconfig.json') {
        $asset = Get-Item -LiteralPath (Join-Path $ChooserDirectory $file)
        if ($asset.PSIsContainer -or !$asset.Length) { throw "Missing chooser file $file" }
        if (Test-Path -LiteralPath (Join-Path $root $file)) { throw 'Keep the experimental chooser out of the default release.' }
    }
}
$viewer = Get-Content -Raw -LiteralPath (Join-Path $root 'Scene/Viewer/viewer.bundle.js')
if (!$viewer.Contains('https://studio.accessrelay.test') -or $viewer.Contains('https://studio.local')) {
    throw 'Rebuild the viewer for the current desktop origin.'
}
if ($ExpectedPacks) {
    $packs = Get-ChildItem -LiteralPath (Join-Path $root 'InstalledPacks') -Directory |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'pack.json') -PathType Leaf }
    if (@($packs).Count -ne $ExpectedPacks) { throw 'Unexpected installed pack count.' }
}
Write-Output 'PASS Release layout, inert migration document, workspace chunks, controller models and viewer origin.'
