namespace AccessRelayStudio.Core;

// Compare the same measured stages within one capture session. Positive
// deltas mean less time remains to send the next controller action.
internal sealed class StreamDelayTracker(long frequency)
{
    private sealed class Stage
    {
        private readonly double[] _window = new double[3];
        private int _count;
        private double? _reference;
        internal double Offset { get; private set; }
        internal bool Changing { get; private set; }
        internal bool Ready => _reference.HasValue;

        internal void Break() { _count = 0; Changing = false; }

        internal void Observe(double ms)
        {
            _window[_count++ % 3] = ms;
            if (_count < 3) return;
            double low = Math.Min(_window[0], Math.Min(_window[1], _window[2]));
            double high = Math.Max(_window[0], Math.Max(_window[1], _window[2]));
            double median = Math.Clamp(_window[0], Math.Min(_window[1], _window[2]), Math.Max(_window[1], _window[2]));
            if (_reference is null)
            {
                if (high - low <= 2) _reference = median;
                return;
            }
            // Require all three independent intervals to agree on direction.
            // A single delayed frame, a ping spike or a new output never tunes a shot.
            double current = _reference.Value + Offset;
            double next = low - current >= 1 || high - current <= -1
                ? Math.Clamp(Offset + Math.Clamp(median - current, -1, 1), -8, 8) : Offset;
            Changing = next != Offset;
            Offset = next;
        }
    }

    private readonly Stage _video = new(), _decoder = new(), _input = new();
    private long _last, _lastVideo, _lastDecode, _lastInput;

    internal void Observe(DirectStreamMetrics sample, double recovery)
    {
        long now = sample.CaptureTimestamp;
        if (now <= _last || now - _last < frequency / 2 && _last > 0) return;
        bool gap = _last > 0 && now - _last > frequency * 3;
        _last = now;
        if (gap) { _video.Break(); _decoder.Break(); _input.Break(); }
        if (sample.MaxDecodeGapMs >= VideoFrameGap.ThresholdMs || sample.RecoveryRequests > 0 ||
            sample.RecentLost > sample.RecentRepaired.GetValueOrDefault() || sample.Path is not { } path || sample.Fps is not (>= 50 and <= 70)
            || sample.PacketLossPercent is not 0 || sample.JitterMs is not (>= 0 and <= 4))
        {
            _video.Break(); _decoder.Break(); _input.Break();
            return;
        }
        // Add back the saving already applied by the arbiter. Otherwise a
        // decoder returning to buffered mode would get compensated twice.
        if (path.Frames >= 30 && path.DecodeMs is >= 0 and <= 40)
        {
            // Keep an independent decoder-only fallback. A missing first
            // marker must not disable transport measurements for the session.
            _decoder.Observe(path.DecodeMs.Value + recovery);
            _lastDecode = now;
            if (path.MarkerToDecodeMs is >= 0 and <= 100)
            {
                _video.Observe(path.MarkerToDecodeMs.Value + recovery);
                _lastVideo = now;
            }
            else _video.Break();
        }
        else { _video.Break(); _decoder.Break(); }
        if (path.QueueSamples >= 12 && path.InputDrainMs is >= 0 and <= 20)
        {
            _input.Observe(path.InputDrainMs.Value);
            _lastInput = now;
        }
        else _input.Break();
    }

    internal (double Offset, bool Changing) At(long now)
    {
        bool Fresh(long at) => at > 0 && now >= at && now - at <= frequency * 3;
        var video = _video.Ready && Fresh(_lastVideo) ? _video : Fresh(_lastDecode) ? _decoder : null;
        bool input = Fresh(_lastInput);
        return (Math.Clamp((video?.Offset ?? 0) + (input ? _input.Offset : 0), -8, 8),
            video?.Changing == true || input && _input.Changing);
    }
}
