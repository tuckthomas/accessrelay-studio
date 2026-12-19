#Requires -Version 7.5
# Only accepts a build compiled with StudioPlaybackFixture. The real credential store is absent.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Studio,
    [Parameter(Mandatory)][string]$GStreamerRoot,
    [ValidateSet('expired','missing','handoff','loss','shortcuts','focused','owner','remember','picker','addon','models','overlay','controller','buttons','taskbar')][string[]]$Cases = @('expired','missing','remember','picker','loss','shortcuts','handoff'),
    [string]$GamePacks,
    [string]$GameAddonTest,
    [string]$FrameObserver,
    [string]$EvidenceRoot = (Join-Path $env:TEMP 'AccessRelay-HandoffChecks')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$file = (Resolve-Path -LiteralPath $Studio).Path
$bin = Split-Path -Parent $file
if ([IO.Path]::GetFileName($file) -ine 'AccessRelayStudio.exe' -or
    !(Test-Path -LiteralPath (Join-Path $bin 'Fixtures/bars-320x180.h264')) -or
    ![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $bin 'AccessRelayStudio.dll'))).Contains('PlaybackFixture')) {
    throw 'Use a local verification build. Do not use an installed copy.'
}
$root = [IO.Path]::GetFullPath((Join-Path $EvidenceRoot ([guid]::NewGuid().ToString('N'))))
$null = New-Item -ItemType Directory -Path $root
if ($Cases -contains 'addon') {
    if (!$GamePacks) { throw 'Pass -GamePacks pointing to a trusted local installation. Add-ons execute native code.' }
    if (!$GameAddonTest) { throw 'Pass -GameAddonTest pointing to a trusted add-on verification script.' }
    $GameAddonTest = (Resolve-Path -LiteralPath $GameAddonTest).Path
    if ([IO.Path]::GetExtension($GameAddonTest) -ne '.cjs') { throw 'Use a CommonJS verification script.' }
    $gameId = (Get-Content -Raw -LiteralPath $env:ACCESSRELAY_GAME_FIXTURE | ConvertFrom-Json).gameId
    if ($gameId -cnotmatch '^[a-z0-9][a-z0-9-]{0,59}$') { throw 'Invalid test add-on identifier.' }
    $packs = @(Get-ChildItem -LiteralPath $GamePacks -Directory -Filter "$gameId@*")
    if (!$packs.Count) { throw 'No installed add-on to verify.' }
    foreach ($pack in $packs) {
        if ($pack.Name -cnotmatch ("^" + [regex]::Escape($gameId) + '@\d+\.\d+\.\d+$') -or $pack.LinkType -or
            !(Test-Path -LiteralPath (Join-Path $pack.FullName 'pack.json') -PathType Leaf) -or
            @(Get-ChildItem -LiteralPath $pack.FullName -Force -Recurse -Attributes ReparsePoint).Count) {
            throw 'Expected a regular, complete installed add-on package.'
        }
    }
}
. (Join-Path $PSScriptRoot 'Benchmarks/Measure-PlayerMemory.ps1')
$memory = Join-Path $root 'memory.csv'
. (Join-Path $PSScriptRoot 'Benchmarks/PlayerWindows.ps1')
function Test-NativeAnnouncement([string]$Label, [string]$Expected) {
    # Use a managed callback. Windows raises UI Automation events outside the PowerShell runspace.
    if (!('PlayerStatusListener' -as [type])) {
        $assemblies = [System.Windows.Automation.AutomationElement].Assembly.Location,
            [System.Windows.Automation.AutomationElementIdentifiers].Assembly.Location,
            [System.Windows.Rect].Assembly.Location
        Add-Type -ReferencedAssemblies $assemblies -TypeDefinition @"
using System;
using System.Windows.Automation;
public sealed class PlayerStatusListener : IDisposable
{
    private readonly AutomationElement root;
    private readonly int host;
    private readonly string expected;
    public volatile bool Heard;
    private static readonly AutomationEvent Change = AutomationElementIdentifiers.LiveRegionChangedEvent;
    public PlayerStatusListener(AutomationElement window, int processId, string message)
    {
        root = window;
        host = processId;
        expected = message;
        if (root.Current.ProcessId != host) throw new InvalidOperationException("Unexpected window owner.");
        Automation.AddAutomationEventHandler(Change, root, TreeScope.Subtree, OnChanged);
    }
    private void OnChanged(object source, AutomationEventArgs args)
    {
        try
        {
            if (source is AutomationElement text && text.Current.ProcessId == host &&
                text.Current.Name == expected && !text.Current.IsOffscreen)
                Heard = true;
        }
        catch (Exception) { /* A retired provider must fail the bounded check, not crash the test driver. */ }
    }
    public void Dispose() => Automation.RemoveAutomationEventHandler(Change, root, OnChanged);
}
"@
    }
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    $listener = [PlayerStatusListener]::new($window, $studioProcess.Id, $Expected)
    try {
        if ($Label -eq 'expired') { Set-PlayerScenario hold $false }
        else { Invoke-NativeButton $Label }
        Wait-NativeText $Expected
        $null = Wait-PlayerCondition 'announced recovery message' { $listener.Heard } 5
        Write-Output 'PASS the native recovery message reached a Windows UI Automation live region listener.'
    } finally { $listener.Dispose() }
}
function Set-PlayerScenario([string]$Name, [bool]$Enabled) {
    if ($Name -notin 'expired','empty','unavailable','delay','conflict','interrupt','exit-armed','exit-now','hold','multiple','reversed','slow-close','hold-scan','controller','buttons') { throw 'Invalid scenario' }
    $flag = Join-Path $fixture "fixture-$Name"
    if ($Enabled) { $null = New-Item -Path $flag -ItemType File }
    else { Remove-Item -LiteralPath $flag }
}
function Test-SharedEditor([string]$Mode) {
    if ($Mode -notin 'choose','picker','addon','models','restoreEditor') { Invoke-NativeButton 'Open Studio' }
    $listener = Wait-PlayerCondition 'isolated editor' { Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue }
    $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($studioProcess.Id) AND Name='msedgewebview2.exe'")
    if (@($listener | Where-Object { $_.LocalAddress -notin '127.0.0.1','::1' -or $_.OwningProcess -notin $children.ProcessId }).Count) {
        throw 'Refusing an unrelated or non-local debugger.'
    }
    node (Join-Path $PSScriptRoot 'Verify-PlayerHandoff.cjs') "http://127.0.0.1:$port" $fixture $Mode $GameAddonTest
    if ($LASTEXITCODE) { throw 'Editor handoff failed.' }
    if ($Mode -notin 'recovered','choose','picker','addon','models','restoreEditor') { $null = Wait-NativeButton 'Open Studio' }
}
$oldRuntime = $env:GSTREAMER_1_0_ROOT_MSVC_X86_64
$oldTrace = $env:ACCESSRELAY_BENCHMARK_TRACE
# UI Automation and the video region must use the same pixels on mixed-DPI displays.
$oldDpi = [PlayerWindowProbe]::SetThreadDpiAwarenessContext([IntPtr](-4)) # Per-monitor V2
try {
    $scenarios = foreach ($scenario in $Cases) {
        $scenario
        if ($scenario -eq 'loss') { 'restart' }
        if ($scenario -eq 'remember') { 'restoreEditor'; 'recall' }
    }
    foreach ($testCase in $scenarios) {
        if ($testCase -eq 'restart') {
            Set-PlayerScenario exit-armed $false
            Set-PlayerScenario exit-now $false
        } elseif ($testCase -eq 'restoreEditor') {
            Set-PlayerScenario multiple $false
            Set-PlayerScenario reversed $true
        } elseif ($testCase -eq 'recall') {
            Set-PlayerScenario hold $true
        } else {
            $fixture = (New-Item -ItemType Directory -Path (Join-Path $root $testCase)).FullName
        }
        if ($testCase -eq 'loss') { Set-PlayerScenario exit-armed $true }
        $env:ACCESSRELAY_BENCHMARK_TRACE = Join-Path $root "$testCase.jsonl"
        $env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = if ($testCase -ne 'missing') { (Resolve-Path -LiteralPath $GStreamerRoot).Path } else { '' }
        if ($testCase -eq 'expired') { Set-PlayerScenario expired $true; Set-PlayerScenario hold $true }
        # Start empty before automatic discovery selects the single fixture Xbox.
        # Removing an already selected console has a different message (see recall).
        if ($testCase -eq 'handoff') { Set-PlayerScenario empty $true }
        if ($testCase -eq 'remember') { Set-PlayerScenario multiple $true }
        if ($testCase -eq 'models') { Set-PlayerScenario hold-scan $true }
        if ($testCase -in 'controller','buttons') { Set-PlayerScenario $testCase $true }
        if ($testCase -eq 'addon') {
            $packRoot = (New-Item -ItemType Directory -Path (Join-Path $fixture 'GamePacks')).FullName
            foreach ($pack in $packs) { Copy-Item -LiteralPath $pack.FullName -Destination $packRoot -Recurse }
        }
        $port = Get-Random -Minimum 18000 -Maximum 35000
        if (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) { throw 'Port occupied.' }
        $flags = @('--ui-verification-data', ('"' + $fixture + '"'), '--ui-offline', '--ui-debug-port', $port, '--verify-local-player')
        if ($testCase -notin 'remember','picker','addon','models','restoreEditor') { $flags += '--native-home' }
        if ($testCase -in 'focused','owner') { $flags += '--ui-interactive' }
        if ($testCase -eq 'taskbar') { $flags += '--verify-taskbar' }
        $studioProcess = Start-Process -WindowStyle Hidden -PassThru -FilePath $file -WorkingDirectory $bin -ArgumentList $flags
        $null = $studioProcess.Handle
        try {
            $hwnd = Wait-PlayerCondition 'verification Home' {
                $studioProcess.Refresh()
                if (Test-StudioVerificationHost $studioProcess) { $studioProcess.MainWindowHandle }
            }
            if ($testCase -eq 'models') {
                Test-SharedEditor models
                Write-Output 'PASS initial model discovery completed despite a simultaneous source change.'
                continue
            }
            if ($testCase -eq 'addon') {
                Test-SharedEditor addon
                $trace = Get-Content -LiteralPath $env:ACCESSRELAY_BENCHMARK_TRACE | ConvertFrom-Json
                $refreshes = @($trace | Where-Object stage -eq 'xbox.refresh').Count
                # An explicit reconnect may recheck a list older than 30 seconds.
                if ($refreshes -notin 2,3 -or @($trace | Where-Object stage -eq 'fixture.list').Count -ne ($refreshes + 2) -or
                    @($trace | Where-Object stage -eq 'fixture.cut').Count -ne 1 -or
                    @($trace | Where-Object stage -eq 'fixture.create').Count -ne 2 -or
                    @($trace | Where-Object stage -eq 'fixture.delete').Count -ne 2) { throw 'Review add-on discovery and playback counts.' }
                Write-Output 'PASS installed add-on recovery, profiles, recording, media loss, reporting, reconnect and neutral output.'
                continue
            }
            if ($testCase -eq 'picker') {
                Test-SharedEditor picker
                $trace = Get-Content -LiteralPath $env:ACCESSRELAY_BENCHMARK_TRACE | ConvertFrom-Json
                # The failed GET retries twice inside a single discovery operation.
                if (@($trace | Where-Object stage -eq 'xbox.refresh').Count -ne 8 -or
                    @($trace | Where-Object stage -eq 'fixture.list').Count -ne 10 -or
                    @($trace | Where-Object stage -eq 'fixture.releaseError').Count -ne 1 -or
                    @($trace | Where-Object stage -eq 'fixture.create').Count -ne 1 -or
                    @($trace | Where-Object stage -eq 'fixture.delete').Count -ne 1) { throw 'Review editor discovery and recovery counts.' }
                Write-Output 'PASS editor cancel, offline, empty, reorder, expiry, delayed release and sign-out.'
                continue
            }
            if ($testCase -eq 'restoreEditor') {
                Test-SharedEditor restoreEditor
                Write-Output 'PASS both editor pickers restored on launch with Connect Xbox enabled and no automatic stream.'
                continue
            }
            if ($testCase -eq 'remember') {
                Test-SharedEditor choose
                $saved = Join-Path $fixture 'Preferences/last-xbox-console.sha256'
                if (!(Test-Path -LiteralPath $saved) -or (Get-Item -LiteralPath $saved).Length -ne 64) { throw 'Missing selection digest.' }
                $trace = Get-Content -LiteralPath $env:ACCESSRELAY_BENCHMARK_TRACE | ConvertFrom-Json
                if (@($trace | Where-Object stage -eq 'fixture.list').Count -ne 1 -or
                    @($trace | Where-Object stage -eq 'fixture.create').Count -ne 1 -or
                    @($trace | Where-Object stage -eq 'fixture.delete').Count -ne 1) { throw 'Duplicate discovery or playback.' }
                Write-Output 'PASS editor remembered the last explicit console choice without another connection.'
                continue
            }
            if ($testCase -in 'expired','recall') {
                Wait-NativeText 'Checking consoles…'
                foreach ($button in 'Open Studio','Cancel','Stop All') { $null = Wait-NativeButton $button }
                if ($testCase -eq 'expired') {
                    Test-NativeAnnouncement 'expired' 'Your Microsoft sign-in expired. Sign in again.'
                    $null = Wait-NativeButton 'Sign in'
                    continue
                }
                Set-PlayerScenario hold $false
                $null = Wait-NativeButton 'Connect'
                $trace = Get-Content -LiteralPath $env:ACCESSRELAY_BENCHMARK_TRACE | ConvertFrom-Json
                if (@($trace | Where-Object stage -eq 'fixture.list').Count -ne 1 -or
                    ($trace.stage -contains 'xbox.connect') -or ($trace.stage -contains 'webview.initialize')) { throw 'Unexpected launch activity.' }
                Invoke-NativeButton 'Connect'
                $null = Wait-NativeButton 'Disconnect'
                $null = Wait-OnePlayer
                Test-SharedEditor active
                Invoke-NativeButton 'Disconnect'
                Wait-PlayerRetirement
                Set-PlayerScenario reversed $false
                Invoke-NativeButton 'Refresh consoles'
                Wait-NativeText 'Your saved Xbox is unavailable. Refresh consoles or choose another Xbox.'
                if ((Get-NativeElement 'Connect').Current.IsEnabled) { throw 'Missing remembered console was silently replaced.' }
                Invoke-NativeButton 'Sign out'
                $null = Wait-NativeButton 'Sign in'
                if (Test-Path -LiteralPath $saved) { throw 'Sign-out did not forget the console.' }
                Write-Output 'PASS fresh native Home recalled the second console after reordering, checked removal and cleared on sign-out.'
                continue
            }
            $null = Wait-NativeButton 'Refresh consoles'
            Write-Output "PASS $testCase opened with accessible native controls"
            if ($testCase -eq 'taskbar') {
                # Inspect only the fixture's two Explorer buttons. Never click the taskbar.
                $tray = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst(
                    [System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.PropertyCondition]::new(
                        [System.Windows.Automation.AutomationElement]::ClassNameProperty, 'Shell_TrayWnd'))
                if (!$tray) { throw 'The taskbar case requires a Windows Explorer desktop.' }
                function Get-TaskbarButton([string]$Id) {
                    $tray.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
                        [System.Windows.Automation.PropertyCondition]::new(
                            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "Appid: $Id",
                            [System.Windows.Automation.PropertyConditionFlags]::IgnoreCase))
                }
                $playerApp = 'AccessRelay.Studio.RemotePlay'
                $existingButton = Get-TaskbarButton $playerApp
                $null = Wait-PlayerCondition 'Studio taskbar button' { Get-TaskbarButton $file }
                Invoke-NativeButton 'Connect'
                $null = Wait-NativeButton 'Disconnect'
                $playerId = Wait-OnePlayer
                function Wait-SeparateTaskbarButtons {
                    $null = Wait-PlayerCondition 'separate named taskbar buttons' {
                        $studioButton = Get-TaskbarButton $file
                        $playerButton = Get-TaskbarButton $playerApp
                        if (!$studioButton -or !$playerButton -or $playerButton.Current.Name -notlike '*Xbox Remote Play*' -or
                            $playerButton.Current.IsOffscreen -or $studioButton.Current.IsOffscreen) { return }
                        # Adjacent buttons share an edge, which Rect.IntersectsWith counts as an intersection.
                        $overlap = [System.Windows.Rect]::Intersect($playerButton.Current.BoundingRectangle, $studioButton.Current.BoundingRectangle)
                        $overlap.Width -le 0 -or $overlap.Height -le 0
                    }
                }
                Wait-SeparateTaskbarButtons
                foreach ($target in $hwnd,$playerId) {
                    $other = if ($target -eq $hwnd) { $playerId } else { $hwnd }
                    foreach ($minimize in $true,$false) {
                        if (![PlayerWindowProbe]::MinimizeWithoutActivation($target,$studioProcess.Id,$minimize)) {
                            throw 'Expected an independent application window.'
                        }
                        $null = Wait-PlayerCondition 'independent minimize or restore' {
                            [PlayerWindowProbe]::IsIconic($target) -eq $minimize -and
                                [PlayerWindowProbe]::Independent($other,$studioProcess.Id) -and
                                ![PlayerWindowProbe]::IsIconic($other)
                        }
                        Wait-SeparateTaskbarButtons
                    }
                }
                foreach ($label in 'Exit full screen','Full screen') {
                    if (![PlayerWindowProbe]::OverlayKey($playerId,$studioProcess.Id,0x7A)) { throw 'Cannot deliver F11.' }
                    & {
                        $hwnd = $playerId
                        Invoke-NativeButton 'Show streaming controls'
                        Invoke-NativeButton 'Streaming options'
                        $null = Wait-NativeButton $label
                    }
                    Wait-SeparateTaskbarButtons
                }
                if (![PlayerWindowProbe]::Close($playerId,$studioProcess.Id)) { throw 'Player close failed.' }
                Wait-PlayerRetirement
                $null = Wait-PlayerCondition 'Studio taskbar button after disconnect' {
                    (Get-TaskbarButton $file) -and ($existingButton -or !(Get-TaskbarButton $playerApp))
                }
                Invoke-NativeButton 'Connect'
                $null = Wait-NativeButton 'Disconnect'
                $playerId = Wait-OnePlayer
                Wait-SeparateTaskbarButtons
                Invoke-NativeButton 'Disconnect'
                Wait-PlayerRetirement
                Write-Output 'PASS separate Studio and Xbox Remote Play buttons, independent minimize and restore, full screen, close and reconnect'
                continue
            }
            if ($testCase -in 'overlay','controller','buttons') {
                Invoke-NativeButton 'Connect'
                $null = Wait-NativeButton 'Disconnect'
                $playerId = Wait-OnePlayer
                function Save-PlayerPreview([string]$Name) {
                    if (!$FrameObserver) { return }
                    if ((Wait-OnePlayer) -ne $playerId) { throw 'The player changed.' }
                    $path = Join-Path $fixture "$Name.bmp"
                    & $FrameObserver --player-preview $studioProcess.Id $playerId.ToInt64() $path
                    if ($LASTEXITCODE -or !(Test-Path -LiteralPath $path)) { throw "Could not observe $Name." }
                    Write-Output "PASS captured $Name"
                }
                function Get-PlayerBounds {
                    [System.Windows.Automation.AutomationElement]::FromHandle($playerId).Current.BoundingRectangle
                }
                function Invoke-PlayerCaption([string]$Id, [switch]$CheckOnly) {
                    # Native caption controls are outside XAML and are not tab stops.
                    $hit = @{Minimize=8; Maximize=9; Restore=9; Close=20}[$Id]
                    $condition = [System.Windows.Automation.PropertyCondition]::new(
                        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
                    $button = Wait-PlayerCondition "native $Id caption button" {
                        $window = [System.Windows.Automation.AutomationElement]::FromHandle($playerId)
                        $target = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
                        if (!$target -or $target.Current.IsOffscreen -or !$target.Current.IsEnabled) { return }
                        $box = $target.Current.BoundingRectangle
                        $x = [int]($box.X + $box.Width/2)
                        $y = [int]($box.Y + $box.Height/2)
                        if ([PlayerWindowProbe]::FrameHit($playerId, $studioProcess.Id, $x, $y, $hit)) { return $target }
                    }
                    if ($Id -eq 'Close') {
                        $box = $button.Current.BoundingRectangle
                        $bounds = Get-PlayerBounds
                        if ([PlayerWindowProbe]::IsZoomed($playerId)) {
                            if (![PlayerWindowProbe]::FrameHit($playerId, $studioProcess.Id, $box.Right - 1, $box.Top, 20)) {
                                throw 'Maximized Close does not reach the top-right corner.'
                            }
                        } else {
                            if ($box.Top -ne $bounds.Top) { throw 'The window buttons have a top gap.' }
                            if (![PlayerWindowProbe]::FrameHit($playerId, $studioProcess.Id, $bounds.Right - 1,
                                    $bounds.Y + $bounds.Height/2, 11)) { throw 'Missing right resize border.' }
                        }
                        if (![PlayerWindowProbe]::FrameHit($playerId, $studioProcess.Id, $bounds.X + $bounds.Width/2,
                                $box.Y + $box.Height/2, 2)) { throw 'Missing title-bar drag area.' }
                    }
                    if (!$CheckOnly) { $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
                    Write-Output "PASS native caption $Id"
                }
                function Invoke-PlayerControl([string]$Label, [switch]$CheckOnly, [switch]$Click) {
                    $hwnd = $playerId
                    try { $button = Wait-NativeButton $Label }
                    catch {
                        if ((Wait-OnePlayer) -eq $playerId) {
                            $current = [System.Windows.Automation.AutomationElement]::FromHandle($playerId)
                            $buttons = [System.Windows.Automation.PropertyCondition]::new(
                                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                                [System.Windows.Automation.ControlType]::Button)
                            $current.FindAll([System.Windows.Automation.TreeScope]::Descendants,$buttons) | ForEach-Object {
                                Write-Output "Player button $($_.Current.Name) offscreen $($_.Current.IsOffscreen), enabled $($_.Current.IsEnabled), focusable $($_.Current.IsKeyboardFocusable)"
                            }
                            if (![PlayerWindowProbe]::IsIconic($playerId)) { Save-PlayerPreview 'last-panel' }
                        }
                        throw
                    }
                    if ($Click) {
                        $null = Wait-PlayerCondition "clickable point on $Label" {
                            $box = $button.Current.BoundingRectangle
                            $x = [int]($box.X + $box.Width/2)
                            $y = [int]($box.Y + $box.Height/2)
                            $id = @{'Show streaming controls'=1; 'Xbox Guide'=2; 'Streaming options'=3; 'Disconnect'=4
                                'Show boundary boxes'=5; 'Hide boundary boxes'=5; 'Full screen'=6; 'Exit full screen'=6}[$Label]
                            [PlayerWindowProbe]::PlayerHit($playerId, $studioProcess.Id, $x, $y, $id)
                        } 4
                        Write-Output "PASS video surface and XAML hit target for $Label"
                    }
                    if (!$CheckOnly) { $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
                    Write-Output "PASS player control $Label"
                }
                if ($testCase -eq 'buttons') {
                    function Send-FixturePad([int]$Keys, [int]$Stick = 0) {
                        if (![PlayerWindowProbe]::SamplePad($playerId, $studioProcess.Id, $Keys, $Stick)) { throw 'No fixture gamepad.' }
                        Start-Sleep -Milliseconds 75
                        if (![PlayerWindowProbe]::SamplePad($playerId, $studioProcess.Id, 0, 0)) { throw 'No fixture release.' }
                        Start-Sleep -Milliseconds 75
                    }
                    Invoke-PlayerControl 'Show streaming controls' -CheckOnly
                    Send-FixturePad 0x20000
                    Send-FixturePad 0x30
                    Invoke-PlayerControl 'Show streaming controls' -CheckOnly
                    Send-FixturePad 0x10000
                    Send-FixturePad 0x30
                    Invoke-PlayerControl 'Streaming options' -CheckOnly
                    Send-FixturePad 0x1000
                    Invoke-PlayerControl 'Mute game audio' -CheckOnly
                    Send-FixturePad 8
                    Send-FixturePad 0x1000
                    Invoke-PlayerControl 'Unmute game audio' -CheckOnly
                    Send-FixturePad 0x2000
                    Invoke-PlayerControl 'Xbox Guide' -CheckOnly
                    Send-FixturePad 0 24000
                    Send-FixturePad 0x1000
                    Invoke-PlayerControl 'Show streaming controls' -CheckOnly
                    Send-FixturePad 0x30
                    Invoke-PlayerControl 'Streaming options' -CheckOnly
                    Send-FixturePad 0x2000
                    Invoke-PlayerControl 'Show streaming controls' -CheckOnly
                    Invoke-PlayerCaption 'Close'
                    Wait-PlayerRetirement
                    Write-Output 'PASS controller chord, D-pad, left stick, A, B, mute and Guide through the real player'
                    continue
                }
                if ($testCase -eq 'controller') {
                    Invoke-PlayerControl 'Show streaming controls'
                    Invoke-PlayerControl 'Streaming options'
                    Invoke-PlayerControl 'Settings'
                    Invoke-PlayerControl 'Connect controller' -CheckOnly
                    Save-PlayerPreview 'input'
                    Invoke-PlayerControl 'Stop All'
                    Wait-PlayerRetirement
                    Write-Output 'PASS detected a physical controller without attaching game output'
                    continue
                }
                Invoke-PlayerControl 'Show streaming controls' -CheckOnly
                Save-PlayerPreview 'grip'
                $normal = Get-PlayerBounds
                Invoke-PlayerCaption 'Close' -CheckOnly
                Invoke-PlayerCaption 'Maximize'
                $null = Wait-PlayerCondition 'maximized window' { [PlayerWindowProbe]::IsZoomed($playerId) }
                Invoke-PlayerCaption 'Close' -CheckOnly
                Save-PlayerPreview 'maximized'
                Invoke-PlayerControl 'Show streaming controls'
                Invoke-PlayerControl 'Streaming options'
                Invoke-PlayerControl 'Full screen' -Click
                Invoke-PlayerControl 'Show streaming controls'
                Invoke-PlayerControl 'Streaming options'
                Invoke-PlayerControl 'Exit full screen' -CheckOnly -Click
                if ([PlayerWindowProbe]::IsZoomed($playerId)) { throw 'Full screen remained maximized.' }
                Invoke-PlayerControl 'Close streaming options'
                Invoke-PlayerControl 'Show streaming controls' -CheckOnly
                if (![PlayerWindowProbe]::OverlayKey($playerId, $studioProcess.Id, 0x1B)) { throw 'Cannot deliver Escape.' }
                $null = Wait-PlayerCondition 'return to maximized' { [PlayerWindowProbe]::IsZoomed($playerId) }
                Invoke-PlayerCaption 'Restore'
                $null = Wait-PlayerCondition 'restore window bounds' { (Get-PlayerBounds).Equals($normal) }
                Invoke-PlayerCaption 'Minimize'
                $null = Wait-PlayerCondition 'minimized player' { [PlayerWindowProbe]::IsIconic($playerId) }
                Invoke-NativeButton 'Show player'
                $null = Wait-PlayerCondition 'restored player' { ![PlayerWindowProbe]::IsIconic($playerId) }
                Invoke-PlayerControl 'Show streaming controls' -Click
                Invoke-PlayerControl 'Streaming options' -CheckOnly
                Save-PlayerPreview 'rail'
                Invoke-PlayerControl 'Xbox Guide' -Click
                Invoke-PlayerControl 'Show streaming controls'
                Invoke-PlayerControl 'Streaming options' -Click
                Invoke-PlayerControl 'Mute game audio' -CheckOnly
                Save-PlayerPreview 'options'
                Invoke-PlayerControl 'Show boundary boxes' -Click
                Invoke-PlayerControl 'Hide boundary boxes' -Click
                Invoke-PlayerControl 'Mute game audio'
                Invoke-PlayerControl 'Unmute game audio'
                Invoke-PlayerControl 'Settings'
                Invoke-PlayerControl 'Lower game volume'
                Save-PlayerPreview 'settings'
                Invoke-PlayerControl 'Raise game volume'
                Invoke-PlayerControl 'Back to streaming options'
                Invoke-PlayerControl 'Feedback'
                Invoke-PlayerControl 'Save report' -CheckOnly
                Invoke-PlayerControl 'Back to streaming options'
                Invoke-PlayerControl 'Full screen'
                Invoke-PlayerControl 'Show streaming controls'
                Invoke-PlayerControl 'Streaming options'
                Invoke-PlayerControl 'Exit full screen' -CheckOnly
                Save-PlayerPreview 'full'
                Invoke-PlayerControl 'Exit full screen'
                if (![PlayerWindowProbe]::OverlayKey($playerId, $studioProcess.Id, 0x79)) { throw 'Cannot deliver F10.' }
                Invoke-PlayerControl 'Streaming options' -CheckOnly
                if (![PlayerWindowProbe]::OverlayKey($playerId, $studioProcess.Id, 0x1B)) { throw 'Cannot deliver Escape.' }
                Invoke-PlayerControl 'Show streaming controls'
                Invoke-PlayerControl 'Streaming options'
                if (![PlayerWindowProbe]::Compact($playerId, $studioProcess.Id)) { throw 'Cannot resize player.' }
                $narrow = Wait-PlayerCondition 'resized window' {
                    $bounds = Get-PlayerBounds
                    if ($bounds.Width -lt $normal.Width) { return $bounds }
                }
                Save-PlayerPreview 'compact'
                Invoke-PlayerControl 'Show boundary boxes' -Click -CheckOnly
                Invoke-PlayerControl 'Disconnect' -Click -CheckOnly
                Invoke-PlayerCaption 'Close' -CheckOnly
                Invoke-PlayerControl 'Close streaming options'
                if (![PlayerWindowProbe]::OverlayKey($playerId, $studioProcess.Id, 0x7A)) { throw 'Cannot deliver F11.' }
                Invoke-PlayerControl 'Show streaming controls'
                Invoke-PlayerControl 'Streaming options'
                Invoke-PlayerControl 'Exit full screen' -Click
                $null = Wait-PlayerCondition 'restore resized window bounds' { (Get-PlayerBounds).Equals($narrow) }
                Invoke-PlayerCaption 'Maximize' -CheckOnly
                Invoke-PlayerControl 'Show streaming controls'
                Invoke-PlayerControl 'Streaming options'
                Invoke-PlayerControl 'Disconnect' -Click
                Wait-PlayerRetirement
                Write-Output 'PASS streaming controls and clean disconnect on the same player'
                continue
            }
            if ($testCase -in 'focused','owner') {
                # Separate attended checks. Only a real foreground transition qualifies.
                Invoke-NativeButton 'Connect'
                $null = Wait-NativeButton 'Disconnect'
                $playerId = Wait-OnePlayer
                Test-SharedEditor capture
                $owner = $testCase -eq 'owner'
                if (!$owner) { Invoke-NativeButton 'Show player' }
                $target = if ($owner) { $hwnd } else { $playerId }
                Write-Output "Focus the verification window $target within 90 seconds to test the focused key recipient."
                $delivery = $null
                $activeSince = $null
                $timeout = [Diagnostics.Stopwatch]::StartNew()
                $seen = $false
                $lastActive = $null
                while ($timeout.Elapsed.TotalSeconds -lt 90) {
                    $now = $timeout.ElapsedMilliseconds
                    if ([PlayerWindowProbe]::Active($target)) {
                        if ($null -eq $activeSince) {
                            Write-Output "Verified $testCase has foreground focus."
                            $activeSince = $now
                        }
                        $seen = $true
                        $lastActive = $now
                        if (!$delivery -and ($now - $activeSince) -ge 500) {
                            $delivery = [PlayerWindowProbe]::StopFocused($target, $studioProcess.Id, $owner)
                            if ($delivery) {
                                Write-Output "F9 delivered directly to focused $delivery."
                                if ($owner -and $delivery -eq 'Home') { throw 'Focus never reached a Home control.' }
                            }
                        }
                    } else { $activeSince = $null }
                    $players = @(Get-PlayerWindows)
                    if (!$players.Count) { break }
                    if ($players.Count -ne 1 -or $players[0] -ne $playerId) { throw 'Player identity changed.' }
                    Start-Sleep -Milliseconds 25
                }
                if (!$delivery -or !$seen -or $players.Count -or $now - $lastActive -gt 1500) { throw 'A foreground Stop All was not observed.' }
                Wait-PlayerRetirement
                Test-SharedEditor restart
                Write-Output 'PASS foreground stop released active playback and capture without rearming.'
                continue
            }
            if ($testCase -eq 'shortcuts') {
                foreach ($mode in 'key','menu','editor','editorKey') {
                    Invoke-NativeButton 'Connect'
                    $null = Wait-NativeButton 'Disconnect'
                    $playerId = Wait-OnePlayer
                    if ($mode -eq 'editorKey') {
                        Test-SharedEditor editorKey
                    } elseif ($mode -eq 'editor') {
                        Test-SharedEditor editorStop
                    } else {
                        Test-SharedEditor capture
                        Invoke-NativeButton 'Show player'
                        # Invoke can return before the window manager has processed Show.
                        # Never redirect focus or send a global key if another app owns it.
                        $activation = [Diagnostics.Stopwatch]::StartNew()
                        while (![PlayerWindowProbe]::Active($playerId) -and $activation.ElapsedMilliseconds -lt 1500) {
                            Start-Sleep -Milliseconds 50
                        }
                        $focused = [PlayerWindowProbe]::Active($playerId)
                        if (![PlayerWindowProbe]::Stop($playerId, $studioProcess.Id, $mode -eq 'key')) { throw "No Stop All command for $mode." }
                        Write-Output "Player command $mode, foreground $focused"
                    }
                    Wait-PlayerRetirement
                    Test-SharedEditor restart
                    Write-Output "PASS $mode stopped active video and capture with no stale session or controller output"
                }
                continue
            }
            if ($testCase -eq 'loss') {
                Invoke-NativeButton 'Refresh consoles'
                Invoke-NativeButton 'Connect'
                $null = Wait-NativeButton 'Disconnect'
                $null = Wait-OnePlayer
                Test-SharedEditor active
                $children = @{}
                $birth = @{ $studioProcess.Id = $studioProcess.StartTime.ToUniversalTime() }
                $rows = @(Get-CimInstance Win32_Process -Property ProcessId,ParentProcessId,CreationDate |
                    Where-Object { $_.CreationDate -and $_.CreationDate.ToUniversalTime() -ge $birth[$studioProcess.Id] } |
                    Sort-Object CreationDate)
                do {
                    $before = $birth.Count
                    foreach ($row in $rows) {
                        $child = [int]$row.ProcessId
                        $parent = [int]$row.ParentProcessId
                        if (!$birth.ContainsKey($child) -and $birth.ContainsKey($parent) -and $row.CreationDate.ToUniversalTime() -ge $birth[$parent]) {
                            $birth[$child] = $row.CreationDate.ToUniversalTime()
                            $p = Get-Process -Id $child
                            if ([math]::Abs(($p.StartTime.ToUniversalTime() - $birth[$child]).TotalMilliseconds) -gt 1) { throw 'Child identity changed.' }
                            $children[$child] = $p
                        }
                    }
                } while ($before -ne $birth.Count)
                if (!$children.Count -or !(Get-PlayerWindows)) { throw 'No live editor or player before loss.' }
                $timer = [Diagnostics.Stopwatch]::StartNew()
                Set-PlayerScenario exit-now $true
                if (!$studioProcess.WaitForExit(10000)) { throw 'Timed out awaiting abrupt verification exit.' }
                if ($studioProcess.ExitCode -ne 86) { throw "Expected exit 86, got $($studioProcess.ExitCode) after $($timer.ElapsedMilliseconds) ms." }
                $hostEnd = $timer.ElapsedMilliseconds
                do {
                    $alive = @($children.Values | Where-Object { !$_.HasExited })
                    if ($alive.Count) { Start-Sleep -Milliseconds 50 }
                } while ($alive.Count -and $timer.ElapsedMilliseconds - $hostEnd -lt 5000)
                $end = $timer.ElapsedMilliseconds
                Start-Sleep -Milliseconds ([math]::Max(1,5000 + $hostEnd - $end))
                if ($alive.Count -or (Get-PlayerWindows) -or @($children.Values | Where-Object { !$_.HasExited }).Count) { throw 'A helper remained after host loss.' }
                Write-Output "PASS isolated exit 86 at $hostEnd ms, $($children.Count) helpers gone by $end ms, still clear at five seconds"
                continue
            }
            if ($testCase -eq 'restart') {
                if ((Get-PlayerWindows) -or (Select-String -LiteralPath $env:ACCESSRELAY_BENCHMARK_TRACE -Pattern 'fixture.create' -Quiet)) { throw 'Automatic player restart.' }
                Test-SharedEditor restart
                Invoke-NativeButton 'Connect'
                $null = Wait-NativeButton 'Disconnect'
                $null = Wait-OnePlayer
                Test-SharedEditor active
                Invoke-NativeButton 'Stop All'
                Wait-PlayerRetirement
                Write-Output 'PASS clean restart, inactive output, manual reconnect and Stop All'
                continue
            }
            if ($testCase -eq 'missing') {
                Test-NativeAnnouncement 'Connect' 'Install the complete GStreamer MSVC x86_64 runtime and restart Studio to use direct Xbox capture.'
                $null = Wait-NativeButton 'Open Studio'
                $null = Wait-NativeButton 'Stop All'
                Wait-PlayerRetirement
                continue
            }
            Measure-PlayerMemory $studioProcess 'native-home' $memory
            Invoke-NativeButton 'Refresh consoles'
            Wait-NativeText 'No home consoles were found for this account.'
            Set-PlayerScenario empty $false
            Set-PlayerScenario unavailable $true
            Invoke-NativeButton 'Refresh consoles'
            Wait-NativeText 'Xbox could not be reached. Check your connection and try again.'
            Set-PlayerScenario unavailable $false
            Set-PlayerScenario delay $true
            Invoke-NativeButton 'Refresh consoles'
            Invoke-NativeButton 'Cancel'
            Wait-NativeText 'The operation was cancelled.'
            Set-PlayerScenario delay $false
            Invoke-NativeButton 'Refresh consoles'
            $null = Wait-NativeButton 'Connect'
            Set-PlayerScenario conflict $true
            Invoke-NativeButton 'Connect'
            Wait-NativeText 'Another Remote Play session is active. End that session, then choose Connect again.'
            Set-PlayerScenario conflict $false
            Invoke-NativeButton 'Connect'
            $null = Wait-NativeButton 'Disconnect'
            $playerId = Wait-OnePlayer
            Measure-PlayerMemory $studioProcess 'playing' $memory
            if (![PlayerWindowProbe]::Minimize($playerId,$studioProcess.Id)) { throw 'Player minimize failed.' }
            $null = Wait-PlayerCondition 'minimized player' { [PlayerWindowProbe]::IsIconic($playerId) }
            Measure-PlayerMemory $studioProcess 'player-minimized' $memory
            Invoke-NativeButton 'Show player'
            $null = Wait-PlayerCondition 'restored player' { ![PlayerWindowProbe]::IsIconic($playerId) }
            Write-Output 'PASS minimized and restored the same live player'
            Measure-PlayerMemory $studioProcess 'player-restored' $memory
            Test-SharedEditor active
            Measure-PlayerMemory $studioProcess 'native-after-editor' $memory
            $null = Wait-PlayerCondition 'retired editor and browser exit' {
                (Select-String -LiteralPath $env:ACCESSRELAY_BENCHMARK_TRACE -Pattern 'webview.retire' -Quiet) -and
                    !(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($studioProcess.Id) AND Name='msedgewebview2.exe'")
            }
            Measure-PlayerMemory $studioProcess 'native-after-retirement' $memory
            if ((Wait-OnePlayer) -ne $playerId) { throw 'Editor closure changed the streaming window.' }
            Test-SharedEditor active
            Write-Output 'PASS editor unloaded and reopened without disrupting the player'
            if ((Wait-OnePlayer) -ne $playerId) { throw 'Editor created another player.' }
            if (![PlayerWindowProbe]::Close($playerId,$studioProcess.Id)) { throw 'Player close failed.' }
            Wait-PlayerRetirement
            Measure-PlayerMemory $studioProcess 'native-after-playback' $memory
            Write-Output 'PASS player-first close left Home ready to connect again'
            Invoke-NativeButton 'Connect'
            $null = Wait-NativeButton 'Disconnect'
            $null = Wait-OnePlayer
            Set-PlayerScenario slow-close $true
            Set-PlayerScenario interrupt $true
            # The first keepalive is due 20 seconds after authorization.
            $null = Wait-PlayerCondition 'interrupted playback entering cleanup' { Get-NativeElement 'Closing Xbox Remote Play…' } 30
            if ((Get-NativeElement 'Connect').Current.IsEnabled) { throw 'Reconnect available before player release.' }
            Wait-PlayerRetirement
            Wait-NativeText 'Studio could not confirm the Xbox session. Choose Connect to start a new session.'
            Set-PlayerScenario slow-close $false
            Set-PlayerScenario interrupt $false
            if (!(Select-String -LiteralPath $env:ACCESSRELAY_BENCHMARK_TRACE -Pattern 'fixture.interrupted' -Quiet)) { throw 'Missing transport failure.' }
            Write-Output 'PASS keepalive interruption released the player'
            Invoke-NativeButton 'Connect'
            $null = Wait-NativeButton 'Disconnect'
            $null = Wait-OnePlayer
            Invoke-NativeButton 'Stop All'
            Wait-PlayerRetirement
            Invoke-NativeButton 'Sign out'
            $null = Wait-NativeButton 'Sign in'
            Wait-NativeText 'Sign in to find your home consoles.'
            Measure-PlayerMemory $studioProcess 'native-after-signout' $memory
            Test-SharedEditor recovered
            Measure-PlayerMemory $studioProcess 'editor-after-playback' $memory
            Write-Output 'PASS Stop All, sign-out, clearing a synthetic account and editor recovery'
        } finally {
            if (!$studioProcess.HasExited) {
                $null = $studioProcess.CloseMainWindow()
                if (!$studioProcess.WaitForExit(20000)) { throw 'Isolated Studio still awaiting close.' }
            }
            if ($studioProcess.ExitCode -and !($testCase -eq 'loss' -and $studioProcess.ExitCode -eq 86)) { throw "Unexpected host exit $($studioProcess.ExitCode)" }
        }
        $trace = Get-Content -LiteralPath $env:ACCESSRELAY_BENCHMARK_TRACE | ForEach-Object { ConvertFrom-Json $_ }
        if (@($trace | Where-Object stage -eq 'fixture.create').Count -ne 3 -or
            @($trace | Where-Object stage -eq 'fixture.delete').Count -ne 3) { throw 'Unexpected number of sessions.' }
        Write-Output 'PASS three local player connections and three releases'
    }
} finally {
    if ($oldDpi -ne [IntPtr]::Zero) { $null = [PlayerWindowProbe]::SetThreadDpiAwarenessContext($oldDpi) }
    $env:ACCESSRELAY_BENCHMARK_TRACE = $oldTrace
    $env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = $oldRuntime
    Write-Output "Local evidence in $root"
}
