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
    'AccessRelayStudio.exe', 'AccessRelayUpdater.exe', 'AccessRelayStudio.dll', 'AccessRelayStudio.Engine.dll',
    'AccessRelayStudio.Application.dll', 'AccessRelayStudio.Runtime.dll',
    'Assets/AccessRelayStudio.ico', 'Assets/AccessRelayStudio.png',
    'DesktopUi/index.html', 'DesktopUi/preferences.html', 'DesktopUi/brand.png', 'DesktopUi/brand.svg',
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
foreach ($name in 'index','ControllerPage','VoicePage','MarketplacePage','VisionPage','SettingsPage',
    'TrainingJobsPanel','GameAddonPage','DetachedGameplayView','ControllerTrainer','GameplayPreview') {
    $found = @($modules | Where-Object Name -like "$name-*.js")
    if ($found.Count -ne 1 -or !$found[0].Length) { throw "Missing or stale bundle for $name. Publish to an empty directory." }
    if ($entry.Contains($found[0].Name) -ne ($name -eq 'index')) { throw "Unexpected eager bundle for $name" }
}
$preferences = Get-Content -LiteralPath (Join-Path $root 'DesktopUi/preferences.html') -Raw
if ($preferences -match '<script|<iframe|<form|<object|http[s]?://' -or
    !$preferences.Contains("default-src 'none'") -or !$preferences.Contains('<body></body>')) {
    throw 'The migration page must be inert.'
}
$homeBundle = Get-Content -Raw -LiteralPath ($modules | Where-Object Name -like 'index-*.js').FullName
foreach ($eventName in 'accessrelay.theme-imported','accessrelay-switch-navigation-v1-imported') {
    if (!$homeBundle.Contains($eventName)) { throw "The bundled Home page is missing the upgrade event $eventName." }
}
$previewBundle = Get-Content -Raw -LiteralPath ($modules | Where-Object Name -like 'GameplayPreview-*.js').FullName
if (!$homeBundle.Contains('app.resourceVisibility') -or !$previewBundle.Contains('app.previewFrame') -or
    !$previewBundle.Contains('sharedbufferreceived') -or !$previewBundle.Contains('releaseBuffer')) {
    throw 'Rebuild the desktop UI. Required visibility or preview support is missing.'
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
