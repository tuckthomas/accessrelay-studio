namespace AccessRelayStudio.Core;

internal sealed record StrokeCaptureStatus(
    bool Active,
    string Phase,
    int CountdownSeconds,
    string ProfileId,
    int Count,
    int TotalKept,
    int TargetCount,
    int DiscardedCount,
    bool Completed,
    string LastOutcome,
    string LastGrade,
    double LastDurationMs,
    double LastHoldMs,
    string Message,
    VisionStrokeTemplate[] Templates);

/// <summary>Zero-allocation poll observer that captures physical down-to-up stick sweeps into normalized templates.</summary>
internal sealed class VisionStrokeCapture
{
    private const int MaxTemplates = 32;
    private const int NormalizedPoints = 24;
    private const short DownThreshold = -22000;
    private const short AbortDownThreshold = -26000;
    private const short UpThreshold = 26000;
    private const short ReleaseThreshold = 20000;

    private enum CapturePhase { Idle, Countdown, Listening, HoldingDown, SweepingUp, HoldingUp, AwaitingFeedback, Completed }

    private readonly long _frequency;
    private readonly (long Tick, short X, short Y)[] _buffer = new (long, short, short)[512];
    private readonly List<VisionStrokeTemplate> _templates = new(MaxTemplates);
    private CapturePhase _phase;
    private bool _active, _requireFeedback, _completed;
    private int _count, _targetCount = 15, _existingCount, _discardedCount, _countdownSeconds;
    private long _lastDownTick, _sweepStartTick, _upTick, _countdownEndTicks, _pendingSeq;
    private short _lastDownX, _lastDownY;
    private bool _rosePastLow;
    private double _lastDurationMs, _lastHoldMs;
    private string _profileId = "", _lastOutcome = "", _lastGrade = "";
    private string _message = "Press Record, then flick the right stick down and smoothly up.";
    private (long Id, VisionStrokeTemplate Template, long CompletedAt)? _pending;

    public VisionStrokeCapture(long timestampFrequency)
    {
        if (timestampFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        _frequency = timestampFrequency;
    }

    public bool Active => _active;

    public void Start(long now, bool requireFeedback = false, int targetCount = 15, int existingCount = 0,
        int countdownSeconds = 0, string profileId = "")
    {
        string nextProfile = (profileId ?? "").Trim();
        if (nextProfile.Length > 0 && nextProfile != _profileId)
        {
            _templates.Clear();
            _lastDurationMs = _lastHoldMs = 0;
        }
        _profileId = nextProfile;
        _requireFeedback = requireFeedback;
        _existingCount = Math.Clamp(existingCount, 0, MaxTemplates);
        _targetCount = Math.Clamp(targetCount, 1, MaxTemplates);
        if (_existingCount + _templates.Count >= _targetCount)
            _targetCount = Math.Min(MaxTemplates, _existingCount + _templates.Count + 1);
        _discardedCount = 0;
        _completed = false;
        _pending = null;
        _lastOutcome = "";
        _lastGrade = "";
        _active = true;
        ResetSweep();
        if (_templates.Count >= MaxTemplates)
        {
            _active = false;
            _completed = true;
            _phase = CapturePhase.Completed;
            _message = $"Maximum of {MaxTemplates} captured flicks reached.";
            return;
        }
        if (countdownSeconds > 0)
        {
            _countdownSeconds = Math.Clamp(countdownSeconds, 1, 10);
            _countdownEndTicks = now + _countdownSeconds * _frequency;
            _phase = CapturePhase.Countdown;
            _message = $"Starting in {_countdownSeconds}...";
        }
        else
        {
            _countdownSeconds = 0;
            _countdownEndTicks = 0;
            _phase = CapturePhase.Listening;
            _message = "Go! Pull the right stick down and flick smoothly up.";
        }
    }

    public void Stop()
    {
        _active = false;
        _pending = null;
        _countdownSeconds = 0;
        _countdownEndTicks = 0;
        ResetSweep();
        _phase = _completed ? CapturePhase.Completed : CapturePhase.Idle;
        int total = _existingCount + _templates.Count;
        _message = total == 0
            ? "Recording stopped. No flicks captured yet."
            : $"Recording stopped with {total} captured {(total == 1 ? "flick" : "flicks")}.";
    }

    public void Clear()
    {
        _templates.Clear();
        _existingCount = 0;
        _discardedCount = 0;
        _completed = false;
        _pending = null;
        _lastOutcome = "";
        _lastGrade = "";
        _lastDurationMs = _lastHoldMs = 0;
        ResetSweep();
        _phase = _active ? CapturePhase.Listening : CapturePhase.Idle;
        _message = _active
            ? "Cleared. Pull the right stick down, then flick smoothly up."
            : "Cleared captured flicks.";
    }

    public void Tick(long now)
    {
        if (!_active || _phase != CapturePhase.Countdown) return;
        double remainingMs = Milliseconds(_countdownEndTicks - now);
        int seconds = remainingMs <= 0 ? 0 : Math.Max(1, (int)Math.Ceiling(remainingMs / 1000.0));
        if (seconds <= 0)
        {
            _countdownSeconds = 0;
            _countdownEndTicks = 0;
            _phase = CapturePhase.Listening;
            _message = "Go! Pull the right stick down and flick smoothly up.";
        }
        else if (seconds != _countdownSeconds)
        {
            _countdownSeconds = seconds;
            _message = $"Starting in {_countdownSeconds}...";
        }
    }

    public void Observe(ControllerState physical, long now)
    {
        Tick(now);
        if (!_active || _templates.Count >= MaxTemplates) return;
        if (_phase == CapturePhase.Countdown || _phase == CapturePhase.Completed) return;
        short x = physical.RightX, y = physical.RightY;
        switch (_phase)
        {
            case CapturePhase.AwaitingFeedback:
                if (y <= DownThreshold)
                {
                    _pending = null;
                    _discardedCount++;
                    _lastOutcome = "discarded";
                    _lastGrade = "Next attempt started";
                    _phase = CapturePhase.HoldingDown;
                    _lastDownTick = now;
                    _lastDownX = x;
                    _lastDownY = y;
                    _message = "Discarded · Next attempt started.";
                }
                break;

            case CapturePhase.Idle:
            case CapturePhase.Listening:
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
                    _phase = CapturePhase.Listening;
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
                    bool waiting = FinalizeFlick(holdMs, now);
                    ResetSweep();
                    if (!waiting && _active) _phase = CapturePhase.Listening;
                }
                break;
        }
    }

