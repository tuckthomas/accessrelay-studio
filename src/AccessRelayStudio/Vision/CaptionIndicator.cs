using System.Diagnostics;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

internal readonly record struct SpeakerLabelBox(int Left, int Top, int Width, int Height);

/// <summary>Recognize a lit loudspeaker before OCR. A cone alone is an idle icon.
/// The detached, outward-curving wave must be present on its right. Reject slash/X
/// mute glyphs by testing the two ends and the center of the wave independently.</summary>
internal static class CaptionIndicator
{
    private static bool Lit(byte[] pixels, int i)
    {
        int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
        return (Math.Min(r, Math.Min(g, b)) >= 196 && Math.Max(r, Math.Max(g, b)) >= 210)
            || (g >= 172 && g - r >= 42 && g >= b - 45);
    }

    internal static List<SpeakerLabelBox> FindRows(CapturedCropFrame crop, Func<bool> yield)
    {
        List<SpeakerLabelBox> rows = [];
        // Work from the tall vertical edge of the solid cone. Restrict the
        // search to the side of the crop where there is room for a name.
        for (int x = 4; x < crop.Width * .62 && rows.Count < 6; x++)
        {
            if ((x & 31) == 0 && yield()) return [];
            for (int y = 0; y < crop.Height; y++)
            {
                if (!Lit(crop.Pixels, y * crop.Stride + x * 4)) continue;
                int start = y;
                while (++y < crop.Height && Lit(crop.Pixels, y * crop.Stride + x * 4)) { }
                int h = y - start;
                if (h is < 8 or > 88 || x < h * .5 || x + h * 2 >= crop.Width) continue;
                bool duplicate = false;
                foreach (var row in rows)
                    if (start + h / 2 >= row.Top && start + h / 2 < row.Top + row.Height) { duplicate = true; break; }
                if (duplicate) continue;

                bool At(double dx, double dy)
                {
                    int col = x + (int)Math.Round(dx * h), line = start + (int)Math.Round(dy * (h - 1));
                    return col >= 0 && col < crop.Width && line >= 0 && line < crop.Height
                        && Lit(crop.Pixels, line * crop.Stride + col * 4);
                }
                if (At(.08, .5) || !At(-.20, .5) || !At(-.36, .5) ||
                    At(-.36, .1) || At(-.36, .9) || !At(-.12, .5) ||
                    !(At(-.09, .25) && At(-.09, .75))) continue;

                // A slash across the horn and a mute cross both extend through corners.
                int waveEnd = 0;
                for (int dx = Math.Max(2, (int)(h * .12)); dx <= h * .70; dx++)
                {
                    double offset = (double)dx / h;
                    if (!At(offset, .5) || At(offset, .12) || At(offset, .88)) continue;
                    bool upper = false, lower = false;
                    for (int r = 1; r <= Math.Max(1, (int)(h * .16)); r++)
                    {
                        upper |= At((double)(dx - r) / h, .30);
                        lower |= At((double)(dx - r) / h, .70);
                    }
                    if (!upper || !lower) continue;
                    bool crossed = false;
                    for (int r = Math.Max(1, h / 10); r <= h * .30; r++)
                    {
                        double outer = (double)(dx + r) / h;
                        if (At(outer, .30) && At(outer, .70)) { crossed = true; break; }
                    }
                    if (crossed) continue;
                    waveEnd = dx;
                }
                if (waveEnd == 0 || RedSlash(crop, x, start, h)) continue;
                int left = x + waveEnd + Math.Max(2, h / 8);
                int top = Math.Max(0, start - h / 4), bottom = Math.Min(crop.Height, y + h / 4);
                int width = Math.Min(crop.Width - left, h * 17);
                rows.Add(new(left, top, width, bottom - top));
            }
        }
        rows.Sort((a, b) => a.Top.CompareTo(b.Top));
        return rows;
    }

    // Some indicators retain the white sound waves under a colored mute slash.
    private static bool RedSlash(CapturedCropFrame crop, int x, int top, int height)
    {
        int count = 0;
        for (int y = 0; y < height; y++)
        {
            int mid = x + height / 2 - y;
            for (int col = Math.Max(0, mid - height / 6); col <= Math.Min(crop.Width - 1, mid + height / 6); col++)
            {
                int i = (top + y) * crop.Stride + 4 * col;
                if (crop.Pixels[i + 2] > 160 && crop.Pixels[i + 2] - Math.Max(crop.Pixels[i], crop.Pixels[i + 1]) > 80)
                { count++; break; }
            }
        }
        return count * 5 >= height * 3;
    }

    // Isolate one row so simultaneous speakers never become one OCR result.
    internal static byte[] TextPixels(CapturedCropFrame frame, SpeakerLabelBox box, int scale)
    {
        int stride = checked(box.Width * scale * 4);
        byte[] pixels = new byte[checked(stride * box.Height * scale)];
        for (int y = 0; y < box.Height * scale; y++)
        {
            int offset = (box.Top + y / scale) * frame.Stride + box.Left * 4;
            for (int x = 0; x < box.Width * scale; x++)
            {
                int from = offset + x / scale * 4;
                int to = y * stride + x * 4;
                int luminance = (frame.Pixels[from] + 2 * frame.Pixels[from + 1] + frame.Pixels[from + 2]) / 4;
                byte ink = (byte)Math.Clamp((205 - luminance) * 3, 0, 255);
                pixels[to] = pixels[to + 1] = pixels[to + 2] = ink;
                pixels[to + 3] = 255;
            }
        }
        return pixels;
    }
}

