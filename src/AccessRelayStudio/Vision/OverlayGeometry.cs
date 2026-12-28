using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

internal enum PoseTone { Player, Defender, Teammate }
internal readonly record struct BoneSegment(double X1, double Y1, double X2, double Y2, PoseTone Tone = PoseTone.Player);
internal readonly record struct JointDot(double X, double Y, double Radius, PoseTone Tone = PoseTone.Player);
internal readonly record struct OverlayOutline(int Left, int Top, int Right, int Bottom, int Stroke);

/// <summary>Where the captured picture sits on a surface. Detection results are fractions of that picture.</summary>
internal readonly record struct PictureFit(double X, double Y, double Width, double Height)
{
    /// <summary>Fits the whole picture into the surface, centered, without changing its shape.</summary>
    internal static PictureFit Center(double surfaceWidth, double surfaceHeight, int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) return default;
        double fit = Math.Min(surfaceWidth / sourceWidth, surfaceHeight / sourceHeight);
        double width = sourceWidth * fit, height = sourceHeight * fit;
        return new((surfaceWidth - width) / 2, (surfaceHeight - height) / 2, width, height);
    }

    internal PictureFit Over(double scale) => new(X / scale, Y / scale, Width / scale, Height / scale);
}

/// <summary>Turns detection results into shapes. Studio's own player and the overlay on another app's window
/// draw the same shapes.</summary>
internal static class OverlayGeometry
{
    // A sparse fill leaves the video visible on both color-keyed and XAML surfaces.
    // Limit all coordinates to the fitted picture, including in letterboxed players.
    internal static void AddGuides(PictureFit fit, VisionGuideFrame guides, List<BoneSegment> output)
    {
        if (fit.Width <= 0 || fit.Height <= 0 || guides.Paths is not { Length: <= 32 }) return;
        Span<double> intersections = stackalloc double[128];
        int limit = output.Count + 320;
        foreach (var path in guides.Paths)
        {
            if (path.Points is not { Length: >= 2 and <= 128 } points ||
                points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) continue;
            var tone = path.Ink switch
            {
                VisionGuideInk.Secondary => PoseTone.Defender,
                VisionGuideInk.Accent => PoseTone.Teammate,
                _ => PoseTone.Player
            };
            void Draw(double x, double y, double endX, double endY)
            {
                if (output.Count >= limit) return;
                output.Add(new(fit.X + fit.Width * x, fit.Y + fit.Height * y,
                    fit.X + fit.Width * endX, fit.Y + fit.Height * endY, tone));
            }
            if (path.Fill)
            {
                for (int row = 1; row < 48 && output.Count < limit; row += path.Estimated ? 2 : 1)
                {
                    double y = row / 48d;
                    int count = 0;
                    for (int i = 0; i < points.Length; i++)
                    {
                        var p = points[i];
                        var q = points[(i + 1) % points.Length];
                        if ((p.Y > y) == (q.Y > y)) continue;
                        intersections[count++] = p.X + (q.X - p.X) * ((y - p.Y) / (q.Y - p.Y));
                    }
                    intersections[..count].Sort();
                    for (int j = 1; j < count; j += 2)
                    {
                        double a = Math.Max(0, intersections[j - 1]), b = Math.Min(1, intersections[j]);
                        if (a < b) Draw(a, y, b, y);
                    }
                }
                continue;
            }
            for (int i = 1; i < points.Length && output.Count < limit; i++)
            {
                var p = points[i - 1]; var q = points[i];
                double dx = q.X - p.X, dy = q.Y - p.Y, low = 0, high = 1;
                if (!Clip(p.X, dx, ref low, ref high) || !Clip(p.Y, dy, ref low, ref high)) continue;
                double length = Math.Sqrt(dx * dx * fit.Width * fit.Width + dy * dy * fit.Height * fit.Height);
                if (length < 1 || !double.IsFinite(length)) continue;
                double step = path.Estimated ? 19 / length : 1;
                for (double a = low; a < high && output.Count < limit; a += step)
                {
                    double b = Math.Min(high, a + step * (path.Estimated ? .55 : 1));
                    Draw(p.X + a * dx, p.Y + a * dy, p.X + b * dx, p.Y + b * dy);
                }
            }
        }
        static bool Clip(double start, double delta, ref double low, ref double high)
        {
            if (Math.Abs(delta) < 1e-9) return start is >= 0 and <= 1;
            double a = -start / delta, b = (1 - start) / delta;
            low = Math.Max(low, Math.Min(a, b)); high = Math.Min(high, Math.Max(a, b));
            return high > low;
        }
    }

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

