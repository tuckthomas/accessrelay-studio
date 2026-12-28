namespace AccessRelayStudio.Core;

/// <summary>A round trip and how it was measured. Only the same kind of measurement can be compared.</summary>
public sealed record StreamPing(string Source, double Ms)
{
    internal void Validate()
    {
        if (string.IsNullOrEmpty(Source) || Source.Length > 128 || Source.Any(char.IsControl) || !double.IsFinite(Ms) || Ms is < 0 or > 2000)
            throw new InvalidDataException("The saved stream ping is invalid.");
    }
}

/// <summary>
/// Tells a lasting ping change from a spike. A round trip covers both the video coming in and the
/// input going out, so once a new level settles the next action moves by the whole difference.
/// </summary>
internal sealed class PingTracker(long frequency)
{
    // About one sample a second. Five of the last six must agree.
    private const int Recent = 6, Agreeing = 5, Long = 20;
    private const double SmallestChangeMs = 3, LargestShiftMs = 100;
    private readonly List<double> _samples = [];
    private string? _source;
    private double? _level;
    private double _margin;
    private long _last;

    internal StreamPing? Settled => _level is double ms ? new(_source!, ms) : null;

    private static double Tolerance(double ms) => Math.Max(4, .15 * ms);

    internal void Observe(DirectStreamMetrics sample)
    {
        long now = sample.CaptureTimestamp;
        if (sample.RttMs is not double ms || !double.IsFinite(ms) || ms is < 0 or > 2000 || string.IsNullOrEmpty(sample.RttSource) ||
            now <= _last || _last > 0 && now - _last < frequency / 2) return;
        // A reconnection or another way of measuring starts over.
        if (_source != sample.RttSource || now - _last > frequency * 10)
        {
            _source = sample.RttSource;
            _samples.Clear();
            _level = null;
        }
        _last = now;
        if (_samples.Count == Long) _samples.RemoveAt(0);
        _samples.Add(ms);

        var recent = _samples.TakeLast(Recent).Order().ToArray();
        int best = -1;
        for (int i = 0; i + Agreeing <= recent.Length; i++)
            if (best < 0 || recent[i + Agreeing - 1] - recent[i] < recent[best + Agreeing - 1] - recent[best]) best = i;
        if (best >= 0 && recent[best + Agreeing - 1] - recent[best] is var spread && spread <= Tolerance(recent[best + Agreeing / 2]))
            Accept(recent[best + Agreeing / 2], spread);
        else if (_samples.Count == Long)
        {
            // A connection that varies too much to agree still has a middle.
            var all = _samples.Order().ToArray();
            Accept(all[Long / 2], all[Long * 3 / 4] - all[Long / 4]);
        }
    }

    private void Accept(double level, double spread)
    {
        _margin = Math.Max(SmallestChangeMs, spread);
        if (_level is double current && Math.Abs(level - current) < _margin) return;
        _level = level;
        // Older samples describe the previous level.
        _samples.RemoveRange(0, Math.Max(0, _samples.Count - Agreeing));
    }

    // The latest sample disagrees with the settled level, or a new session has not reached one yet.
    internal bool Changing(StreamPing? usual)
    {
        if (_samples.Count == 0 || (_level ?? (usual?.Source == _source ? usual?.Ms : null)) is not double expected) return false;
        return Math.Abs(_samples[^1] - expected) > (_level is null ? Tolerance(expected) : _margin);
    }

    // Exactly zero at the usual ping, so ordinary variation never moves a release.
    internal double ShiftFrom(StreamPing? usual) =>
        _level is double level && usual?.Source == _source && Math.Abs(level - usual!.Ms) >= SmallestChangeMs
            ? Math.Clamp(level - usual.Ms, -LargestShiftMs, LargestShiftMs) : 0;
}
