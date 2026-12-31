using System.Diagnostics;
using System.Text.Json;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace AccessRelayStudio.Desktop;

/// <summary>Studio's player overlays over a window that belongs to another app, such as the Xbox app or a browser:
/// boundary boxes, the pose overlay, notifications and the add-on's menu. Runs on the UI thread.</summary>
internal sealed partial class DesktopGameOverlay
{
    private static readonly TimeSpan Following = TimeSpan.FromMilliseconds(33), Waiting = TimeSpan.FromMilliseconds(250);
    internal required Func<bool> IsCapturing { private get; init; }
    internal required Func<DesktopXboxPlayer.DetectionRegions> ReadRegions { private get; init; }
    internal Func<VisionGuideFrame?>? ReadGuides { private get; init; }
    internal required Func<DesktopXboxPlayer.PoseOverlayStatus> ReadPoseStatus { private get; init; }
    internal required Func<DesktopXboxPlayer.PoseOverlayData> ReadPoseData { private get; init; }
    internal required Func<Task<bool>> EnablePluginPose { private get; init; }
    internal required Action<bool> PoseOverlayToggled { private get; init; }
    internal required Func<VisionPlayerMenu?> ReadMenu { private get; init; }
    internal required Func<string, JsonElement, Task<VisionPlayerMenu?>> ApplyControl { private get; init; }
    internal required Action HideRequested { private get; init; }

    internal nint Target { get; }
    private readonly DesktopGameOverlayPlacement _placement;
    private readonly DesktopGameNoticeWindow _notice = new();
    private readonly DesktopGameOutlineWindow _outlines;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private DesktopPluginOverlayWindow? _menu;
    private VisionPlayerMenu? _currentMenu;
    private PointInt32? _menuOffset;
    private long _capturedAt = Stopwatch.GetTimestamp(), _menuReadAt;
    private bool _showBoxes, _showPose, _askedToEnablePose, _visible, _closed;

    internal void SetNoticeAppearance(NotificationOverlay appearance) => _notice.SetAppearance(appearance);

    internal DesktopGameOverlay(nint target, NotificationOverlay appearance)
    {
        Target = target;
        _notice.SetAppearance(appearance);
        _placement = new(target);
        _outlines = new(tone => _notice.Color(tone));
        _timer = _notice.DispatcherQueue.CreateTimer();
        _timer.Interval = Following;
        _timer.Tick += (_, _) =>
        {
            // The overlay is optional. A window Windows can no longer place must not end the session.
            try { Refresh(); }
            catch (System.Runtime.InteropServices.COMException) { Close(); }
        };
    }

    internal void Start() { Refresh(); if (!_closed) _timer.Start(); }

    /// <summary>Returns false when the game window is not on screen, so the caller can use another way.</summary>
    internal bool ShowNotice(string message)
    {
        if (_closed || !_visible || _placement.Bounds is not { } game) return false;
        _notice.Show(message, game);
        Stack();
        return true;
    }

    private void Refresh()
    {
        if (_closed) return;
        if (!_placement.TargetExists) { Close(); return; }
        if (IsCapturing()) _capturedAt = Stopwatch.GetTimestamp();
        // Saving a setting restarts capture. Do not flash the overlays for that.
        var bounds = Stopwatch.GetElapsedTime(_capturedAt).TotalSeconds < 3 ? _placement.Bounds : null;
        _visible = bounds is not null;
        var interval = _visible ? Following : Waiting;
        if (_timer.Interval != interval) _timer.Interval = interval;
        if (bounds is not { } game)
        {
            _outlines.Hide();
            _captionLayer?.Conceal();
            if (_notice.IsShown) _notice.Hide();
            if (_menu?.AppWindow is { IsVisible: true } window) window.Hide();
            return;
        }
        Draw(game);
        _notice.Follow(game);
        RefreshMenu(game);
        Stack();
    }

    private void Stack()
    {
        Span<nint> windows = stackalloc nint[4];
        int count = 0;
        windows[count++] = _outlines.Window;
        if (_captionLayer != null) windows[count++] = _captionLayer.Handle;
        windows[count++] = _notice.Handle;
        if (_menu != null) windows[count++] = _menu.Handle;
        _placement.Stack(windows[..count]);
    }

