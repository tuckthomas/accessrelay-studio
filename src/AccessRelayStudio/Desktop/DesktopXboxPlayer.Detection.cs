using EliteScriptStudio.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace EliteScriptStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    internal readonly record struct DetectionRegions(int Width, int Height, VisionCrop? Subject, VisionCrop? Signal, VisionCrop? Feedback);
    internal Func<DetectionRegions>? ReadRegions { private get; init; }
    private readonly record struct Outline(int Left, int Top, int Right, int Bottom, int Stroke);
    private Outline _subjectBox, _signalBox, _feedbackBox;
    private double _outlineScale;
    private bool _showRegions;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _overlayTimer;

    private void ToggleDetectionBoxes()
    {
        _showRegions = !_showRegions;
        OverlayOn.Visibility = VisibilityFor(_showRegions);
        OverlayText.Text = _showRegions ? "Hide boundary boxes" : "Show boundary boxes";
        AutomationProperties.SetName(Overlays, OverlayText.Text);
        ToolTipService.SetToolTip(Overlays, OverlayText.Text);
        if (_showRegions)
        {
            if (_overlayTimer is null)
            {
                _overlayTimer = DispatcherQueue.CreateTimer();
                _overlayTimer.Interval = TimeSpan.FromMilliseconds(33);
                _overlayTimer.Tick += (_, _) => RefreshDetectionBoxes();
            }
            _overlayTimer.Start();
            if (ReadRegions?.Invoke().Width is not > 0) ShowNotice("Boxes will appear when detection starts.");
        }
        else
        {
            _overlayTimer?.Stop();
            RefreshDetectionBoxes();
        }
        LayoutPlayer();
    }

    // Sample only normalized coordinates. No video frame, bitmap or second renderer
    // is needed, including when Studio is covered by the full-screen player.
    private void RefreshDetectionBoxes()
    {
        if (_closing || PlayerRoot.XamlRoot is not { } root ||
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
        var regions = _showRegions ? ReadRegions?.Invoke() ?? default : default;
        var dpi = root.RasterizationScale;
        bool rescale = dpi != _outlineScale;
        _outlineScale = dpi;
        // The video sink fits the complete source into the client area, centered.
        double fit = regions.Width > 0 && regions.Height > 0
            ? Math.Min((double)_videoWidth / regions.Width, (double)_videoHeight / regions.Height) : 0;
        double width = regions.Width * fit, height = regions.Height * fit;
        double x = (_videoWidth - width) / 2, y = (_videoHeight - height) / 2;
        int stroke = Math.Max(2, (int)Math.Round(2 * dpi));
        bool changed = Apply(SubjectBox, regions.Subject, ref _subjectBox);
        changed |= Apply(SignalBox, regions.Signal, ref _signalBox);
        changed |= Apply(FeedbackBox, regions.Feedback, ref _feedbackBox);
        if (changed) QueueClip();

        bool Apply(Border border, VisionCrop? region, ref Outline previous)
        {
            Outline next = default;
            if (region is { } r && fit > 0 && r.Width > 0 && r.Height > 0 &&
                double.IsFinite(r.Left + r.Top + r.Width + r.Height))
            {
                // Put the stroke just outside the measured pixels, even on a thin target.
                int left = Math.Max(0, (int)Math.Round(x + Math.Clamp(r.Left, 0, 1) * width) - stroke);
                int top = Math.Max(0, (int)Math.Round(y + Math.Clamp(r.Top, 0, 1) * height) - stroke);
                int right = Math.Min(_videoWidth, (int)Math.Round(x + Math.Clamp(r.Left + r.Width, 0, 1) * width) + stroke);
                int bottom = Math.Min(_videoHeight, (int)Math.Round(y + Math.Clamp(r.Top + r.Height, 0, 1) * height) + stroke);
                if (right - left > 2 * stroke && bottom - top > 2 * stroke)
                    next = new(left, top, right, bottom, stroke);
            }
            if (next == previous && (!rescale || next == default)) return false;
            previous = next;
            border.Visibility = VisibilityFor(next != default);
            if (next != default)
            {
                border.Margin = new Thickness(next.Left / dpi, next.Top / dpi, 0, 0);
                border.Width = (next.Right - next.Left) / dpi;
                border.Height = (next.Bottom - next.Top) / dpi;
                border.BorderThickness = new Thickness(next.Stroke / dpi);
            }
            return true;
        }
    }

    private static void CutOutline(nint surface, Outline box)
    {
        if (box == default) return;
        var outer = CreateRectRgn(box.Left, box.Top, box.Right, box.Bottom);
        var inner = CreateRectRgn(box.Left + box.Stroke, box.Top + box.Stroke,
            box.Right - box.Stroke, box.Bottom - box.Stroke);
        try
        {
            const int difference = 4; // RGN_DIFF
            if (outer != 0 && inner != 0 && CombineRgn(outer, outer, inner, difference) != 0)
                CombineRgn(surface, surface, outer, difference);
        }
        finally
        {
            if (inner != 0) DeleteObject(inner);
            if (outer != 0) DeleteObject(outer);
        }
    }
}
