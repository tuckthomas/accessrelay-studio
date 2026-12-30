using System.Diagnostics;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.RemotePlay;

/// <summary>One player connection. Only sanitized metadata crosses the worker queue.</summary>
internal sealed class XboxStreamHistory(IHistoryWriter writer, Func<bool> allowed, string? previous)
{
    private readonly string _connectionId = Guid.NewGuid().ToString("D");
    private static readonly byte[] Placeholder = "{}"u8.ToArray();
    private int _ordinal = -1, _interval;
    private bool _started;
    private long? _dropped, _lost;
    private ulong? _renderDropped;
    private long _lastStall, _lastRecovery;
    private ControllerHandoffStats? _controller;

    internal string? ConnectionId => Volatile.Read(ref _started) && allowed() ? _connectionId : null;

    internal void Start(XboxVideoPreferences video)
    {
        if (!allowed()) return;
        long ticks = Stopwatch.GetTimestamp();
        var settings = new
        {
            resolution = video.Resolution.ToString(), frameRate = video.FrameRate.ToString(),
            decoder = video.Decoder.ToString(), streamBufferMs = (int)video.StreamBuffer,
            audioBuffer = video.AudioBuffer.ToString()
        };
        Volatile.Write(ref _started, Send("connecting", null, null, null, null, ticks, settings) == HistoryOffer.Queued);
    }

    internal void Event(string kind, string? outcome = null, int? retries = null, long? began = null, string? reason = null)
    {
        if (ConnectionId == null) return;
        var now = Stopwatch.GetTimestamp();
        Send(kind, outcome, retries, began.HasValue ? Stopwatch.GetElapsedTime(began.Value, now).TotalMilliseconds : null, reason, now);
    }

    internal static string Reason(Exception e) => e switch
    {
        HttpRequestException { StatusCode: { } status } => ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture),
        TimeoutException or OperationCanceledException => "timeout",
        HttpRequestException or IOException => "transport",
        _ => "sessionCheck"
    };

    private HistoryOffer Send(string kind, string? outcome, int? retries, double? duration, string? reason, long ticks, object? settings = null)
    {
        var utc = DateTimeOffset.UtcNow;
        int ordinal = Interlocked.Increment(ref _ordinal);
        return writer.Offer(new HistoryEvent($"stream/{_connectionId}/event/{ordinal}", "StreamEvents", null, HistoryLane.Keep,
            1, utc, ticks, null, null, Placeholder)
        {
            DeferredPayload = new
            {
                connectionId = _connectionId, ordinal, timestampUtc = utc, ticks, kind, outcome,
                retryCount = retries, durationMs = duration, reasonCode = reason, videoSettings = settings,
                previousConnectionId = settings == null ? null : previous,
                scheduledIntervals = kind == "ended" ? (int?)_interval : null
            }
        });
    }

    // A decoder gap is evidence of a pause in pictures, not evidence of the cause.
    internal void ObserveGaps(XboxTransportStats stats)
    {
        if (ConnectionId == null) return;
        foreach (var gap in stats.Gaps) Observe(gap);
        if (stats.VideoGap is { } current) Observe(current);
    }

    private void Observe(VideoFrameGap gap)
    {
        if (gap.StartedTimestamp > _lastStall)
        {
            _lastStall = gap.StartedTimestamp;
            Event("stall", reason: "videoGap");
        }
        if (gap.RecoveredTimestamp is { } end && end > _lastRecovery)
        {
            _lastRecovery = end;
            Send("recovered", "ok", null, Stopwatch.GetElapsedTime(gap.StartedTimestamp, end).TotalMilliseconds,
                "videoGap", end);
        }
    }

    internal void Sample(XboxStreamInterval value, XboxTransportStats stats, long ticks, bool reset, bool partial = false)
    {
        if (ConnectionId == null) return;
        var utc = DateTimeOffset.UtcNow;
        int interval = _interval++;
        var controls = stats.ControllerWrites;
        bool restarted = stats.FramesDropped < _dropped || stats.RenderDroppedFrames < _renderDropped ||
            stats.PacketsLost < _lost || controls?.Accepted < _controller?.Accepted || controls?.Rejected < _controller?.Rejected;
        long? drops = stats.FramesDropped - _dropped;
        long? losses = stats.PacketsLost - _lost;
        ulong? renderDrops = stats.RenderDroppedFrames < _renderDropped ? null : stats.RenderDroppedFrames - _renderDropped;
        long? accepted = controls?.Accepted - _controller?.Accepted, rejected = controls?.Rejected - _controller?.Rejected;
        _controller = controls;
        _dropped = stats.FramesDropped;
        _lost = stats.PacketsLost;
        _renderDropped = stats.RenderDroppedFrames;
        double? age = stats.Timestamp > 0 && stats.Timestamp <= ticks ? Stopwatch.GetElapsedTime(stats.Timestamp, ticks).TotalMilliseconds : null;
        var quality = reset || restarted ? "counterReset" : interval == 0 ? "warmUp" : partial ? "partial" : "ok";
        writer.Offer(new HistoryEvent($"stream/{_connectionId}/interval/{interval}", "StreamMetrics", null, HistoryLane.Sample,
            1, utc, ticks, null, null, Placeholder)
        {
            DeferredPayload = new
            {
                connectionId = _connectionId, interval, endTicks = ticks, endedUtc = utc, quality,
                value.Seconds, value.Fps, value.LongestGapMs, value.RttMs, rttSource = value.RttMs.HasValue ? stats.RttSource : null,
                value.JitterMs, stats.JitterBufferMs, value.DecodeMs,
                packets = reset ? null : value.Packets, lost = reset || losses < 0 ? null : value.Lost ?? losses,
                late = reset ? null : value.Late, repaired = reset ? null : value.Repaired, value.DisplayOverruns,
                droppedFrames = drops < 0 ? null : drops, playerDrops = renderDrops, measurementAgeMs = age,
                stale = age == null || age > 3000, controllerAccepted = accepted < 0 ? null : accepted,
                controllerRejected = rejected < 0 ? null : rejected,
                handoffSamples = controls?.Samples,
                handoffP95Ms = controls is { Samples: > 0 } ? (double?)controls.P95Ms : null,
                handoffP99Ms = controls?.P99Ms
            }
        });
    }
}
