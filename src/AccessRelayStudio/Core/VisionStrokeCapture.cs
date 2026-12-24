namespace AccessRelayStudio.Core;

/// <summary>Zero-allocation poll observer that captures physical down-to-up stick sweeps into normalized templates.</summary>
internal sealed class VisionStrokeCapture
{
    private const int MaxTemplates = 32;
    private const int NormalizedPoints = 24;
    private const short DownThreshold = -22000;
    private const short AbortDownThreshold = -26000;
    private const short UpThreshold = 26000;
    private const short ReleaseThreshold = 20000;

    private enum CapturePhase { Idle, HoldingDown, SweepingUp, HoldingUp }

    private readonly long _frequency;
    private readonly (long Tick, short X, short Y)[] _buffer = new (long, short, short)[512];
    private readonly List<VisionStrokeTemplate> _templates = new(MaxTemplates);
    private CapturePhase _phase;
    private bool _active;
    private int _count;
    private long _lastDownTick, _sweepStartTick, _upTick;
    private short _lastDownX, _lastDownY;
    private bool _rosePastLow;
    private double _lastDurationMs, _lastHoldMs;
    private string _message = "Press Record, then flick the right stick down and smoothly up.";

    public VisionStrokeCapture(long timestampFrequency)
    {
        if (timestampFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        _frequency = timestampFrequency;
    }

    public bool Active => _active;

    public void Start(long now)
    {
        _active = true;
        ResetSweep();
        _message = _templates.Count >= MaxTemplates
            ? $"Maximum of {MaxTemplates} captured flicks reached."
            : "Pull the right stick down, then flick smoothly up. Hold briefly at the top and release.";
    }

    public void Stop()
    {
        _active = false;
        ResetSweep();
        _message = _templates.Count == 0
            ? "Recording stopped. No flicks captured yet."
            : $"Recording stopped with {_templates.Count} captured {(_templates.Count == 1 ? "flick" : "flicks")}.";
    }

    public void Clear()
    {
        _templates.Clear();
        _lastDurationMs = _lastHoldMs = 0;
        ResetSweep();
        _message = _active
            ? "Cleared. Pull the right stick down, then flick smoothly up."
            : "Cleared captured flicks.";
    }

    public void Observe(ControllerState physical, long now)
    {
        if (!_active || _templates.Count >= MaxTemplates) return;
        short x = physical.RightX, y = physical.RightY;
        switch (_phase)
        {
            case CapturePhase.Idle:
                if (y <= DownThreshold)
                {
                    _phase = CapturePhase.HoldingDown;
                    _lastDownTick = now;
                    _lastDownX = x;
                    _lastDownY = y;
                }
                break;

            case CapturePhase.HoldingDown:
                if (y <= DownThreshold)
                {
                    _lastDownTick = now;
                    _lastDownX = x;
                    _lastDownY = y;
                }
                else
                {
                    _phase = CapturePhase.SweepingUp;
                    _sweepStartTick = _lastDownTick;
                    _rosePastLow = y > -10000;
                    _buffer[0] = (_lastDownTick, _lastDownX, _lastDownY);
                    _buffer[1] = (now, x, y);
                    _count = 2;
                    if (y >= UpThreshold)
                    {
                        _upTick = now;
                        _phase = CapturePhase.HoldingUp;
                    }
                }
                break;

            case CapturePhase.SweepingUp:
                if (y > -10000) _rosePastLow = true;
                double elapsedMs = Milliseconds(now - _sweepStartTick);
                if ((_rosePastLow && y <= AbortDownThreshold) || elapsedMs > 400 || _count >= _buffer.Length)
                {
                    ResetSweep();
                    _message = "Flick smoothly from full down to full up.";
                    break;
                }
                _buffer[_count++] = (now, x, y);
                if (y >= UpThreshold)
                {
                    _upTick = now;
                    _phase = CapturePhase.HoldingUp;
                }
                break;

            case CapturePhase.HoldingUp:
                double holdMs = Milliseconds(now - _upTick);
                if (y < ReleaseThreshold || holdMs >= 300)
                {
                    FinalizeFlick(holdMs);
                    ResetSweep();
                }
                break;
        }
    }

    public object Snapshot() => new
    {
        active = _active,
        phase = _phase.ToString(),
        count = _templates.Count,
        maxCount = MaxTemplates,
        lastDurationMs = Math.Round(_lastDurationMs, 1),
        lastHoldMs = Math.Round(_lastHoldMs, 1),
        message = _message,
        templates = _templates.Select(t => new
        {
            id = t.Id,
            durationMs = t.DurationMs,
            endHoldMs = t.EndHoldMs,
            samples = t.Samples.Select(s => new { t = s.T, x = s.X, y = s.Y }).ToArray(),
        }).ToArray(),
    };

    private void ResetSweep()
    {
        _phase = CapturePhase.Idle;
        _count = 0;
        _rosePastLow = false;
        _lastDownTick = _sweepStartTick = _upTick = 0;
    }

    private void FinalizeFlick(double holdMs)
    {
        double durationMs = Milliseconds(_upTick - _sweepStartTick);
        if (_count < 4 || durationMs is < 15 or > 350)
        {
            _message = "Flick smoothly from full down to full up.";
            return;
        }
        var samples = new VisionStrokeSample[NormalizedPoints];
        long startTick = _buffer[0].Tick;
        double spanTicks = Math.Max(1.0, (double)(_upTick - startTick));
        int cursor = 0;
        for (int i = 0; i < NormalizedPoints; i++)
        {
            double targetT = i / (double)(NormalizedPoints - 1);
            while (cursor + 1 < _count - 1 && (_buffer[cursor + 1].Tick - startTick) / spanTicks < targetT)
                cursor++;
            var a = _buffer[cursor];
            var b = _buffer[Math.Min(_count - 1, cursor + 1)];
            double ta = Math.Clamp((a.Tick - startTick) / spanTicks, 0, 1);
            double tb = Math.Clamp((b.Tick - startTick) / spanTicks, 0, 1);
            double f = tb - ta > 1e-9 ? Math.Clamp((targetT - ta) / (tb - ta), 0, 1) : 0;
            double x = Math.Clamp((a.X + (b.X - a.X) * f) / 32767.0, -1, 1);
            double y = Math.Clamp(((a.Y + (b.Y - a.Y) * f) + 32768.0) / 65535.0, 0, 1);
            samples[i] = new(i == 0 ? 0 : i == NormalizedPoints - 1 ? 1 : Math.Round(targetT, 4), Math.Round(x, 4), Math.Round(y, 4));
        }
        if (samples[0].Y > 0.25 || samples[^1].Y < 0.85)
        {
            _message = "Flick smoothly from full down to full up.";
            return;
        }
        double roundedDuration = Math.Round(durationMs, 1);
        double roundedHold = Math.Round(Math.Clamp(holdMs, 0, 300), 1);
        var template = new VisionStrokeTemplate(Guid.NewGuid().ToString("N")[..12], roundedDuration, roundedHold, samples);
        try
        {
            template.Validate();
        }
        catch (InvalidDataException)
        {
            _message = "Flick smoothly from full down to full up.";
            return;
        }
        _templates.Add(template);
        _lastDurationMs = roundedDuration;
        _lastHoldMs = roundedHold;
        _message = _templates.Count >= MaxTemplates
            ? $"Captured flick #{_templates.Count} ({roundedDuration:F0} ms sweep, {roundedHold:F0} ms hold). Limit reached."
            : $"Captured flick #{_templates.Count} ({roundedDuration:F0} ms sweep, {roundedHold:F0} ms hold).";
    }

    private double Milliseconds(long ticks) => ticks * 1000.0 / _frequency;
}
