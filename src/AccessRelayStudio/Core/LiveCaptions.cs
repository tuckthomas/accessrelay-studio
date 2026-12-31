namespace AccessRelayStudio.Core;

// Contract 39. Keep PCM and embeddings on the host side of the caption boundary.
public sealed record LiveCaption(long Id, long StartCaptureTicks, long EndCaptureTicks, string Speaker,
    string Text, bool Final, float? Confidence, double InferenceMs, DateTimeOffset At, long UpdatedTicks)
{
    public string Formatted => $"[{Speaker}]: {Text}";
}

public interface ILiveCaptionPipeline
{
    bool Enabled { get; }
    event Action<LiveCaption>? CaptionChanged;
    void SetEnabled(bool enabled);
    void Clear();
}

public interface ICaptionOverlay
{
    void Present(IReadOnlyList<LiveCaption> visible, VisionCrop? preview);
}

internal sealed record CaptionSettings
{
    public bool Loopback { get; init; }
    public string SpeechModel { get; init; } = "";
    public string Language { get; init; } = "auto";
    public bool Recognition { get; init; } = true;
    public string SpeakerModel { get; init; } = "";
    public string Visual { get; init; } = "game";
    public VisionCrop Region { get; init; } = new(0, .62, .34, .34);
    public string Self { get; init; } = "suppress";
    public int Lead { get; init; } = 250;
    public int Lag { get; init; } = 250;
    public int Hold { get; init; } = 650;
    public int Threshold { get; init; } = 68;
    public int Margin { get; init; } = 10;
    public bool Announce { get; init; }
    public bool RequireIndicator { get; init; }
    public string Font { get; init; } = "Segoe UI";
    public int Size { get; init; } = 24;
    public bool Bold { get; init; } = true;
    public bool Outline { get; init; }
    public bool Accents { get; init; }
    public string Ink { get; init; } = "White";
    public string Background { get; init; } = "Black";
    public int TextOpacity { get; init; } = 100;
    public int Opacity { get; init; } = 85;
    public int Lines { get; init; } = 3;
    public int Fade { get; init; } = 6;
    public string Position { get; init; } = "bottom";
    public int X { get; init; } = 50;
    public int Y { get; init; } = 80;

    internal CaptionSettings Checked()
    {
        Region.Validate();
        if (Visual is not ("off" or "game" or "party" or "custom") || (RequireIndicator && Visual == "off")
            || Self is not ("suppress" or "you" or "ignore") || Position is not ("bottom" or "top" or "custom")
            || Language is not { Length: > 0 and <= 16 } || Language.Any(c => !char.IsAsciiLetter(c) && c != '-')
            || SpeechModel is not { Length: <= 256 } || SpeakerModel is not { Length: <= 256 }
            || Font is not ("Segoe UI" or "Arial" or "Verdana" or "Consolas")
            || Ink is not ("White" or "Yellow" or "Black" or "Cyan") || Background is not ("Black" or "Navy" or "White")
            || Ink == Background || Threshold is < 30 or > 95 || Margin is < 0 or > 40
            || Lead is < 0 or > 1000 || Lag is < 0 or > 1000 || Hold is < 0 or > 2000
            || Size is < 14 or > 56 || TextOpacity is < 30 or > 100 || Opacity is < 0 or > 100 || Lines is < 2 or > 4
            || Fade is < 2 or > 30 || X is < 0 or > 100 || Y is < 0 or > 100)
            throw new InvalidDataException("Choose valid caption settings and contrasting colors.");
        return this;
    }
}

internal sealed record CaptionFriend(string Key, string Name, float[] Vector);
internal sealed record CaptionSpeaker(int Id, string Name, bool Hidden, bool Pinned, bool CanPin);

