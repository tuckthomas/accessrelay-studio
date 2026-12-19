using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Graphics;

namespace EliteScriptStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    private (uint Id, PointInt32 Cursor, PointInt32 Window)? _dragStart;
    private bool _dragging, _pointerOnVideo;
    private readonly nint _videoArrow = LoadCursorW(0, 32512 /* IDC_ARROW */);

    private void UpdateVideoCursor()
    {
        _pointerOnVideo = true;
        if (_videoArrow != 0) SetCursor(_videoArrow);
    }
    private bool _layoutPending;
    private int _videoWidth, _videoHeight;

    private bool PointerInWindowControls()
    {
        if (PlayerRoot.XamlRoot is not { } root || !GetCursorPos(out var cursor) ||
            !ScreenToClient(_frame, ref cursor)) return false;
        var scale = root.RasterizationScale;
        var right = PlayerRoot.ActualWidth - cursor.X / scale;
        var top = cursor.Y / scale;
        // Allow a little room for the resize border and unsteady movement.
        return right >= -8 && right <= WindowControlHotspot.ActualWidth + 16 &&
               top >= -8 && top <= WindowControlHotspot.ActualHeight + 16;
    }

    private void StartDrag(object sender, PointerRoutedEventArgs e)
    {
        if (FullScreen || _dragStart.HasValue || !e.GetCurrentPoint(VideoArea).Properties.IsLeftButtonPressed ||
            !GetCursorPos(out var cursor) || !VideoArea.CapturePointer(e.Pointer)) return;
        UpdateVideoCursor();
        _dragStart = (e.Pointer.PointerId, cursor, AppWindow.Position);
        _dragging = false;
    }

    private void CancelDrag()
    {
        if (!_dragStart.HasValue) return;
        _dragStart = null;
        _dragging = false;
        VideoArea.ReleasePointerCaptures();
    }

    private void EndDrag(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStart?.Id == e.Pointer.PointerId) CancelDrag();
    }

    private void MovePlayer(object sender, PointerRoutedEventArgs e)
    {
        UpdateVideoCursor();
        if (_dragStart is not { } start || e.Pointer.PointerId != start.Id) return;
        if (FullScreen || !e.GetCurrentPoint(VideoArea).Properties.IsLeftButtonPressed) { CancelDrag(); return; }
        if (!GetCursorPos(out var cursor)) return;
        // Keep the original grab point in screen pixels. Never rebase on the
        // moving video or hand a gesture halfway through to the title bar.
        int dx = cursor.X - start.Cursor.X, dy = cursor.Y - start.Cursor.Y;
        if (!_dragging && Math.Max(Math.Abs(dx), Math.Abs(dy)) < 4 * (PlayerRoot.XamlRoot?.RasterizationScale ?? 1)) return;
        _dragging = true;
        var target = new PointInt32(start.Window.X + dx, start.Window.Y + dy);
        var current = AppWindow.Position;
        if (target.X != current.X || target.Y != current.Y) AppWindow.Move(target);
        e.Handled = true;
    }

    private void LayoutPlayer()
    {
        if (_closing || VideoHandle == 0 || PlayerRoot.XamlRoot is not { } root) return;
        var size = AppWindow.ClientSize;
        if (size.Width <= 0 || size.Height <= 0) return;
        var width = size.Width / root.RasterizationScale;
        bool compact = width < 810;
        foreach (var label in new[] { SoundText, ExpandText, SettingsText, FeedbackText, DisconnectText })
            label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        foreach (var button in new[] { Sound, Expand, Settings, Feedback, Disconnect })
            button.Padding = compact ? new Thickness(0) : new Thickness(14, 0, 14, 0);
        Details.Width = Math.Clamp(width - 28, 1, _panel == Panel.Feedback ? 520 : 385);
        if (_videoWidth != size.Width || _videoHeight != size.Height)
        {
            _videoWidth = size.Width; _videoHeight = size.Height;
            SetWindowPos(VideoHandle, 0, 0, 0, size.Width, size.Height, 0x10 /* SWP_NOACTIVATE */);
        }
        if (_showRegions) RefreshDetectionBoxes();
        QueueClip();
    }

    private void QueueClip()
    {
        if (_closing || _layoutPending) return;
        _layoutPending = DispatcherQueue.TryEnqueue(() =>
        {
            _layoutPending = false;
            if (_closing || PlayerRoot.XamlRoot is not { } root || _videoWidth <= 0 || _videoHeight <= 0) return;
            PlayerRoot.UpdateLayout();
            // Use the measured toolbar width, including any longer labels or text scaling.
            // A narrow player can put its open menu below the window buttons.
            if (_panel is Panel.Options or Panel.Settings or Panel.Feedback)
            {
                FrameworkElement menu = _panel == Panel.Options ? Options : Details;
                bool wrap = menu.ActualWidth + 28 + WindowControlHotspot.ActualWidth > PlayerRoot.ActualWidth;
                double top = wrap ? WindowControlHotspot.ActualHeight + 8 : 16;
                menu.Margin = new Thickness(14, top, 14, menu == Details ? 14 : 0);
                StatusPanel.Margin = new Thickness(14, top + 60, 14, 0);
                PlayerRoot.UpdateLayout();
            }
            else StatusPanel.Margin = new Thickness(14, 76, 14, 0);
            ClipVideo(root.RasterizationScale);
        });
    }

    // The sink owns a native child HWND above the XAML visual tree. Cut only
    // the visible controls and detection outlines out of that HWND. No per-frame readback,
    // second top-level window, resized decoder or permanent letterbox.
    private void ClipVideo(double scale)
    {
        var surface = CreateRectRgn(0, 0, _videoWidth, _videoHeight);
        if (surface == 0) return;
        try
        {
            if (WindowControls.Visibility == Visibility.Visible) Cut(WindowControls, 9, flushRight: true);
            if (_panel is Panel.Grip or Panel.Rail) Cut(Rail, 9, flushLeft: true);
            else if (_panel == Panel.Options)
                foreach (FrameworkElement button in Options.Children) Cut(button, 7);
            else Cut(Details, 12);
            if (StatusPanel.Visibility == Visibility.Visible) Cut(StatusPanel, 9);
            if (_showRegions)
            {
                CutOutline(surface, _subjectBox);
                CutOutline(surface, _feedbackBox);
                CutOutline(surface, _signalBox);
            }
            // On success Windows takes ownership of the entire region.
            if (SetWindowRgn(VideoHandle, surface, true) != 0) surface = 0;
        }
        finally { if (surface != 0) DeleteObject(surface); }

        void Cut(FrameworkElement element, int radius, bool flushLeft = false, bool flushRight = false)
        {
            if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return;
            Point origin = element.TransformToVisual(PlayerRoot).TransformPoint(default);
            int diameter = (int)Math.Round(radius * 2 * scale);
            var hole = CreateRoundRectRgn(flushLeft ? -diameter : (int)Math.Round(origin.X * scale),
                (int)Math.Round(origin.Y * scale),
                flushRight ? _videoWidth + diameter : (int)Math.Round((origin.X + element.ActualWidth) * scale) + 1,
                (int)Math.Round((origin.Y + element.ActualHeight) * scale) + 1, diameter, diameter);
            if (hole == 0) return;
            try { CombineRgn(surface, surface, hole, 4 /* RGN_DIFF */); }
            finally { DeleteObject(hole); }
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint LoadCursorW(nint instance, nint name);
    [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointInt32 cursor);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref PointInt32 point);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint result, nint first, nint second, int operation);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
}