    /// <summary>The box around a region in surface pixels, or default when there is nothing to draw.</summary>
    internal static OverlayOutline Outline(VisionCrop? region, PictureFit fit, int surfaceWidth, int surfaceHeight, int stroke)
    {
        if (region is not { } r || fit.Width <= 0 || r.Width <= 0 || r.Height <= 0 ||
            !double.IsFinite(r.Left + r.Top + r.Width + r.Height)) return default;
        // Put the stroke just outside the measured pixels, even on a thin target.
        int left = Math.Max(0, (int)Math.Round(fit.X + Math.Clamp(r.Left, 0, 1) * fit.Width) - stroke);
        int top = Math.Max(0, (int)Math.Round(fit.Y + Math.Clamp(r.Top, 0, 1) * fit.Height) - stroke);
        int right = Math.Min(surfaceWidth, (int)Math.Round(fit.X + Math.Clamp(r.Left + r.Width, 0, 1) * fit.Width) + stroke);
        int bottom = Math.Min(surfaceHeight, (int)Math.Round(fit.Y + Math.Clamp(r.Top + r.Height, 0, 1) * fit.Height) + stroke);
        return right - left > 2 * stroke && bottom - top > 2 * stroke ? new(left, top, right, bottom, stroke) : default;
    }

    /// <summary>Adds the skeletons to draw. Positions use the units of <paramref name="fit"/>. Joint sizes do not scale with it.</summary>
    internal static void AddPose(PictureFit fit, VisionPersonPose[]? people, VisionKeypoint[]? tracked, VisionHandPose[]? hands,
        VisionScenePerson[]? scene, List<BoneSegment> bones, List<JointDot> joints)
    {
        const double minConfidence = 0.25;
        double X(double value) => fit.X + Math.Clamp(value, 0, 1) * fit.Width;
        double Y(double value) => fit.Y + Math.Clamp(value, 0, 1) * fit.Height;

        void AddPerson(VisionKeypoint[] keypoints, PoseTone tone = PoseTone.Player)
        {
            if (keypoints.Length != 17) return;
            foreach (var (a, b) in PoseBones)
            {
                var pa = keypoints[a];
                var pb = keypoints[b];
                if (pa.Confidence < minConfidence || pb.Confidence < minConfidence ||
                    !double.IsFinite(pa.X + pa.Y + pb.X + pb.Y)) continue;
                bones.Add(new(X(pa.X), Y(pa.Y), X(pb.X), Y(pb.Y), tone));
            }
            foreach (var pt in keypoints)
                if (pt.Confidence >= minConfidence && double.IsFinite(pt.X + pt.Y))
                    joints.Add(new(X(pt.X), Y(pt.Y), 3.5, tone));
        }

        if (tracked is { Length: 17 }) AddPerson(tracked);
        else if (scene is not null)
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
        else
            foreach (var person in people ?? []) AddPerson(person.Keypoints);

        foreach (var hand in hands ?? [])
        {
            if (hand.Score < minConfidence || hand.Keypoints.Length != 21) continue;
            foreach (var (a, b) in HandBones)
            {
                var pa = hand.Keypoints[a];
                var pb = hand.Keypoints[b];
                if (double.IsFinite(pa.X + pa.Y + pb.X + pb.Y)) bones.Add(new(X(pa.X), Y(pa.Y), X(pb.X), Y(pb.Y)));
            }
            foreach (var pt in hand.Keypoints)
                if (double.IsFinite(pt.X + pt.Y)) joints.Add(new(X(pt.X), Y(pt.Y), 2.0));
            if (hand.Ball is not { Radius: > 0 } ball || !double.IsFinite(ball.CenterX + ball.CenterY + ball.Radius)) continue;
            double cx = X(ball.CenterX), cy = Y(ball.CenterY), radius = ball.Radius * fit.Width;
            const int segments = 12;
            for (int s = 0; s < segments; s++)
            {
                double from = s * 2 * Math.PI / segments, to = (s + 1) * 2 * Math.PI / segments;
                bones.Add(new(cx + Math.Cos(from) * radius, cy + Math.Sin(from) * radius,
                    cx + Math.Cos(to) * radius, cy + Math.Sin(to) * radius));
            }
        }
    }
}