    private void Draw(RectInt32 game)
    {
        double scale = _placement.Scale;
        var boxes = new List<DesktopGameOutlineWindow.Box>(3);
        List<BoneSegment> bones = [];
        List<JointDot> joints = [];
        if (_showBoxes)
        {
            var regions = ReadRegions();
            var fit = PictureFit.Center(game.Width, game.Height, regions.Width, regions.Height);
            int stroke = Math.Max(2, (int)Math.Round(2 * scale));
            void Add(VisionCrop? region, string color)
            {
                var area = OverlayGeometry.Outline(region, fit, game.Width, game.Height, stroke);
                if (area != default) boxes.Add(new(area, _notice.Color(color)));
            }
            Add(regions.Subject, "SubjectOutline");
            Add(regions.Signal, "SignalOutline");
            Add(regions.Feedback, "FeedbackOutline");
        }
        if (_showPose && ReadPoseData() is { CaptureRunning: true, PoseAllowed: true, Width: > 0, Height: > 0 } pose)
            OverlayGeometry.AddPose(PictureFit.Center(game.Width, game.Height, pose.Width, pose.Height),
                pose.People, pose.TrackedKeypoints, pose.Hands, pose.Scene, bones, joints);
        if (ReadGuides?.Invoke() is { } guides)
            OverlayGeometry.AddGuides(PictureFit.Center(game.Width, game.Height, guides.Width, guides.Height), guides, bones);
        _outlines.Update(game, scale, [.. boxes], [.. bones], [.. joints]);
    }

    private void RefreshMenu(RectInt32 game, bool force = false)
    {
        if (force || _menuReadAt == 0 || Stopwatch.GetElapsedTime(_menuReadAt).TotalSeconds >= 1)
        {
            _menuReadAt = Stopwatch.GetTimestamp();
            var menu = ReadMenu();
            bool changed = force || !DesktopXboxPlayer.MenusEqual(_currentMenu, menu);
            if (changed && PlayerQuickChoice.ChangedLabel(_currentMenu, menu) is { } label) ShowNotice(label);
            _currentMenu = menu;
            if (menu is not null && _menu is null) { _menu = CreateMenu(); changed = true; }
            if (changed) _menu?.UpdateMenu(menu);
        }
        if (_menu is not { } window) return;
        if (_currentMenu is null)
        {
            if (window.AppWindow.IsVisible) window.AppWindow.Hide();
            return;
        }
        if (!window.IsDragging)
        {
            double scale = _placement.Scale;
            var offset = _menuOffset ?? new((int)Math.Round(14 * scale), (int)Math.Round(76 * scale));
            var size = window.AppWindow.Size;
            // Keep the whole menu reachable on the display it is on.
            var display = DisplayArea.GetFromPoint(new(game.X + offset.X, game.Y + offset.Y), DisplayAreaFallback.Nearest).OuterBounds;
            var position = new PointInt32(
                Math.Clamp(game.X + offset.X, display.X, Math.Max(display.X, display.X + display.Width - size.Width)),
                Math.Clamp(game.Y + offset.Y, display.Y, Math.Max(display.Y, display.Y + display.Height - size.Height)));
            if (!window.AppWindow.Position.Equals(position)) window.AppWindow.Move(position);
        }
        // Never activate it here. Taking focus would interrupt the game's controller input.
        if (!window.AppWindow.IsVisible) window.AppWindow.Show(false);
    }

    private DesktopPluginOverlayWindow CreateMenu()
    {
        var menu = new DesktopPluginOverlayWindow(ApplyAsync, ToggleBoxes, TogglePose, () => (_showBoxes, _showPose),
            closing => { if (closing) _menu?.SetExpanded(false); else HideRequested(); },
            (_, _) => { }, _ => RememberMenuPosition(), overGame: true);
        menu.Finished += _placement.FocusTarget;
        return menu;
    }

    private void RememberMenuPosition()
    {
        if (_menu is not { } menu || _placement.Bounds is not { } game) return;
        var position = menu.AppWindow.Position;
        _menuOffset = new(position.X - game.X, position.Y - game.Y);
        if (!menu.IsExpanded) _placement.FocusTarget();
    }

    private async Task ApplyAsync(string control, JsonElement value)
    {
        _menu?.SetBusy(true);
        _menu?.UpdateMenu(_currentMenu);
        try { await ApplyControl(control, value); }
        finally
        {
            if (!_closed)
            {
                _menu?.SetBusy(false);
                if (_placement.Bounds is { } game) RefreshMenu(game, force: true);
            }
        }
    }

    private bool ToggleBoxes()
    {
        _showBoxes = !_showBoxes;
        _menu?.ShowStatus(_showBoxes && ReadRegions().Width <= 0 ? "Boxes will appear when detection starts." : null);
        return _showBoxes;
    }

