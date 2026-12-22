using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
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
    internal Func<PoseOverlayStatus>? ReadPoseStatus { private get; init; }
    internal Func<Task<bool>>? EnablePluginPose { private get; init; }
    internal Func<PoseOverlayData>? ReadPoseData { private get; init; }
    internal Action<bool>? PoseOverlayToggled { private get; init; }
    internal Func<VisionPlayerMenu?>? ReadPluginMenu { private get; init; }
    internal Func<string, System.Text.Json.JsonElement, Task<VisionPlayerMenu?>>? ApplyPluginControl { private get; init; }
    private readonly record struct Outline(int Left, int Top, int Right, int Bottom, int Stroke);
    private readonly record struct BoneSegment(double X1, double Y1, double X2, double Y2, PoseTone Tone = PoseTone.Player);
    private readonly record struct JointDot(double X, double Y, double Radius, PoseTone Tone = PoseTone.Player);
    private enum PoseTone { Player, Defender, Teammate }
    private static readonly (int A, int B)[] PoseBones =
    [
        (0, 1), (0, 2), (1, 3), (2, 4),
        (5, 6), (5, 7), (7, 9), (6, 8), (8, 10),
        (5, 11), (6, 12), (11, 12),
        (11, 13), (13, 15), (12, 14), (14, 16)
    ];
    private static readonly (int A, int B)[] HandBones =
    [
        (0, 1), (1, 2), (2, 3), (3, 4),
        (0, 5), (5, 6), (6, 7), (7, 8),
        (0, 9), (9, 10), (10, 11), (11, 12),
        (0, 13), (13, 14), (14, 15), (15, 16),
        (0, 17), (17, 18), (18, 19), (19, 20),
        (5, 9), (9, 13), (13, 17)
    ];
    private Outline _subjectBox, _signalBox, _feedbackBox;
    private readonly List<BoneSegment> _poseBones = [];
    private readonly List<JointDot> _poseJoints = [];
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
            if (!_showPose) _overlayTimer?.Stop();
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
            if (!_showRegions) _overlayTimer?.Stop();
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
        PoseCanvas.Visibility = VisibilityFor(enabled);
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
        double fit = regions.Width > 0 && regions.Height > 0
            ? Math.Min((double)_videoWidth / regions.Width, (double)_videoHeight / regions.Height) : 0;
        double width = regions.Width * fit, height = regions.Height * fit;
        double x = (_videoWidth - width) / 2, y = (_videoHeight - height) / 2;
        int stroke = Math.Max(2, (int)Math.Round(2 * dpi));
        bool changed = Apply(SubjectBox, regions.Subject, ref _subjectBox);
        changed |= Apply(SignalBox, regions.Signal, ref _signalBox);
        changed |= Apply(FeedbackBox, regions.Feedback, ref _feedbackBox);
        changed |= RefreshPoseOverlay(dpi);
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

    private bool RefreshPoseOverlay(double dpi)
    {
        var previousBones = _poseBones.ToArray();
        var previousJoints = _poseJoints.ToArray();
        _poseBones.Clear();
        _poseJoints.Clear();
        if (_showPose && ReadPoseData?.Invoke() is { CaptureRunning: true, PoseAllowed: true, Width: > 0, Height: > 0 } data)
        {
            double fit = Math.Min((double)_videoWidth / data.Width, (double)_videoHeight / data.Height);
            double width = data.Width * fit, height = data.Height * fit;
            double offsetX = (_videoWidth - width) / 2, offsetY = (_videoHeight - height) / 2;
            const double minConfidence = 0.25;
            double radius = 3.5;

            void AddPerson(VisionKeypoint[] keypoints, PoseTone tone = PoseTone.Player)
            {
                if (keypoints.Length != 17) return;
                foreach (var (a, b) in PoseBones)
                {
                    var pa = keypoints[a];
                    var pb = keypoints[b];
                    if (pa.Confidence < minConfidence || pb.Confidence < minConfidence ||
                        !double.IsFinite(pa.X + pa.Y + pb.X + pb.Y)) continue;
                    double x1 = (offsetX + Math.Clamp(pa.X, 0, 1) * width) / dpi;
                    double y1 = (offsetY + Math.Clamp(pa.Y, 0, 1) * height) / dpi;
                    double x2 = (offsetX + Math.Clamp(pb.X, 0, 1) * width) / dpi;
                    double y2 = (offsetY + Math.Clamp(pb.Y, 0, 1) * height) / dpi;
                    _poseBones.Add(new(x1, y1, x2, y2, tone));
                }
                foreach (var pt in keypoints)
                {
                    if (pt.Confidence < minConfidence || !double.IsFinite(pt.X + pt.Y)) continue;
                    double cx = (offsetX + Math.Clamp(pt.X, 0, 1) * width) / dpi;
                    double cy = (offsetY + Math.Clamp(pt.Y, 0, 1) * height) / dpi;
                    _poseJoints.Add(new(cx, cy, radius, tone));
                }
            }

            if (data.TrackedKeypoints is { Length: 17 } tracked) AddPerson(tracked);
            else if (data.Scene is { } scene)
            {
                bool subjectKnown = scene.Any(p => p.Role == VisionSceneRole.Subject);
                foreach (var person in scene)
                    if (person.Relevant)
                        AddPerson(person.Pose.Keypoints, person.Role switch
                        {
                            VisionSceneRole.Teammate => PoseTone.Teammate,
                            VisionSceneRole.Opponent => PoseTone.Defender,
                            // Near the known player, an unidentified person counts as a possible defender.
                            VisionSceneRole.Unknown when subjectKnown => PoseTone.Defender,
                            _ => PoseTone.Player
                        });
            }
            else if (data.People is { Length: > 0 } people)
            {
                foreach (var person in people) AddPerson(person.Keypoints);
            }

            if (data.Hands is { Length: > 0 } hands)
            {
                const double handMinScore = 0.25;
                foreach (var hand in hands)
                {
                    if (hand.Score < handMinScore || hand.Keypoints.Length != 21) continue;
                    foreach (var (a, b) in HandBones)
                    {
                        var pa = hand.Keypoints[a];
                        var pb = hand.Keypoints[b];
                        if (!double.IsFinite(pa.X + pa.Y + pb.X + pb.Y)) continue;
                        double x1 = (offsetX + Math.Clamp(pa.X, 0, 1) * width) / dpi;
                        double y1 = (offsetY + Math.Clamp(pa.Y, 0, 1) * height) / dpi;
                        double x2 = (offsetX + Math.Clamp(pb.X, 0, 1) * width) / dpi;
                        double y2 = (offsetY + Math.Clamp(pb.Y, 0, 1) * height) / dpi;
                        _poseBones.Add(new(x1, y1, x2, y2));
                    }
                    foreach (var pt in hand.Keypoints)
                    {
                        if (!double.IsFinite(pt.X + pt.Y)) continue;
                        double cx = (offsetX + Math.Clamp(pt.X, 0, 1) * width) / dpi;
                        double cy = (offsetY + Math.Clamp(pt.Y, 0, 1) * height) / dpi;
                        _poseJoints.Add(new(cx, cy, 2.0));
                    }
                    if (hand.Ball is { Radius: > 0 } ball &&
                        double.IsFinite(ball.CenterX + ball.CenterY + ball.Radius))
                    {
                        double bcx = (offsetX + Math.Clamp(ball.CenterX, 0, 1) * width) / dpi;
                        double bcy = (offsetY + Math.Clamp(ball.CenterY, 0, 1) * height) / dpi;
                        double br = (ball.Radius * width) / dpi;
                        const int segs = 12;
                        for (int s = 0; s < segs; s++)
                        {
                            double a1 = s * 2 * Math.PI / segs;
                            double a2 = (s + 1) * 2 * Math.PI / segs;
                            _poseBones.Add(new(
                                bcx + Math.Cos(a1) * br, bcy + Math.Sin(a1) * br,
                                bcx + Math.Cos(a2) * br, bcy + Math.Sin(a2) * br));
                        }
                    }
                }
            }
        }

        bool changed = previousBones.Length != _poseBones.Count || previousJoints.Length != _poseJoints.Count;
        if (!changed)
        {
            for (int i = 0; i < _poseBones.Count && !changed; i++) changed = previousBones[i] != _poseBones[i];
            for (int i = 0; i < _poseJoints.Count && !changed; i++) changed = previousJoints[i] != _poseJoints[i];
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