    public (long Id, long CompletedAt)? PendingStroke(long now)
    {
        Tick(now);
        return _active && _pending is { } p ? (p.Id, p.CompletedAt) : null;
    }

    public StrokeCaptureStatus? ResolvePending(long id, bool accepted, string label, long now)
    {
        Tick(now);
        if (_pending is not { } p || p.Id != id) return null;
        _pending = null;
        if (accepted)
        {
            _templates.Add(p.Template);
            _lastDurationMs = p.Template.DurationMs;
            _lastHoldMs = p.Template.EndHoldMs;
            _lastGrade = label;
            int total = _existingCount + _templates.Count;
            if (total >= _targetCount || _templates.Count >= MaxTemplates)
            {
                _completed = true;
                _active = false;
                _phase = CapturePhase.Completed;
                _lastOutcome = "completed";
                _message = $"Capture complete! {total} / {_targetCount} verified flicks ready.";
            }
            else
            {
                _phase = CapturePhase.Listening;
                _lastOutcome = "kept";
                _message = $"Kept {total} / {_targetCount} · {label} ({p.Template.DurationMs:F0} ms).";
            }
        }
        else
        {
            _discardedCount++;
            _lastGrade = label;
            _lastOutcome = "discarded";
            _phase = _active ? CapturePhase.Listening : CapturePhase.Idle;
            _message = $"Discarded · {label}.";
        }
        return Status(now);
    }

    public StrokeCaptureStatus Status(long now)
    {
        Tick(now);
        return new(
            _active,
            _phase.ToString(),
            _countdownSeconds,
            _profileId,
            _templates.Count,
            _existingCount + _templates.Count,
            _targetCount,
            _discardedCount,
            _completed,
            _lastOutcome,
            _lastGrade,
            Math.Round(_lastDurationMs, 1),
            Math.Round(_lastHoldMs, 1),
            _message,
            [.. _templates]);
    }

    public object Snapshot(long now = 0)
    {
        var s = Status(now);
        return new
        {
            active = s.Active,
            phase = s.Phase,
            countdownSeconds = s.CountdownSeconds,
            profileId = s.ProfileId,
            count = s.Count,
            totalKept = s.TotalKept,
            targetCount = s.TargetCount,
            discardedCount = s.DiscardedCount,
            completed = s.Completed,
            lastOutcome = s.LastOutcome,
            lastGrade = s.LastGrade,
            maxCount = MaxTemplates,
            lastDurationMs = s.LastDurationMs,
            lastHoldMs = s.LastHoldMs,
            message = s.Message,
            templates = s.Templates.Select(t => new
            {
                id = t.Id,
                durationMs = t.DurationMs,
                endHoldMs = t.EndHoldMs,
                samples = t.Samples.Select(pt => new { t = pt.T, x = pt.X, y = pt.Y }).ToArray(),
            }).ToArray(),
        };
    }

    private void ResetSweep()
    {
        _count = 0;
        _rosePastLow = false;
        _lastDownTick = _sweepStartTick = _upTick = 0;
    }

    private bool FinalizeFlick(double holdMs, long now)
    {
        double durationMs = Milliseconds(_upTick - _sweepStartTick);
        if (_count < 4 || durationMs is < 15 or > 350)
        {
            _message = "Flick smoothly from full down to full up.";
            return false;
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
            return false;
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
            return false;
        }
        if (_requireFeedback)
        {
            _pending = (++_pendingSeq, template, now);
            _phase = CapturePhase.AwaitingFeedback;
            _message = $"Flick detected ({roundedDuration:F0} ms) — reading feedback...";
            return true;
        }
        _templates.Add(template);
        _lastDurationMs = roundedDuration;
        _lastHoldMs = roundedHold;
        _lastOutcome = "kept";
        _message = _templates.Count >= MaxTemplates
            ? $"Captured flick #{_templates.Count} ({roundedDuration:F0} ms sweep, {roundedHold:F0} ms hold). Limit reached."
            : $"Captured flick #{_templates.Count} ({roundedDuration:F0} ms sweep, {roundedHold:F0} ms hold).";
        return false;
    }

    private double Milliseconds(long ticks) => ticks * 1000.0 / _frequency;
}
