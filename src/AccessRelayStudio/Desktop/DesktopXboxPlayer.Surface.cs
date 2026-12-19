using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Graphics;

namespace EliteScriptStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    private (uint Id, PointInt32 Cursor)? _dragStart;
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

    // Let Windows move the frame from the first press over the native video.
    // The renderer is a separate HWND, so XAML may never receive that press.
    private bool IsPicture(nint screenPoint)
    {
        var p = new PointInt32(unchecked((short)screenPoint), unchecked((short)(screenPoint >> 16)));
        if (!ScreenToClient(_frame, ref p) || p.X < 0 || p.Y < 0 || p.X >= _videoWidth || p.Y >= _videoHeight) return false;
        foreach (var area in _interactiveAreas)
            if (p.X >= area.X && p.X < area.X + area.Width && p.Y >= area.Y && p.Y < area.Y + area.Height) return false;
        return true;
    }

    // Keep clicks on the six-dot button, but let dragging it move the player.
    // The same path covers pointer input delivered directly to the XAML surface.
    private void RegisterDrag(UIElement element)
    {
        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!_closing && !FullScreen && e.GetCurrentPoint(element).Properties.IsLeftButtonPressed && GetCursorPos(out var point))
                _dragStart = (e.Pointer.PointerId, point);
        }), true);
        element.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (element == VideoArea) UpdateVideoCursor();
            if (_dragStart is not { } start || start.Id != e.Pointer.PointerId || _closing || FullScreen) return;
            if (!e.GetCurrentPoint(element).Properties.IsLeftButtonPressed) { CancelDrag(); return; }
            if (!GetCursorPos(out var point) || Math.Max(Math.Abs(point.X - start.Cursor.X), Math.Abs(point.Y - start.Cursor.Y))
                < 4 * (PlayerRoot.XamlRoot?.RasterizationScale ?? 1)) return;
            e.Handled = true;
            CancelDrag();
            element.ReleasePointerCaptures();
            ReleaseCapture();
            SendMessageW(_frame, 0x00A1 /* WM_NCLBUTTONDOWN */, 2 /* HTCAPTION */,
                (point.Y << 16) | (point.X & 0xffff));
        }), true);
        PointerEventHandler end = (_, e) => { if (_dragStart?.Id == e.Pointer.PointerId) CancelDrag(); };
        element.AddHandler(UIElement.PointerReleasedEvent, end, true);
        element.AddHandler(UIElement.PointerCanceledEvent, end, true);
        element.AddHandler(UIElement.PointerCaptureLostEvent, end, true);
    }

    private void CancelDrag() => _dragStart = null;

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
            _interactiveAreas.Clear();
            // Preserve the hover target even when the corner buttons are hidden.
            _interactiveAreas.Add(new RectInt32(_videoWidth - (int)Math.Ceiling(WindowControlHotspot.ActualWidth * scale), 0,
                (int)Math.Ceiling(WindowControlHotspot.ActualWidth * scale), (int)Math.Ceiling(WindowControlHotspot.ActualHeight * scale)));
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
            _interactiveAreas.Add(new RectInt32((int)Math.Floor(origin.X * scale), (int)Math.Floor(origin.Y * scale),
                (int)Math.Ceiling(element.ActualWidth * scale) + 1, (int)Math.Ceiling(element.ActualHeight * scale) + 1));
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
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint SendMessageW(nint hwnd, uint message, nuint key, nint data);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointInt32 cursor);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref PointInt32 point);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint result, nint first, nint second, int operation);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
}