/// <summary>Single writer. Binding identities instead of replacing strings also updates overlapping lines.</summary>
internal sealed class CaptionFusion
{
    private sealed class Voice(int id, string key, string name, bool anonymous)
    {
        internal readonly int Id = id;
        internal string Key = key, Name = name;
        internal readonly HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase) { key };
        internal bool Anonymous = anonymous, Hidden, Pinned;
        internal float[] Vector = [];
    }

    private readonly List<Voice> _voices = [];
    private readonly List<(LiveCaption Line, Voice[] Voices)> _history = [];
    private int _next, _anonymous;
    internal CaptionSpeaker[] Speakers => _voices.Select(v => new CaptionSpeaker(v.Id, v.Name, v.Hidden, v.Pinned, v.Vector.Length > 0)).ToArray();
    internal CaptionFriend[] Friends => _voices.Where(v => v.Pinned).Select(v => new CaptionFriend(v.Key, v.Name, v.Vector)).ToArray();
    internal void Reset(IEnumerable<CaptionFriend> friends)
    {
        _history.Clear();
        _voices.Clear();
        _anonymous = 0;
        foreach (var f in friends.Take(128))
            if (f.Vector.Length > 0 && f.Vector.All(float.IsFinite))
                _voices.Add(new(++_next, f.Key, f.Name, false) { Vector = f.Vector, Pinned = true });
    }

    private Voice Find(int id) => _voices.FirstOrDefault(v => v.Id == id) ?? throw new InvalidOperationException("Select a session speaker.");
    internal void Manage(string action, int id, string name = "", int target = 0)
    {
        var v = Find(id);
        switch (action)
        {
            case "rename":
                name = name.Trim();
                if (name.Length is 0 or > 48 || name.Any(c => char.IsControl(c) || c is '[' or ']'))
                    throw new InvalidDataException("Enter a display name of up to 48 characters.");
                v.Name = name;
                break;
            case "hide": v.Hidden = !v.Hidden; break;
            case "pin":
                if (v.Vector.Length == 0) throw new InvalidOperationException("Wait for a clear voice sample.");
                v.Pinned = !v.Pinned;
                break;
            case "merge":
                var other = Find(target);
                if (other == v) throw new InvalidOperationException("Choose another speaker.");
                if (other.Vector.Length == 0) other.Vector = v.Vector;
                if (!v.Anonymous) { other.Keys.UnionWith(v.Keys); other.Anonymous = false; }
                other.Pinned |= v.Pinned;
                Replace(v, other);
                break;
            default: throw new InvalidDataException("Unknown speaker action.");
        }
    }

    private void Replace(Voice from, Voice to)
    {
        foreach (var (_, voices) in _history)
            for (int i = 0; i < voices.Length; i++) if (voices[i] == from) voices[i] = to;
        _voices.Remove(from);
    }

    private static LiveCaption? Resolve(LiveCaption line, Voice[] voices)
    {
        if (voices.Any(v => v.Hidden)) return null;
        return voices.Length == 0 ? line : line with { Speaker = string.Join(" / ", voices.Distinct().Select(v => v.Name)) };
    }

    internal IEnumerable<LiveCaption> Lines() => _history.Select(row => Resolve(row.Line, row.Voices)).OfType<LiveCaption>();
    internal void DiscardPartial(long id) => _history.RemoveAll(row => row.Line.Id == id && !row.Line.Final);

    internal LiveCaption? Accept(LiveCaption line, CaptionSettings s, string[] lit, float[] vector, int voicedMs, double snr, bool self)
    {
        DiscardPartial(line.Id);
        if (self && s.Self == "suppress") return null;
        bool you = self && s.Self == "you";
        if (!you && s.RequireIndicator && lit.Length == 0) return null;
        if (you) lit = [];
        var candidates = new List<Voice>();
        foreach (string name in lit.Distinct(StringComparer.OrdinalIgnoreCase).Take(8))
        {
            var v = _voices.Find(p => !p.Anonymous && p.Keys.Contains(name));
            if (v == null && _voices.Count < 128) _voices.Add(v = new(++_next, name, name, false));
            if (v != null) candidates.Add(v);
        }
        if (!you && s.Recognition && line.Final && voicedMs >= 650 && snr >= 8 && vector.Length > 0
            && vector.All(float.IsFinite) && Dot(vector, vector) is > .95 and < 1.05)
        {
            var pool = candidates.Count > 1 ? candidates : _voices;
            var scores = pool.Where(v => v.Vector.Length == vector.Length)
                .Select(v => (Voice: v, Score: Dot(v.Vector, vector))).OrderByDescending(p => p.Score).Take(2).ToArray();
            Voice? match = scores.Length > 0 && scores[0].Score >= s.Threshold / 100d &&
                (scores.Length == 1 || scores[0].Score - scores[1].Score >= s.Margin / 100d) ? scores[0].Voice : null;
            if (candidates.Count == 1)
            {
                var v = candidates[0];
                if (match is { Anonymous: true } && v.Vector.Length == 0)
                {
                    v.Vector = match.Vector;
                    Replace(match, v);
                }
                if (match == null || match == v || match.Anonymous) Learn(v, vector, s.Threshold / 100d);
            }
            else if (match != null)
            {
                if (candidates.Count == 0 && match.Anonymous) Learn(match, vector, s.Threshold / 100d);
                candidates = [match];
            }
            else if (candidates.Count == 0 && _voices.Count < 128 &&
                (scores.Length == 0 || scores[0].Score < s.Threshold / 100d))
            {
                string label;
                do { label = $"Speaker {++_anonymous}"; } while (_voices.Any(p => p.Name == label));
                var v = new Voice(++_next, Guid.NewGuid().ToString("N"), label, true) { Vector = vector };
                _voices.Add(v);
                candidates.Add(v);
            }
        }
        line = line with { Speaker = you ? "You" : "Speaker" };
        Voice[] assigned = [.. candidates];
        if (assigned.Any(v => v.Hidden)) return null;
        _history.Add((line, assigned));
        if (_history.Count > 500) _history.RemoveAt(0);
        return Resolve(line, assigned);
    }

    private static double Dot(float[] a, float[] b)
    {
        double sum = 0;
        for (int i = 0; i < a.Length; i++) sum += a[i] * b[i];
        return sum;
    }

    private static void Learn(Voice v, float[] vector, double threshold)
    {
        if (v.Vector.Length == 0) { v.Vector = vector; return; }
        if (v.Pinned || v.Vector.Length != vector.Length || Dot(v.Vector, vector) < Math.Max(.60, threshold)) return;
        var next = new float[vector.Length];
        for (int i = 0; i < next.Length; i++) next[i] = .85f * v.Vector[i] + .15f * vector[i];
        float length = (float)Math.Sqrt(Dot(next, next));
        for (int i = 0; i < next.Length; i++) next[i] /= length;
        v.Vector = next;
    }
}
