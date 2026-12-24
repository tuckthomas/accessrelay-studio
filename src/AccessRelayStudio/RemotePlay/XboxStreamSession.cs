namespace AccessRelayStudio.RemotePlay;

/// <summary>About ten seconds of playback. A missing value was not measured; it never means zero.</summary>
internal sealed record XboxStreamInterval(double Seconds, double? Fps, double? LongestGapMs, double? RttMs, double? JitterMs,
    double? DecodeMs, long? Packets, long? Lost, long? Late, long? Repaired, long DisplayOverruns);

/// <summary>Tail is the value that 95% of intervals matched or beat.</summary>
internal sealed record XboxMetricSummary(int Intervals, double Median, double Tail, double Worst);

internal sealed record XboxStreamSummary(DateTimeOffset StartedAtUtc, bool Live, double MeasuredSeconds, XboxVideoPreferences Video,
    XboxMetricSummary? Fps, XboxMetricSummary? LongestGapMs, XboxMetricSummary? RttMs, XboxMetricSummary? JitterMs, XboxMetricSummary? DecodeMs,
    long? Packets, long? LostPackets, long? LatePackets, long? RepairedPackets, long DisplayOverruns);

/// <summary>One connection's measurements beside the settings it used, so two sessions can be compared.</summary>
internal sealed class XboxStreamSession(XboxVideoPreferences video, DateTimeOffset started)
{
    private const int Kept = 720; // About two hours. Older intervals make room for current conditions.
    private readonly object _gate = new();
    private readonly Queue<XboxStreamInterval> _intervals = [];
    private bool _warm;

    internal void Add(XboxStreamInterval interval)
    {
        lock (_gate)
        {
            // The first interval includes waiting for the first picture.
            if (!_warm) { _warm = true; return; }
            if (_intervals.Count == Kept) _intervals.Dequeue();
            _intervals.Enqueue(interval);
        }
    }

    internal XboxStreamSummary? Summary(bool live)
    {
        XboxStreamInterval[] all;
        lock (_gate) all = _intervals.ToArray();
        if (all.Length == 0) return null;
        return new(started, live, Math.Round(all.Sum(i => i.Seconds), 1), video,
            Of(all, i => i.Fps, lowIsWorse: true), Of(all, i => i.LongestGapMs), Of(all, i => i.RttMs), Of(all, i => i.JitterMs), Of(all, i => i.DecodeMs),
            Total(all, i => i.Packets), Total(all, i => i.Lost), Total(all, i => i.Late), Total(all, i => i.Repaired), all.Sum(i => i.DisplayOverruns));
    }

    private static long? Total(XboxStreamInterval[] all, Func<XboxStreamInterval, long?> read) =>
        all.Any(i => read(i).HasValue) ? all.Sum(i => read(i) ?? 0) : null;

    private static XboxMetricSummary? Of(XboxStreamInterval[] all, Func<XboxStreamInterval, double?> read, bool lowIsWorse = false)
    {
        double[] values = all.Select(read).OfType<double>().Order().ToArray();
        if (values.Length == 0) return null;
        double middle = (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
        if (lowIsWorse) Array.Reverse(values);
        double At(double share) => values[(int)Math.Ceiling(share * values.Length) - 1];
        return new(values.Length, Math.Round(middle, 2), Math.Round(At(.95), 2), Math.Round(values[^1], 2));
    }
}
