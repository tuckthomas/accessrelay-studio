using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Graphics;

namespace AccessRelayStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dragTimer;
    private (PointInt32 Cursor, PointInt32 Offset)? _dragStart;
    private int _primaryButton;
    private readonly List<RectInt32> _interactiveAreas = [];
    private bool _dragging, _pointerOnVideo;
    private readonly nint _videoArrow = LoadCursorW(0, 32512 /* IDC_ARROW */);

    private void UpdateVideoCursor()
    {
        _pointerOnVideo = true;
        if (_videoArrow != 0) SetCursor(_videoArrow);
    }
    private bool _layoutPending;
    private int _videoWidth, _videoHeight;

    private bool IsPicture(PointInt32 p)
    {
        if (!ScreenToClient(_frame, ref p) || p.X < 0 || p.Y < 0 || p.X >= _videoWidth || p.Y >= _videoHeight) return false;
        foreach (var area in _interactiveAreas)
            if (p.X >= area.X && p.X < area.X + area.Width && p.Y >= area.Y && p.Y < area.Y + area.Height) return false;
        return true;
    }

    private void RegisterDrag(UIElement element)
    {
        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.GetCurrentPoint(element).Properties.IsLeftButtonPressed)
                BeginDrag(fromGrip: element == Grip);
        }), true);
    }

    // Both the native video child and XAML can receive the initial press.
    // Track only that press, even if the renderer takes pointer capture.
    private void BeginDrag(bool fromGrip = false)
    {
        if (_closing || _dragStart != null || !GetCursorPos(out var cursor) || (!fromGrip && !IsPicture(cursor))) return;
        _primaryButton = GetSystemMetrics(23 /* SM_SWAPBUTTON */) == 0 ? 1 : 2;
        if (GetAsyncKeyState(_primaryButton) >= 0) return;
        var origin = AppWindow.Position;
        _dragStart = (cursor, new PointInt32(cursor.X - origin.X, cursor.Y - origin.Y));
        if (_dragTimer == null)
        {
            _dragTimer = DispatcherQueue.CreateTimer();
            _dragTimer.Interval = TimeSpan.FromMilliseconds(16);
            _dragTimer.Tick += (_, _) => MovePlayer();
        }
        _dragTimer.Start();
    }

    private void MovePlayer()
    {
        if (_closing || _dragStart is not { } start || GetAsyncKeyState(_primaryButton) >= 0 ||
            !GetCursorPos(out var cursor)) { CancelDrag(); return; }
        if (!_dragging)
        {
            if (Math.Max(Math.Abs(cursor.X - start.Cursor.X), Math.Abs(cursor.Y - start.Cursor.Y))
                < 4 * (PlayerRoot.XamlRoot?.RasterizationScale ?? 1)) return;
            _dragging = true;
            Grip.ReleasePointerCaptures();
            VideoArea.ReleasePointerCaptures();
            // Restore under the pointer when the drag starts on a full-size player.
            if (FullScreen || _windowed.State == OverlappedPresenterState.Maximized)
            {
                var before = AppWindow.Size;
                if (FullScreen) AppWindow.SetPresenter(_windowed);
                if (_windowed.State == OverlappedPresenterState.Maximized) _windowed.Restore();
                if (!_dragging) return;
                var after = AppWindow.Size;
                start.Offset = new PointInt32(start.Offset.X * after.Width / Math.Max(1, before.Width),
                    start.Offset.Y * after.Height / Math.Max(1, before.Height));
                _dragStart = start;
            }
        }
        int x = cursor.X - start.Offset.X, y = cursor.Y - start.Offset.Y;
        var origin = AppWindow.Position;
        if (origin.X != x || origin.Y != y)
            SetWindowPos(_frame, 0, x, y, 0, 0, 0x15 /* NOSIZE | NOZORDER | NOACTIVATE */);
    }

    private void CancelDrag()
    {
        _dragTimer?.Stop();
        _dragStart = null;
        if (!_dragging) return;
        _dragging = false;
        LayoutPlayer();
    }

    private void LayoutPlayer()
    {
        if (_closing || PlayerRoot.XamlRoot is not { } root) return;
        var size = AppWindow.ClientSize;
        if (size.Width <= 0 || size.Height <= 0) return;
        var width = size.Width / root.RasterizationScale;
        if (_panel == Panel.Options) FitOptions(width);
        if (ConnectController.Visibility == Visibility.Visible) FitControllerPrompt(width);
        var height = size.Height / root.RasterizationScale;
        PluginMenu.Width = Math.Clamp(width - 28, 220, 328);
        PluginMenu.MaxHeight = Math.Max(160, height - 84);
        if (PluginDockUnit.Visibility == Visibility.Visible && PluginButton.ActualWidth > 0)
        {
            double anchorLeft = PluginButton.TransformToVisual(PlayerRoot).TransformPoint(default).X;
            double menuLeft = Math.Clamp(anchorLeft - 6, 14, Math.Max(14, width - PluginMenu.Width - 14));
            PluginMenu.Margin = new Thickness(menuLeft, 68, 14, 0);
        }
        Details.Width = Math.Clamp(width - 28, 1, _panel == Panel.Feedback ? 520 : 385);
        if (_videoWidth != size.Width || _videoHeight != size.Height)
        {
            _videoWidth = size.Width; _videoHeight = size.Height;
            if (_videoWindow != 0)
                SetWindowPos(_videoWindow, 0, 0, 0, size.Width, size.Height, 0x10 /* SWP_NOACTIVATE */);
        }
        if (_showRegions || _showPose) RefreshDetectionBoxes();
        QueueClip();
    }

    private void FitControllerPrompt(double width)
    {
        // Stack the action in a narrow window or at large Windows text sizes.
        var available = width - ControllerPrompt.Margin.Left - ControllerPrompt.Margin.Right
            - ControllerPrompt.Padding.Left - ControllerPrompt.Padding.Right;
        var space = new Size(double.PositiveInfinity, double.PositiveInfinity);
        ControllerPromptText.Measure(space);
        ConnectController.Measure(space);
        bool stack = ControllerPromptText.DesiredSize.Width + ConnectController.DesiredSize.Width
            - ConnectController.Margin.Left + 10 > available;
        Grid.SetColumn(ConnectController, stack ? 0 : 1);
        Grid.SetRow(ConnectController, stack ? 1 : 0);
        ConnectController.Margin = stack ? new Thickness(0, 8, 0, 0) : new Thickness(10, 0, 0, 0);
    }

    private void FitOptions(double width)
    {
        // Measure every toggle button against its widest label so toggling never shifts neighboring buttons.
        (PlayerOverlayButton Button, TextBlock Label, string[] Variants)[] items =
        [
            (Sound, SoundText, ["Mute game audio", "Unmute game audio"]),
            (Expand, ExpandText, ["Full screen", "Exit full screen"]),
            (Settings, SettingsText, ["Settings"]),
            (Feedback, FeedbackText, ["Feedback"]),
            (Disconnect, DisconnectText, ["Disconnect"]),
        ];
        foreach (var (_, label, _) in items) label.Visibility = Visibility.Visible;
        Dismiss.Width = 44;
        Options.Spacing = 8;
        foreach (var inset in new[] { 14, 8 })
        {
            var widths = new double[items.Length];
            var required = Options.Margin.Left + Options.Margin.Right + Dismiss.Width + Options.Spacing * items.Length;
            for (int i = 0; i < items.Length; i++)
            {
                var (button, label, variants) = items[i];
                button.Width = double.NaN;
                button.Padding = new Thickness(inset, 0, inset, 0);
                string current = label.Text;
                double widest = 0;
                foreach (var text in variants)
                {
                    label.Text = text;
                    button.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    widest = Math.Max(widest, button.DesiredSize.Width);
                }
                label.Text = current;
                widths[i] = Math.Ceiling(widest);
                required += widths[i];
            }
            if (required <= width)
            {
                for (int i = 0; i < items.Length; i++) items[i].Button.Width = widths[i];
                return;
            }
        }

        // Eight 40-unit icon buttons fit cleanly down to the minimum 380-unit player.
        bool compact = Options.Margin.Left + Options.Margin.Right + 44 * (items.Length + 1) + 6 * items.Length > width;
        double iconWidth = compact ? 40 : 44;
        Options.Spacing = compact ? 4 : 6;
        Dismiss.Width = iconWidth;
        foreach (var (button, label, _) in items)
        {
            label.Visibility = Visibility.Collapsed;
            button.Padding = new Thickness(0);
            button.Width = iconWidth;
        }
    }

    private void QueueClip()
    {
        if (_closing || _videoWindow == 0 || _layoutPending) return;
        _layoutPending = DispatcherQueue.TryEnqueue(() =>
        {
            _layoutPending = false;
            if (_closing || PlayerRoot.XamlRoot is not { } root || _videoWidth <= 0 || _videoHeight <= 0) return;
            PlayerRoot.UpdateLayout();
            ClipVideo(root.RasterizationScale);
        });
    }

    // The fallback sink owns a native child HWND above the XAML visual tree. Cut only
    // the visible controls and detection outlines out of that HWND. No per-frame readback,
    // second top-level window, resized decoder or permanent letterbox.
    private void ClipVideo(double scale)
    {
        var surface = CreateRectRgn(0, 0, _videoWidth, _videoHeight);
        if (surface == 0) return;
        try
        {
            _interactiveAreas.Clear();
            if (_panel is Panel.Grip or Panel.Rail or Panel.PluginMenu) Cut(Rail, 9, flushLeft: true);
            else if (_panel == Panel.Options)
                foreach (FrameworkElement button in Options.Children) Cut(button, 7);
            else if (_panel == Panel.PosePrompt) Cut(PoseModalCard, 12);
            else Cut(Details, 12);
            if (_panel == Panel.PluginMenu) Cut(PluginMenu, 12);
            if (DisconnectedModal.Visibility == Visibility.Visible) Cut(DisconnectedModalCard, 12);
            if (StatusPanel.Visibility == Visibility.Visible) Cut(StatusPanel, 9);
            if (ControllerPrompt.Visibility == Visibility.Visible) Cut(ControllerPrompt, 9);
            if (SplashOverlay.Visibility == Visibility.Visible) Cut(SplashOverlay, 0, interactive: false);
            if (_showRegions)
            {
                CutOutline(surface, _subjectBox);
                CutOutline(surface, _feedbackBox);
                CutOutline(surface, _signalBox);
            }
            if (_showPose) CutPose(surface, scale);
            // On success Windows takes ownership of the entire region.
            if (SetWindowRgn(_videoWindow, surface, true) != 0) surface = 0;
        }
        finally { if (surface != 0) DeleteObject(surface); }

        void Cut(FrameworkElement element, int radius, bool flushLeft = false, bool interactive = true)
        {
            if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return;
            Point origin = element.TransformToVisual(PlayerRoot).TransformPoint(default);
            if (interactive)
                _interactiveAreas.Add(new RectInt32((int)Math.Floor(origin.X * scale), (int)Math.Floor(origin.Y * scale),
                    (int)Math.Ceiling(element.ActualWidth * scale) + 1, (int)Math.Ceiling(element.ActualHeight * scale) + 1));
            int diameter = (int)Math.Round(radius * 2 * scale);
            var hole = CreateRoundRectRgn(flushLeft ? -diameter : (int)Math.Round(origin.X * scale),
                (int)Math.Round(origin.Y * scale),
                (int)Math.Round((origin.X + element.ActualWidth) * scale) + 1,
                (int)Math.Round((origin.Y + element.ActualHeight) * scale) + 1, diameter, diameter);
            if (hole == 0) return;
            try { CombineRgn(surface, surface, hole, 4 /* RGN_DIFF */); }
            finally { DeleteObject(hole); }
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint LoadCursorW(nint instance, nint name);
    [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointInt32 cursor);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref PointInt32 point);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern nint CreatePolygonRgn(PointInt32[] points, int count, int mode);
    [DllImport("gdi32.dll")] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint result, nint first, nint second, int operation);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
}