internal sealed class CaptionSpeakerTimeline
{
    private readonly List<VisualSpeakerSnapshot> _timeline = new(48);
    private readonly Queue<string[]> _votes = new();
    private readonly object _gate = new();
    private long _last;

    private static string Clean(string raw)
    {
        if (raw.Length > 64 || raw.Any(char.IsControl)) return "";
        string trimmed = string.Join(' ', raw.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return trimmed.Length is >= 1 and <= 32 && trimmed.Any(char.IsLetterOrDigit)
            && trimmed.All(c => char.IsLetterOrDigit(c) || c is ' ' or '_' or '-' or '#' or '.' or '\'') ? trimmed : "";
    }

    private static string Fold(string name) => name.ToUpperInvariant().Replace(" ", "")
        .Replace('0', 'O').Replace('1', 'I').Replace('L', 'I').Replace('5', 'S');

    private static int Distance(string a, string b)
    {
        Span<int> costs = stackalloc int[b.Length + 1];
        for (int i = 0; i < costs.Length; i++) costs[i] = i;
        for (int i = 1; i <= a.Length; i++)
        {
            int prev = costs[0]++;
            for (int j = 1; j <= b.Length; j++)
            {
                int old = costs[j];
                costs[j] = Math.Min(prev + (a[i - 1] == b[j - 1] ? 0 : 1), Math.Min(old, costs[j - 1]) + 1);
                prev = old;
            }
        }
        return costs[^1];
    }

    // Ambiguous nearest matches must never collapse two similarly named teammates.
    private static string? Match(string name, IEnumerable<string> candidates)
    {
        string key = Fold(name);
        int best = key.Length >= 6 ? 1 : 0;
        string? selected = null;
        bool tie = false;
        foreach (var prior in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (name.Equals(prior, StringComparison.OrdinalIgnoreCase)) return prior;
            int distance = Distance(key, Fold(prior));
            if (distance > best) continue;
            if (distance == best && selected != null) { tie = true; continue; }
            (selected, best, tie) = (prior, distance, false);
        }
        return tie ? null : selected;
    }

    internal VisualSpeakerSnapshot? Observe(long ticks, IEnumerable<string> raw, string source, IReadOnlyList<string> roster)
    {
        var known = roster.Take(64).Select(Clean).Where(n => n != "").ToArray();
        lock (_gate)
        {
            if (ticks <= _last) return null;
            if (_last != 0 && Stopwatch.GetElapsedTime(_last, ticks).TotalMilliseconds > 850) _votes.Clear();
            _last = ticks;
            while (_timeline.Count >= 48 || _timeline.Count > 0 && Stopwatch.GetElapsedTime(_timeline[0].CaptureTicks, ticks).TotalSeconds > 10)
                _timeline.RemoveAt(0);

            List<string> names = [];
            foreach (var name in raw.Take(6).Select(Clean).Where(n => n != ""))
            {
                var prior = _votes.SelectMany(v => v).Concat(_timeline.SelectMany(s => s.ActiveSpeakers));
                string canonical = Match(name, known) ?? Match(name, prior.Where(p => !names.Contains(p))) ?? name;
                if (!names.Contains(canonical, StringComparer.OrdinalIgnoreCase)) names.Add(canonical);
            }
            var previous = _votes.LastOrDefault();
            _votes.Enqueue(names.ToArray());
            if (_votes.Count > 3) _votes.Dequeue();
            var active = _votes.SelectMany(row => row).GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() >= 2).ToArray();
            var snapshot = new VisualSpeakerSnapshot(ticks, active.Select(g => g.Key).ToArray(), source,
                active.Length == 0 ? 0 : active.Min(g => g.Count()) / 3.0);
            // Timestamp the confirmed onset at its first reading. Otherwise the
            // voting delay consumes the skew allowance on short callouts.
            if (previous != null && _timeline.Count > 0)
            {
                var before = _timeline[^1];
                var confirmed = snapshot.ActiveSpeakers.Intersect(previous, StringComparer.OrdinalIgnoreCase);
                var corrected = before.ActiveSpeakers.Union(confirmed, StringComparer.OrdinalIgnoreCase).ToArray();
                if (corrected.Length > before.ActiveSpeakers.Length)
                    _timeline[^1] = before with { ActiveSpeakers = corrected, Confidence = 2 / 3d };
            }
            _timeline.Add(snapshot);
            return snapshot;
        }
    }

    internal string[] Speakers(long start, long end, int leadMs, int lagMs, int holdMs)
    {
        if (end < start) return [];
        static long Delta(int ms) => Math.Clamp(ms, 0, 2000) * Stopwatch.Frequency / 1000;
        lock (_gate)
        {
            var candidates = _timeline.Where(s => s.ActiveSpeakers.Length != 0 && s.CaptureTicks <= end + Delta(lagMs)).ToArray();
            // Prefer evidence within the turn. Skew and holdover recover short
            // callouts when the first vote lands late or the badge just faded.
            var hits = candidates.Where(s => s.CaptureTicks >= start && s.CaptureTicks <= end).ToArray();
            if (hits.Length == 0) hits = candidates.Where(s => s.CaptureTicks >= start - Delta(leadMs)).ToArray();
            if (hits.Length == 0) return candidates.LastOrDefault(s => s.CaptureTicks >= start - Delta(holdMs))?.ActiveSpeakers.ToArray() ?? [];
            return hits.SelectMany(s => s.ActiveSpeakers).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _timeline.Clear();
            _votes.Clear();
            _last = 0;
        }
    }
}
