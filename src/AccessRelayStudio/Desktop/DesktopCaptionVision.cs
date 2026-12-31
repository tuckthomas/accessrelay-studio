using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using Windows.Graphics;

namespace AccessRelayStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    // Read the existing HWND without touching WinUI from the OCR thread.
    internal nint CaptionWindow => _closing || _connection is not { VideoStarted: true, Stopping: false } ? 0 : _frame;

    // Unlike a decoded frame, the WGC fallback contains the title bar and
    // letterboxing. Keep custom regions aligned with the overlay's video bounds.
    internal VisionCrop CaptionWindowCrop(VisionCrop region)
    {
        var origin = new PointInt32();
        if (_connection?.Stats is not { Width: > 0, Height: > 0 } stats ||
            _videoWidth <= 0 || _videoHeight <= 0 || !ClientToScreen(_frame, ref origin) ||
            new DesktopGameOverlayPlacement(_frame).Bounds is not { } bounds) return region;
        var fit = PictureFit.Center(_videoWidth, _videoHeight, stats.Width, stats.Height);
        return new((origin.X - bounds.X + fit.X + region.Left * fit.Width) / bounds.Width,
            (origin.Y - bounds.Y + fit.Y + region.Top * fit.Height) / bounds.Height,
            region.Width * fit.Width / bounds.Width, region.Height * fit.Height / bounds.Height);
    }
}

internal sealed partial class DesktopVisionService
{
    internal CaptionVisualWorker StartCaptionVisuals(string source, VisionCrop custom) =>
        new(source, custom, () => _session, _runtime,
            () => _disposed ? 0 : _direct ? _xboxPlayer?.CaptionWindow ?? 0
                : _sources.FirstOrDefault(s => SourceId(s) == _selectedSourceId)?.Hwnd ?? 0,
            () => _plugin as IVisualSpeakerProvider ?? _profile as IVisualSpeakerProvider,
            region => _direct ? _xboxPlayer?.CaptionWindowCrop(region) ?? region : region);
}