    private bool TogglePose()
    {
        if (_showPose) { SetPose(false); return false; }
        var status = ReadPoseStatus();
        if (!status.Supported) { _menu?.ShowStatus(status.Reason); return false; }
        if (!status.EnabledInPlugin)
        {
            // This changes the add-on's own setting, so the first press only explains it.
            if (_askedToEnablePose) { _askedToEnablePose = false; _ = EnablePoseAsync(); return false; }
            _askedToEnablePose = true;
            _menu?.ShowStatus("Pose detection is off in this add-on. Choose Show pose overlay again to turn it on.");
            return false;
        }
        SetPose(true);
        return true;
    }

    private async Task EnablePoseAsync()
    {
        bool enabled;
        try { enabled = await EnablePluginPose(); }
        catch (Exception) { enabled = false; }
        if (_closed) return;
        if (enabled) SetPose(true);
        else _menu?.ShowStatus("Could not enable pose detection in the game add-on.");
        _menu?.SyncOverlayButtons();
    }

    private void SetPose(bool enabled)
    {
        _showPose = enabled;
        _askedToEnablePose = false;
        PoseOverlayToggled(enabled);
        _menu?.ShowStatus(null);
    }

    internal void Close()
    {
        if (_closed) return;
        _closed = true;
        _visible = false;
        _timer.Stop();
        if (_showPose) PoseOverlayToggled(false);
        _outlines.Dispose();
        _menu?.Destroy();
        _captionLayer?.Destroy();
        _notice.Destroy();
    }

    internal bool IsClosed => _closed;
}

internal sealed partial class DesktopVisionService
{
    private DesktopGameOverlay? _gameOverlay;
    private nint _capturedWindow;
    private bool? _windowOverlaysChoice;
    private bool _windowOverlays => _windowOverlaysChoice ??= _selection.WindowOverlays;

    internal void UpdateNotificationOverlay(NotificationOverlay appearance)
    {
        if (_disposed) return;
        _gameOverlay?.SetNoticeAppearance(appearance);
        _xboxPlayer?.SetNoticeAppearance(appearance);
    }

    /// <summary>Shows a message on whichever player is on screen: Studio's own, or an overlay over the captured
    /// window. Call it on the UI thread. Returns false when there is nowhere to show it.</summary>
    internal bool ShowPlayerNotice(string message)
    {
        if (_disposed) return false;
        return _xboxPlayer is { IsClosing: false } player ? player.ShowPluginNotice(message)
            : _gameOverlay?.ShowNotice(message) == true;
    }

    private void SetWindowOverlays(bool enabled)
    {
        _windowOverlaysChoice = enabled;
        _selection.SaveWindowOverlays(enabled);
        if (!enabled) CloseGameOverlay();
        else if (_session?.Status.Running == true) ShowGameOverlay();
    }

    // Capture can restart from a background step, and windows belong to the UI thread.
    private void ShowGameOverlay() => _dispatcher?.TryEnqueue(() =>
    {
        if (_disposed || _direct || !_windowOverlays || _capturedWindow == 0) return;
        if (_gameOverlay is { IsClosed: false } open && open.Target == _capturedWindow) return;
        CloseGameOverlay();
        DesktopGameOverlay? overlay = null;
        try
        {
            overlay = new DesktopGameOverlay(_capturedWindow, Notifications?.Overlay ?? NotificationOverlay.Default)
            {
                IsCapturing = () => _session?.Status.Running == true,
                ReadRegions = GetDetectionRegions,
                ReadGuides = () => _session?.Guides,
                ReadPoseStatus = GetPoseOverlayStatus,
                ReadPoseData = GetPoseOverlayData,
                EnablePluginPose = EnablePluginPoseAsync,
                PoseOverlayToggled = SetPoseOverlayActive,
                ReadMenu = GetPlayerMenu,
                ApplyControl = ApplyPlayerControlFromPlayerAsync,
                HideRequested = () => SetWindowOverlays(false)
            };
            overlay.Start();
            _gameOverlay = overlay;
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // Capture and assistance keep working without the overlay.
            overlay?.Close();
            RemotePlay.XboxRemoteConnection.Trace($"Game overlay unavailable ({error.GetType().Name}).");
        }
    });

    private void CloseGameOverlay()
    {
        _gameOverlay?.Close();
        _gameOverlay = null;
    }
}
