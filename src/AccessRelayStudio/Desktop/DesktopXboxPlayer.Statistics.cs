using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Windows.Graphics;

namespace AccessRelayStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    internal Func<StreamOverlaySettings>? ReadStreamOverlay { private get; init; }
    internal Action? ToggleStreamOverlay { private get; init; }
    private DesktopGameNoticeWindow? _surfaceStats;
    private readonly StreamReadingStrip _strip = new();
    private StreamReading[] _streamReadings = [];

    internal void RefreshStreamOverlay()
    {
        if (_closing || ReadStreamOverlay?.Invoke() is not { } options) return;
        if (_panel == Panel.Settings)
        {
            StreamStatsToggle.IsEnabled = options.HasSelection;
            string action = !options.HasSelection ? "No statistics selected in Studio" :
                options.Enabled ? "Hide stream statistics" : "Show stream statistics";
            if (!Equals(StreamStatsToggle.Content, action))
            {
                StreamStatsToggle.Content = action;
                AutomationProperties.SetName(StreamStatsToggle, action);
            }
        }

        _streamReadings = _connection is { Stopping: false, VideoStarted: true } connection &&
            SplashOverlay.Visibility != Visibility.Visible && !_disconnected
            ? StreamStatistics.Format(options, connection.Stats, Stopwatch.GetTimestamp()) : [];
        if (_streamReadings.Length == 0) { HideStreamOverlay(); return; }
        LayoutStreamOverlay();
    }

    private void HideStreamOverlay()
    {
        _streamReadings = [];
        if (StreamHud.Visibility == Visibility.Visible) StreamHud.Visibility = Visibility.Collapsed;
        if (_surfaceStats?.IsShown == true) _surfaceStats.Hide();
    }

    // Reserve space for the controls only where they overlap the top row.
    // Each row stays anchored to the top right, even as the values change.
    private double _statsLeft;
    private void LayoutStreamOverlay()
    {
        if (_closing || _streamReadings.Length == 0 || PlayerRoot.XamlRoot is not { } root) return;
        double width = AppWindow.ClientSize.Width / root.RasterizationScale;
        if (width <= 0) return;
        _statsLeft = Rail.Visibility == Visibility.Visible ? Rail.ActualWidth :
            Options.Visibility == Visibility.Visible ? Options.ActualWidth + 14 :
            Details.Visibility == Visibility.Visible ? Details.Width + 14 : 0;
        if (_panel is Panel.PosePrompt or Panel.Feedback || width - _statsLeft < 200 ||
            StrokeCaptureHud.Visibility == Visibility.Visible)
        {
            StreamHud.Visibility = Visibility.Collapsed;
            if (_surfaceStats?.IsShown == true) _surfaceStats.Hide();
            return;
        }
        if (_videoWindow != 0)
        {
            StreamHud.Visibility = Visibility.Collapsed;
            _surfaceStats ??= new DesktopGameNoticeWindow(_frame);
            _surfaceStats.ShowStatistics(_streamReadings, StreamOverlayBounds());
            return;
        }
        if (_surfaceStats?.IsShown == true) _surfaceStats.Hide();
        StreamHud.Margin = new Thickness(_statsLeft, 0, 0, 0);
        _strip.Update(StreamReadings, _streamReadings, width - _statsLeft - StreamHud.Padding.Left - StreamHud.Padding.Right);
        StreamHud.Visibility = Visibility.Visible;
    }

    private RectInt32 StreamOverlayBounds()
    {
        var origin = new PointInt32();
        if (!ClientToScreen(_frame, ref origin)) return default;
        double scale = PlayerRoot.XamlRoot?.RasterizationScale ?? 1;
        int left = (int)Math.Round(_statsLeft * scale);
        var size = AppWindow.ClientSize;
        return new(origin.X + left, origin.Y, size.Width - left, size.Height);
    }

    private void FollowStreamOverlay()
    {
        if (_surfaceStats?.IsShown == true) _surfaceStats.Follow(StreamOverlayBounds());
    }
}
