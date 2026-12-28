using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics;

namespace AccessRelayStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    internal readonly record struct DetectionRegions(int Width, int Height, VisionCrop? Subject, VisionCrop? Signal, VisionCrop? Feedback);
    internal readonly record struct PoseOverlayStatus(bool Supported, bool EnabledInPlugin, string Reason);
    internal readonly record struct PoseOverlayData(int Width, int Height, VisionPersonPose[]? People,
        VisionKeypoint[]? TrackedKeypoints, bool CaptureRunning, bool PoseAllowed,
        VisionHandPose[]? Hands = null, VisionScenePerson[]? Scene = null);
    internal Func<DetectionRegions>? ReadRegions { private get; init; }
    internal Func<VisionGuideFrame?>? ReadGuides { private get; init; }
    private bool _showGuides;

    private void SyncGuides()
    {
        bool enabled = !_disconnected && ReadGuides?.Invoke() != null;
        if (enabled == _showGuides) return;
        _showGuides = enabled;
        PoseCanvas.Visibility = VisibilityFor(_showPose || enabled);
        if (enabled) { EnsureOverlayTimer(); _overlayTimer!.Start(); }
        else if (!_showRegions && !_showPose) _overlayTimer?.Stop();
        RefreshDetectionBoxes();
    }
    internal Func<PoseOverlayStatus>? ReadPoseStatus { private get; init; }
    internal Func<Task<bool>>? EnablePluginPose { private get; init; }
    internal Func<PoseOverlayData>? ReadPoseData { private get; init; }
    internal Action<bool>? PoseOverlayToggled { private get; init; }
    internal Func<VisionPlayerMenu?>? ReadPluginMenu { private get; init; }
    internal Func<string, System.Text.Json.JsonElement, Task<VisionPlayerMenu?>>? ApplyPluginControl { private get; init; }
    private OverlayOutline _subjectBox, _signalBox, _feedbackBox;
    private List<BoneSegment> _poseBones = [], _previousPoseBones = [];
    private List<JointDot> _poseJoints = [], _previousPoseJoints = [];
    private readonly List<Line> _poseLinePool = [];
    private readonly List<Ellipse> _poseJointPool = [];
    private double _outlineScale;
    private bool _showRegions, _showPose, _awaitingFirstPose;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _overlayTimer;

    private void EnsureOverlayTimer()
    {
        if (_overlayTimer is not null) return;
        _overlayTimer = DispatcherQueue.CreateTimer();
        _overlayTimer.Interval = TimeSpan.FromMilliseconds(33);
        _overlayTimer.Tick += (_, _) => RefreshDetectionBoxes();
    }

    private void ToggleDetectionBoxes()
    {
        _showRegions = !_showRegions;
        OverlayOn.Visibility = VisibilityFor(_showRegions);
        OverlayText.Text = _showRegions ? "Hide boundary boxes" : "Show boundary boxes";
        AutomationProperties.SetName(Overlays, OverlayText.Text);
        ToolTipService.SetToolTip(Overlays, OverlayText.Text);
        if (_showRegions)
        {
            EnsureOverlayTimer();
            _overlayTimer!.Start();
            if (ReadRegions?.Invoke().Width is not > 0) ShowNotice("Boxes will appear when detection starts.");
        }
        else
        {
            if (!_showPose && !_showGuides) _overlayTimer?.Stop();
            RefreshDetectionBoxes();
        }
        SyncOverlayControlsState();
        LayoutPlayer();
    }

    private void TogglePoseOverlay(bool keyboard)
    {
        if (_showPose)
        {
            SetPoseOverlayVisualState(false);
            if (!_showRegions && !_showGuides) _overlayTimer?.Stop();
            RefreshDetectionBoxes();
            SyncOverlayControlsState();
            LayoutPlayer();
            return;
        }
        var status = ReadPoseStatus?.Invoke() ?? new(false, false, "Pose detection is unavailable until capture starts.");
        if (!status.Supported)
        {
            ShowNotice(status.Reason);
            return;
        }
        if (!status.EnabledInPlugin)
        {
            _returnPanelFromModal = _panel == Panel.PluginMenu ? Panel.PluginMenu : Panel.Options;
            ShowPanel(Panel.PosePrompt, keyboard, PoseModalEnable);
            return;
        }
        ActivatePoseOverlay();
    }

    private void ActivatePoseOverlay()
    {
        SetPoseOverlayVisualState(true);
        EnsureOverlayTimer();
        _overlayTimer!.Start();
        if (ReadPoseData?.Invoke().CaptureRunning != true)
            ShowNotice("Pose overlay will appear when stream capture starts.");
        RefreshDetectionBoxes();
        SyncOverlayControlsState();
        LayoutPlayer();
    }

    private void SetPoseOverlayVisualState(bool enabled)
    {
        _showPose = enabled;
        _awaitingFirstPose = enabled;
        XboxRemoteConnection.Trace($"Pose overlay enabled={enabled}.");
        PoseOverlayOn.Visibility = VisibilityFor(enabled);
        PoseOverlayText.Text = enabled ? "Hide pose overlay" : "Show pose overlay";
        AutomationProperties.SetName(PoseOverlays, PoseOverlayText.Text);
        ToolTipService.SetToolTip(PoseOverlays, PoseOverlayText.Text);
        PoseCanvas.Visibility = VisibilityFor(enabled || _showGuides);
        PoseOverlayToggled?.Invoke(enabled);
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
        var fit = PictureFit.Center(_videoWidth, _videoHeight, regions.Width, regions.Height);
        int stroke = Math.Max(2, (int)Math.Round(2 * dpi));
        bool changed = Apply(SubjectBox, regions.Subject, ref _subjectBox);
        changed |= Apply(SignalBox, regions.Signal, ref _signalBox);
        changed |= Apply(FeedbackBox, regions.Feedback, ref _feedbackBox);
        changed |= RefreshPoseOverlay(dpi);
        if (changed) QueueClip();

        bool Apply(Border border, VisionCrop? region, ref OverlayOutline previous)
        {
            var next = OverlayGeometry.Outline(region, fit, _videoWidth, _videoHeight, stroke);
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

    private bool RefreshPoseOverlay(double dpi)
    {
        (_poseBones, _previousPoseBones) = (_previousPoseBones, _poseBones);
        (_poseJoints, _previousPoseJoints) = (_previousPoseJoints, _poseJoints);
        _poseBones.Clear();
        _poseJoints.Clear();
        if (_showGuides && ReadGuides?.Invoke() is { } guides)
            OverlayGeometry.AddGuides(PictureFit.Center(_videoWidth, _videoHeight, guides.Width, guides.Height).Over(dpi),
                guides, _poseBones);
        if (_showPose && ReadPoseData?.Invoke() is { CaptureRunning: true, PoseAllowed: true, Width: > 0, Height: > 0 } data)
        {
            var fit = PictureFit.Center(_videoWidth, _videoHeight, data.Width, data.Height).Over(dpi);
            OverlayGeometry.AddPose(fit, data.People, data.TrackedKeypoints, data.Hands, data.Scene, _poseBones, _poseJoints);
        }

        bool changed = _previousPoseBones.Count != _poseBones.Count || _previousPoseJoints.Count != _poseJoints.Count;
        if (!changed)
        {
            for (int i = 0; i < _poseBones.Count && !changed; i++) changed = _previousPoseBones[i] != _poseBones[i];
            for (int i = 0; i < _poseJoints.Count && !changed; i++) changed = _previousPoseJoints[i] != _poseJoints[i];
        }
        if (!changed) return false;

        var brush = PlayerRoot.Resources["PoseOutline"] as Brush ?? PoseOverlayOn.Stroke;
        var defender = PlayerRoot.Resources["PoseDefenderOutline"] as Brush ?? brush;
        var teammate = PlayerRoot.Resources["PoseTeammateOutline"] as Brush ?? brush;
        Brush Tone(PoseTone tone) => tone switch { PoseTone.Defender => defender, PoseTone.Teammate => teammate, _ => brush };
        while (_poseLinePool.Count < _poseBones.Count)
        {
            var line = new Line { Stroke = brush, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            _poseLinePool.Add(line);
            PoseCanvas.Children.Add(line);
        }
        for (int i = 0; i < _poseLinePool.Count; i++)
        {
            var line = _poseLinePool[i];
            if (i < _poseBones.Count)
            {
                var b = _poseBones[i];
                line.Stroke = Tone(b.Tone);
                // Thickness also separates defenders without relying on color.
                line.StrokeThickness = b.Tone == PoseTone.Defender ? 4 : 2;
                line.X1 = b.X1; line.Y1 = b.Y1; line.X2 = b.X2; line.Y2 = b.Y2;
                line.Visibility = Visibility.Visible;
            }
            else line.Visibility = Visibility.Collapsed;
        }

        while (_poseJointPool.Count < _poseJoints.Count)
        {
            var dot = new Ellipse { Fill = brush };
            _poseJointPool.Add(dot);
            PoseCanvas.Children.Add(dot);
        }
        for (int i = 0; i < _poseJointPool.Count; i++)
        {
            var dot = _poseJointPool[i];
            if (i < _poseJoints.Count)
            {
                var j = _poseJoints[i];
                dot.Fill = Tone(j.Tone);
                dot.Width = dot.Height = j.Radius * 2;
                Canvas.SetLeft(dot, j.X - j.Radius);
                Canvas.SetTop(dot, j.Y - j.Radius);
                dot.Visibility = Visibility.Visible;
            }
            else dot.Visibility = Visibility.Collapsed;
        }
        if (_awaitingFirstPose && _poseJoints.Count > 0)
        {
            _awaitingFirstPose = false;
            XboxRemoteConnection.Trace($"Pose overlay populated: {_poseJoints.Count} joints, {_poseBones.Count} segments.");
        }
        return true;
    }

    private void CutPose(nint surface, double scale)
    {
        const int difference = 4; // RGN_DIFF
        foreach (var b in _poseBones)
        {
            int halfStroke = Math.Max(2, (int)Math.Ceiling((b.Tone == PoseTone.Defender ? 2.5 : 1.5) * scale));
            double x1 = b.X1 * scale, y1 = b.Y1 * scale, x2 = b.X2 * scale, y2 = b.Y2 * scale;
            double dx = x2 - x1, dy = y2 - y1;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1) continue;
            double nx = -dy / len * halfStroke, ny = dx / len * halfStroke;
            PointInt32[] quad =
            [
                new((int)Math.Round(x1 + nx), (int)Math.Round(y1 + ny)),
                new((int)Math.Round(x1 - nx), (int)Math.Round(y1 - ny)),
                new((int)Math.Round(x2 - nx), (int)Math.Round(y2 - ny)),
                new((int)Math.Round(x2 + nx), (int)Math.Round(y2 + ny)),
            ];
            var poly = CreatePolygonRgn(quad, 4, 2 /* WINDING */);
            if (poly == 0) continue;
            try { CombineRgn(surface, surface, poly, difference); }
            finally { DeleteObject(poly); }
        }
        foreach (var j in _poseJoints)
        {
            int cx = (int)Math.Round(j.X * scale), cy = (int)Math.Round(j.Y * scale);
            int r = Math.Max(2, (int)Math.Ceiling(j.Radius * scale));
            var hole = CreateRectRgn(cx - r, cy - r, cx + r, cy + r);
            if (hole == 0) continue;
            try { CombineRgn(surface, surface, hole, difference); }
            finally { DeleteObject(hole); }
        }
    }

    private static void CutOutline(nint surface, OverlayOutline box)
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
