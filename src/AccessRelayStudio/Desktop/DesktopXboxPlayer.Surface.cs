using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Graphics;

namespace EliteScriptStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    private Point? _dragStart;
    private bool _layoutPending;
    private int _videoWidth, _videoHeight;

    private void StartDrag(object sender, PointerRoutedEventArgs e)
    {
        var pointer = e.GetCurrentPoint(VideoArea);
        _dragStart = !FullScreen && pointer.Properties.IsLeftButtonPressed ? pointer.Position : null;
    }

    private void MovePlayer(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStart is not { } start || FullScreen) return;
        var point = e.GetCurrentPoint(VideoArea);
        if (!point.Properties.IsLeftButtonPressed) { _dragStart = null; return; }
        if (Math.Abs(start.X - point.Position.X) + Math.Abs(start.Y - point.Position.Y) < 6) return;
        _dragStart = null;
        if (!GetCursorPos(out var cursor)) return;
        ReleaseCapture();
        SendMessageW(_frame, 0xA1 /* WM_NCLBUTTONDOWN */, 2 /* HTCAPTION */,
            (cursor.Y << 16) | (cursor.X & 0xffff));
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
    // the visible rounded controls out of that HWND. No per-frame readback,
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

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointInt32 cursor);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, uint message, nuint key, nint data);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint result, nint first, nint second, int operation);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
}
