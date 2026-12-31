namespace AccessRelayStudio.Core;

// Observers only enqueue immutable samples. Never wait for video or disk on a controller poll.
internal sealed class VisionDiagnosticEvents
{
    internal event Action<long, VisionTriggerSample>? Pressed;
    internal event Action<VisionActionReceipt>? Attempted;
    internal void Press(long generation, VisionTriggerSample sample) => Pressed?.Invoke(generation, sample);
    // The immediate button path can start on the poll just after the input sample.
    // Attach that timestamp only to the diagnostic copy, preserving the live receipt.
    internal void Attempt(VisionActionReceipt receipt, VisionTriggerSample sample = default) =>
        Attempted?.Invoke(receipt.TriggerSample is null && sample.Timestamp > 0 && sample.Timestamp <= receipt.StartedTimestamp
            ? receipt with { TriggerSample = sample } : receipt);
}

/// <summary>Portable, single-owner controller state machine. The runtime serializes every call.
/// Only a physical press can open a shot, and a completed release stays forced up until physical up.</summary>
internal sealed class ControllerOutputArbiter
{
    private readonly long _frequency;
    private readonly StreamTelemetryWindow _telemetry;
    internal VisionDiagnosticEvents Diagnostics { get; } = new();
    private VisionSettings _settings = VisionSettings.Default;
    private long _generation = 1, _shot, _nextShot, _shotStarted, _lastFrame = -1;
    private long? _deadline;
    private long _lastSampleAt;
    private long _lastCaptureAt;
    private bool _sourceReady, _armed, _held, _needsPhysicalRelease = true, _eligible, _hardwareReady, _trainingRecording;
    private bool _capturePaused, _gapStroke, _usingBackup;
    private ushort _latched;
    private ControllerState _composed;
    private string _message = "Vision is off.";
    private double _confidence, _uncertainty;
    private long _accepted, _rejected, _releases, _missed, _cancelled;
    private long _actualStrokeStart, _actualAnchor;
    private bool _cancelledTriggerHold;
    private VisionControllerAction _action = new();
    private long _holdStarted, _strokeStart, _strokeAnchor, _upStarted, _receiptId;
    private long _downStarted, _returnStarted, _transitionDeadline;
    private bool _strokeStarted, _submittedMotion, _ownsRightStick, _axisLatched, _physicalNeutral, _returnActive;
    private short _rightX, _rightY, _returnFromX, _returnFromY;
    private readonly Func<double>? _unitRandom;
    private readonly byte[] _rngBuffer = new byte[128];
    private int _rngOffset = 128;
    private bool _shotVariationSampled, _shotIsJitterOutlier;
    private double _shotTimingJitterMs, _shotTempoJitterMs, _shotAxisDriftPeak, _shotAxisStartX, _shotAxisEndX, _shotContextLoad;
    private double? _shotBaseStrokeMs;
    private double _shotAxisSkew = 0.5, _shotBezierP1X = 0.42, _shotBezierP2X = 0.22, _shotBezierP1Y, _shotBezierP2Y = 1.0, _shotAnchorTimeFraction;
    private bool _shotUsePerturbedBezier;
    private double _shotEndHoldMs = 48;
    private VisionStrokeTemplate? _shotTemplate;
    private int _lastTemplateIndex = -1;
    private double _tremorStateX, _tremorStateY;
    private long _tremorLastTick;
    private double _shotDownRampMs = VisionControllerAction.DefaultDownRampMs;
    private double _shotReturnDecayMs = VisionControllerAction.DefaultReturnDecayMs;
    private double _nextDownRampMs = VisionControllerAction.DefaultDownRampMs;
    private double _downEntryX;
    private double _sessionDrift;
    private readonly string _runId = Guid.NewGuid().ToString("N");
    internal string RunId => _runId;
    public VisionActionReceipt? LastAction { get; private set; }
    private readonly VisionActionReceipt?[] _recentAttempts = new VisionActionReceipt?[64];
    private VisionActionReceipt? _lastAttempt;
    private VisionSettings? _nextShotSettings;
    private string? _forecastLimit;
    internal void NoteForecastLimit(long generation, long token, string reason)
    {
        if (_shot != 0 && token == _shot && generation == _generation) _forecastLimit ??= reason;
    }
    public VisionActionReceipt? LastAttempt
    {
        get => _lastAttempt;
        private set
        {
            _lastAttempt = value;
            if (value is null) Array.Clear(_recentAttempts);
            else
            {
                _recentAttempts[value.Id % _recentAttempts.Length] = value;
                Diagnostics.Attempt(value, _press);
            }
        }
    }
    internal VisionActionReceipt[] AttemptsAfter(long id)
    {
        if (_lastAttempt is null || _lastAttempt.Id <= id) return [];
        return _recentAttempts.OfType<VisionActionReceipt>().Where(r => r.Id > id).OrderBy(r => r.Id).ToArray();
    }
    public VisionControllerAction Action => _action;
    private VisionTriggerSample _press;
    private readonly VisionMovementSample[] _movement = new VisionMovementSample[1024];
    private int _movementNext, _movementCount;

    // One bounded write per poll. Only a press copies samples out of the ring.
    private void RecordMovement(long tick)
    {
        var sample = new VisionMovementSample(tick, _composed.LeftX, _composed.LeftY, _composed.LeftTrigger, _composed.RightTrigger);
        if (_movementCount > 0)
        {
            int last = (_movementNext + _movement.Length - 1) % _movement.Length;
            if (_movement[last].Timestamp == tick) { _movement[last] = sample; return; }
            if (_movement[last].Timestamp > tick) _movementCount = 0;
        }
        _movement[_movementNext] = sample;
        _movementNext = (_movementNext + 1) % _movement.Length;
        _movementCount = Math.Min(_movementCount + 1, _movement.Length);
    }

    private IReadOnlyList<VisionMovementSample>? MovementAtPress(long tick)
    {
        if (_movementCount == 0) return null;
        long earliest = tick - _frequency / 2;
        int count = _movementCount;
        int first = (_movementNext + _movement.Length - count) % _movement.Length;
        while (count > 1 && _movement[first].Timestamp < earliest)
        {
            first = (first + 1) % _movement.Length;
            count--;
        }
        var history = new VisionMovementSample[count];
        int head = Math.Min(count, _movement.Length - first);
        Array.Copy(_movement, first, history, 0, head);
        if (head < count) Array.Copy(_movement, 0, history, head, count - head);
        return Array.AsReadOnly(history);
    }

    public VisionTriggerSample? TriggerSample => _press.Timestamp > 0 &&
        (_press.Timestamp == _shotStarted || _press.Timestamp == HoldStartedTimestamp) ? _press : null;
    public long HoldStartedTimestamp => _held ? _holdStarted : 0;
    public long StrokeAnchorTimestamp => _strokeStarted ? _strokeAnchor : 0;
    public void ClearActionReceipt() { LastAction = LastAttempt = null; }

    public ControllerOutputArbiter(long timestampFrequency) : this(timestampFrequency, null) { }

    // Diagnostic replays may supply the original per-frame assessment. Sparse
    // clips cannot reproduce a continuous stream's ping and decode history.
    private readonly Func<long, StreamTelemetryAssessment?>? _recordedAssessment;

    internal ControllerOutputArbiter(long timestampFrequency, Func<double>? unitRandom,
        Func<long, StreamTelemetryAssessment?>? recordedAssessment = null)
    {
        _recordedAssessment = recordedAssessment;
        if (timestampFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        _frequency = timestampFrequency;
        _unitRandom = unitRandom;
        _telemetry = new(timestampFrequency);
        _delay = new(timestampFrequency);
        _ping = new(timestampFrequency);
    }

    private bool UseHumanTransitions => _action.Kind == VisionActionKind.RightStickStroke
        && (_action.Curve != VisionStrokeCurve.Linear || _action.Variation is { Enabled: true });

    private VisionStrokeCurve TransitionCurve =>
        _action.Curve == VisionStrokeCurve.Linear ? VisionStrokeCurve.Smoothstep : _action.Curve;

    private void ClearTransitions()
    {
        _downStarted = _returnStarted = _transitionDeadline = 0;
        _returnActive = false;
        _returnFromX = _returnFromY = 0;
        _downEntryX = 0;
    }

    private void BeginDownRamp(long now)
    {
        if (_returnActive)
        {
            _returnActive = false;
            _returnStarted = 0;
            _deadline = null;
        }
        _ownsRightStick = true;
        if (!UseHumanTransitions)
        {
            _downStarted = _transitionDeadline = 0;
            _downEntryX = 0;
            _rightX = 0;
            _rightY = short.MinValue;
            return;
        }
        _downStarted = now;
        _shotDownRampMs = _nextDownRampMs;
        if (_action.Variation is { Enabled: true, AxisDriftMax: > 0 } v && _unitRandom is null)
        {
            double sign = SampleUnit() < 0.5 ? -1.0 : 1.0;
            _downEntryX = sign * Math.Min(0.025, v.AxisDriftMax * 0.35);
        }
        else _downEntryX = 0;
        UpdateDownRamp(now);
    }

    private void UpdateDownRamp(long now)
    {
        if (_downStarted == 0) return;
        double elapsed = Milliseconds((double)now - _downStarted);
        double duration = Math.Max(4, _shotDownRampMs);
        double u = Math.Clamp(elapsed / duration, 0, 1);
        double s = VisionControllerAction.EvaluateCurve(TransitionCurve, u, _shotBezierP1X, _shotBezierP2X, _shotBezierP1Y, _shotBezierP2Y);
        var variation = _action.Variation is { Enabled: true } v ? v : null;
        if (variation is { MicroTremor: > 0 } && u > 0 && u < 1)
        {
            AdvanceTremor(now);
            s = Math.Clamp(s + _tremorStateY * variation.MicroTremor * 0.5 * Math.Sin(Math.PI * u), 0, 1);
        }
        _rightY = (short)Math.Clamp((int)Math.Round(-s * 32768.0), short.MinValue, 0);
        if (variation is not null && (variation.AxisDriftMax > 0 || variation.MicroTremor > 0))
        {
            double xFrac = _downEntryX * s + (variation.MicroTremor > 0 && u > 0 && u < 1
                ? _tremorStateX * variation.MicroTremor * 0.5 * Math.Sin(Math.PI * u) : 0);
            _rightX = (short)Math.Clamp(Math.Round(xFrac * short.MaxValue), short.MinValue, short.MaxValue);
        }
        else _rightX = 0;
        if (u >= 1)
        {
            _rightY = short.MinValue;
            _downStarted = 0;
            _transitionDeadline = 0;
        }
        else
        {
            _transitionDeadline = _downStarted + (long)Math.Ceiling(Math.Min(elapsed + 2, duration) * _frequency / 1000);
        }
    }

    private void BeginReturnDecay(long now, short fromX, short fromY)
    {
        _downStarted = 0;
        _transitionDeadline = 0;
        if (!UseHumanTransitions || (fromX == 0 && fromY == 0))
        {
            _returnActive = false;
            _returnStarted = 0;
            _deadline = null;
            _rightX = _rightY = 0;
            return;
        }
        _returnActive = true;
        _returnStarted = now;
        _returnFromX = fromX;
        _returnFromY = fromY;
        _rightX = fromX;
        _rightY = fromY;
        _deadline = now + (long)Math.Ceiling(2.0 * _frequency / 1000);
    }

    private bool UpdateReturnDecay(long now)
    {
        if (!_returnActive) return false;
        double elapsed = Milliseconds((double)now - _returnStarted);
        double duration = Math.Max(4, _shotReturnDecayMs);
        double u = Math.Clamp(elapsed / duration, 0, 1);
        if (u >= 1)
        {
            _returnActive = false;
            _returnStarted = 0;
            _deadline = null;
            _returnFromX = _returnFromY = 0;
            _rightX = _rightY = 0;
            return true;
        }
        double decay = VisionControllerAction.EvaluateReturnDecay(u);
        _rightY = (short)Math.Clamp((int)Math.Round(_returnFromY * decay), short.MinValue, short.MaxValue);
        var variation = _action.Variation is { Enabled: true } v ? v : null;
        if (variation is { MicroTremor: > 0 })
        {
            AdvanceTremor(now);
            double tremor = _tremorStateX * variation.MicroTremor * 0.4 * decay * Math.Sin(Math.PI * u) * short.MaxValue;
            _rightX = (short)Math.Clamp((int)Math.Round(_returnFromX * decay + tremor), short.MinValue, short.MaxValue);
        }
        else
        {
            _rightX = (short)Math.Clamp((int)Math.Round(_returnFromX * decay), short.MinValue, short.MaxValue);
        }
        _deadline = _returnStarted + (long)Math.Ceiling(Math.Min(elapsed + 2, duration) * _frequency / 1000);
        return true;
    }

    private bool AdvancePendingTransition(long now)
    {
        if (_returnActive)
        {
            if (!_eligible || _trainingRecording || (!_sourceReady && !_capturePaused))
            {
                _returnActive = false;
                _returnStarted = 0;
                _deadline = null;
                _rightX = _rightY = 0;
                return true;
            }
            if (_deadline is long due && now >= due) return UpdateReturnDecay(now);
            return false;
        }
        if (_downStarted != 0 && _ownsRightStick && !_strokeStarted)
        {
            if (!_eligible || _trainingRecording)
            {
                _downStarted = _transitionDeadline = 0;
                return false;
            }
            if (_transitionDeadline > 0 && now >= _transitionDeadline)
            {
                UpdateDownRamp(now);
                return true;
            }
        }
        return false;
    }

    private void ResetShotVariation()
    {
        _rightX = 0;
        _shotVariationSampled = false;
        _shotIsJitterOutlier = false;
        _shotTimingJitterMs = _shotTempoJitterMs = _shotAxisDriftPeak = _shotAxisStartX = _shotAxisEndX = _shotContextLoad = 0;
        _shotBaseStrokeMs = null;
        _shotAxisSkew = 0.5;
        _shotBezierP1X = 0.42;
        _shotBezierP1Y = 0;
        _shotBezierP2X = 0.22;
        _shotBezierP2Y = 1.0;
        _shotUsePerturbedBezier = false;
        _shotEndHoldMs = _action.EndHoldMs;
        _shotTemplate = null;
        _tremorStateX = _tremorStateY = 0;
        _tremorLastTick = 0;
        _shotAnchorTimeFraction = _action.AnchorTimeFraction;
        _shotReturnDecayMs = VisionControllerAction.DefaultReturnDecayMs;
    }

    private double SampleUnit()
    {
        if (_unitRandom is not null)
        {
            double v = _unitRandom();
            return double.IsFinite(v) ? Math.Clamp(v, 0, 1 - 1e-12) : 0;
        }
        if (_rngOffset + 8 > _rngBuffer.Length)
        {
            System.Security.Cryptography.RandomNumberGenerator.Fill(_rngBuffer);
            _rngOffset = 0;
        }
        ulong raw = BitConverter.ToUInt64(_rngBuffer, _rngOffset);
        _rngOffset += 8;
        return (raw >> 11) * (1.0 / (1UL << 53));
    }

    private double SampleNormal()
    {
        double u1 = Math.Max(SampleUnit(), 1e-12);
        double u2 = SampleUnit();
        return Math.Clamp(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2), -4.0, 4.0);
    }

    private void AdvanceTremor(long now)
    {
        double dtMs = _tremorLastTick > 0 ? Math.Clamp(Milliseconds((double)now - _tremorLastTick), 0.5, 12.0) : 2.0;
        _tremorLastTick = now;
        double phi = Math.Exp(-dtMs / 10.0);
        double sigma = Math.Sqrt(Math.Max(0, 1.0 - phi * phi));
        _tremorStateX = Math.Clamp(phi * _tremorStateX + sigma * SampleNormal() * 0.48, -1.25, 1.25);
        _tremorStateY = Math.Clamp(phi * _tremorStateY + sigma * SampleNormal() * 0.48, -1.25, 1.25);
    }

    private void SampleShotVariation(double contextLoad)
    {
        if (_shotVariationSampled) return;
        _shotVariationSampled = true;
        _shotContextLoad = Math.Clamp(contextLoad, 0, 1);
        _shotBezierP1X = 0.42;
        _shotBezierP1Y = 0;
        _shotBezierP2X = 0.22;
        _shotBezierP2Y = 1.0;
        _shotUsePerturbedBezier = false;
        _shotEndHoldMs = _action.EndHoldMs;
        _shotTemplate = null;
        _shotAnchorTimeFraction = _action.AnchorTimeFraction;
        if (_action.Variation is not { Enabled: true } v)
        {
            _shotEndHoldMs = Math.Max(_action.EndHoldMs, MinimumEndHoldForFps(_streamFps > 0 ? _streamFps : null));
            return;
        }
        if (_unitRandom is null)
        {
            System.Security.Cryptography.RandomNumberGenerator.Fill(_rngBuffer);
            _rngOffset = 0;
        }
        double contextScale = 1.0 + 0.40 * v.ContextualDrift * _shotContextLoad;
        _sessionDrift = Math.Clamp(0.82 * _sessionDrift + 0.35 * SampleNormal(), -1.5, 1.5);
        double zTiming = 0;
        if (v.TimingJitterMs > 0)
        {
            if (v.Distribution == VisionJitterDistribution.Uniform)
            {
                _shotTimingJitterMs = (SampleUnit() * 2.0 - 1.0) * v.TimingJitterMs;
                zTiming = _shotTimingJitterMs / v.TimingJitterMs;
            }
            else
            {
                zTiming = SampleNormal();
                double sigma = (v.TimingJitterMs / 2.0) * contextScale;
                bool fatTail = v.FatTailProbability > 0 && SampleUnit() < v.FatTailProbability;
                if (fatTail) sigma *= 1.85;
                double bias = (fatTail ? 0.35 * (v.TimingJitterMs / 2.0) : 0)
                    + v.ContextualDrift * (_sessionDrift * 0.28 + _shotContextLoad * 0.35) * (v.TimingJitterMs / 2.0);
                double cap = Math.Min(30.0, Math.Max(v.TimingJitterMs * 2.5, v.TimingJitterMs + 4.0));
                _shotTimingJitterMs = Math.Clamp(zTiming * sigma + bias, -cap, cap);
                _shotIsJitterOutlier = Math.Abs(_shotTimingJitterMs) > v.TimingJitterMs * 1.15;
            }
        }
        if (v.TempoJitterMs > 0)
        {
            if (v.Distribution == VisionJitterDistribution.Uniform)
            {
                _shotTempoJitterMs = (SampleUnit() * 2.0 - 1.0) * v.TempoJitterMs;
            }
            else
            {
                double rho = 0.45 * v.ContextualDrift;
                double zIndep = SampleNormal();
                double zTempo = rho * zTiming + Math.Sqrt(Math.Max(0, 1.0 - rho * rho)) * zIndep;
                double sigma = (v.TempoJitterMs / 2.0) * contextScale;
                double cap = Math.Min(30.0, Math.Max(v.TempoJitterMs * 2.5, v.TempoJitterMs + 4.0));
                _shotTempoJitterMs = Math.Clamp(zTempo * sigma, -cap, cap);
            }
        }
        if (v.AxisDriftMax > 0)
        {
            double span = v.AxisDriftMax - v.AxisDriftMin;
            double mag = v.Distribution == VisionJitterDistribution.Uniform
                ? v.AxisDriftMin + SampleUnit() * span
                : Math.Clamp(v.AxisDriftMin + span * (0.5 + 0.22 * SampleNormal()), v.AxisDriftMin, v.AxisDriftMax);
            double sign = SampleUnit() < 0.5 ? -1.0 : 1.0;
            _shotAxisDriftPeak = sign * mag;
            _shotAxisSkew = 0.35 + SampleUnit() * 0.30;
            _shotAxisStartX = sign * Math.Min(0.025, mag * 0.35);
            _shotAxisEndX = sign * mag * (0.15 + SampleUnit() * 0.25);
        }
        if (_action.Curve != VisionStrokeCurve.Linear)
        {
            var (bp1x, bp1y, bp2x, bp2y) = VisionControllerAction.CanonicalBezier(_action.Curve);
            if (v.ControlPointJitter > 0)
            {
                double shift = SampleNormal() * 0.45 * v.ControlPointJitter;
                _shotBezierP1X = Math.Clamp(bp1x + shift + SampleNormal() * 0.35 * v.ControlPointJitter, 0.08, 0.85);
                _shotBezierP1Y = Math.Clamp(bp1y + Math.Abs(SampleNormal()) * 0.28 * v.ControlPointJitter, 0.0, 0.35);
                _shotBezierP2X = Math.Clamp(bp2x + shift + SampleNormal() * 0.35 * v.ControlPointJitter, 0.10, 0.92);
                _shotBezierP2Y = Math.Clamp(bp2y - Math.Abs(SampleNormal()) * 0.28 * v.ControlPointJitter, 0.65, 1.0);
                _shotUsePerturbedBezier = true;
            }
            else if (_action.Curve == VisionStrokeCurve.CubicBezier && v.MicroTremor > 0)
            {
                _shotBezierP1X = Math.Clamp(bp1x + (SampleUnit() * 2.0 - 1.0) * 0.05, 0.12, 0.80);
                _shotBezierP2X = Math.Clamp(bp2x + (SampleUnit() * 2.0 - 1.0) * 0.05, 0.10, 0.85);
            }
        }
        if (v.PreferRecordedTemplates && v.RecordedTemplates is { Count: > 0 } templates)
        {
            int idx = (int)Math.Floor(SampleUnit() * templates.Count);
            if (idx >= templates.Count) idx = templates.Count - 1;
            if (templates.Count >= 2 && idx == _lastTemplateIndex)
                idx = (idx + 1 + (int)Math.Floor(SampleUnit() * (templates.Count - 1))) % templates.Count;
            _lastTemplateIndex = idx;
            _shotTemplate = templates[idx];
        }
        _shotAnchorTimeFraction = _shotTemplate is { } tpl
            ? tpl.InvertY(_action.AnchorFraction)
            : _shotUsePerturbedBezier
                ? VisionControllerAction.InvertCurve(VisionStrokeCurve.CubicBezier, _action.AnchorFraction, _shotBezierP1X, _shotBezierP2X, _shotBezierP1Y, _shotBezierP2Y)
                : VisionControllerAction.InvertCurve(_action.Curve, _action.AnchorFraction, _shotBezierP1X, _shotBezierP2X, _shotBezierP1Y, _shotBezierP2Y);
        double frameFloor = MinimumEndHoldForFps(_streamFps > 0 ? _streamFps : null);
        if (v.EndHoldMaxMs > v.EndHoldMinMs && v.EndHoldMaxMs > 0)
        {
            double effectiveMin = Math.Max(v.EndHoldMinMs, frameFloor);
            double effectiveMax = Math.Max(v.EndHoldMaxMs, effectiveMin);
            if (v.Distribution == VisionJitterDistribution.Uniform)
            {
                _shotEndHoldMs = effectiveMin + SampleUnit() * (effectiveMax - effectiveMin);
            }
            else
            {
                double uHold = Math.Clamp(0.30 * Math.Exp(0.55 * SampleNormal()), 0, 1);
                _shotEndHoldMs = effectiveMin + uHold * (effectiveMax - effectiveMin);
            }
        }
        else if (_shotTemplate is { EndHoldMs: >= 15 } holdTpl)
        {
            double minHold = Math.Max(15, frameFloor);
            _shotEndHoldMs = Math.Clamp(holdTpl.EndHoldMs * (1.0 + SampleNormal() * 0.12), minHold, Math.Max(200, minHold));
        }
        else
        {
            _shotEndHoldMs = Math.Max(_action.EndHoldMs, frameFloor);
        }
        if (_downEntryX != 0) _shotAxisStartX = _downEntryX;
        _shotReturnDecayMs = Math.Clamp(VisionControllerAction.DefaultReturnDecayMs + SampleNormal() * 2.5, 16, 32);
        _nextDownRampMs = Math.Clamp(VisionControllerAction.DefaultDownRampMs + SampleNormal() * 2.0, 14, 28);
    }

    private VisionActionReceipt WithVariation(VisionActionReceipt receipt) => receipt with
    {
        AppliedTimingJitterMs = _shotTimingJitterMs,
        AppliedTempoJitterMs = _shotTempoJitterMs,
        AppliedAxisDrift = _shotAxisDriftPeak,
        AppliedCurve = _action.Curve,
        AppliedContextLoad = _shotContextLoad,
        IsJitterOutlier = _shotIsJitterOutlier,
        AppliedEndHoldMs = _shotEndHoldMs,
        AppliedTemplateId = _shotTemplate?.Id,
    };

    private StreamDelayTracker _delay;
    private readonly PingTracker _ping;
    // This action's usual round trip, taken from the first settled level until one is saved with its timing.
    private StreamPing? _usualPing, _shotUsualPing;
    private double _recoveredVideoMs, _shotRecoveryMs, _shotDelayMs, _streamFps;
    private bool _shotDelayChanging;
    private long? _forecastTarget;
    internal static double MinimumEndHoldForFps(double? fps)
    {
        if (fps is not > 0 || !double.IsFinite(fps.Value)) return 0;
        double effectiveHz = Math.Clamp(fps.Value, 15, 60);
        return Math.Ceiling(2000.0 / effectiveHz) + 2;
    }
    public void ObserveStreamTelemetry(DirectStreamMetrics reading)
    {
        if (reading.Fps is > 0 && double.IsFinite(reading.Fps.Value)) _streamFps = reading.Fps.Value;
        _recoveredVideoMs = reading.RecoveredVideoDelayMs is > 0 and <= 17 ? reading.RecoveredVideoDelayMs : 0;
        if (_settings.StreamTelemetry.Enabled)
        {
            _telemetry.Add(reading);
            if (_action.AdaptStreamDelay)
            {
                _delay.Observe(reading, _recoveredVideoMs);
                _ping.Observe(reading);
            }
        }
    }
    public void ObserveStreamTelemetry(StreamTelemetryReading reading)
    {
        if (reading.Fps > 0 && double.IsFinite(reading.Fps)) _streamFps = reading.Fps;
        _telemetry.Add(reading);
    }
    public StreamTelemetryAssessment StreamTelemetry(long now) =>
        _recordedAssessment?.Invoke(now) ?? _telemetry.Assess(_shotStarted > 0 ? _shotStarted : now, now,
            _settings.MaximumUncertaintyMs, _settings.StreamTelemetry.Enabled, _action.AdaptStreamDelay ? _ping.Settled : null);
    public VisionSettings Settings => _settings;
    private double EffectiveStrokeDurationMs => Math.Clamp((_shotBaseStrokeMs ?? _action.StrokeDurationMs) + _settings.TempoCorrectionMs + _shotTempoJitterMs, 8, 500);
    private bool TriggerAllowsOutput => _held || _action.ContinueAfterTriggerRelease;
    private string ArmedMessage => _action.ContinueAfterTriggerRelease ? "Assistance is on. Activate the assigned control once."
        : _action.HasAssignedTrigger ? "Assistance is on. Hold the assigned control." : "Assistance is on. Waiting for a new button press.";
    // The saved delay remains the calibration baseline. Freeze the local
    // decoder improvement per press, for both admission and scheduling.
    private double VideoDelayMs => Math.Max(0, _settings.EstimatedVideoDelayMs - (_shot == 0 ? _recoveredVideoMs : _shotRecoveryMs)
        + (_shot == 0 ? 0 : _shotDelayMs));
    private double MinimumLeadFor(double strokeDurationMs) => VideoDelayMs + _settings.EstimatedInputDelayMs
        - _settings.CorrectionMs + _action.AnchorTimeFraction * strokeDurationMs - _settings.MaximumLatenessMs;
    public double MinimumStrokeLeadMs => MinimumLeadFor(EffectiveStrokeDurationMs);
    public double StreamDelayAdjustmentMs => _shot == 0 ? 0 : _shotDelayMs;
    public long? DeadlineTimestamp => _deadline;
    internal ReleaseDeadline? ScheduledRelease
    {
        get
        {
            long? next = _deadline;
            if (_transitionDeadline > 0 && (!next.HasValue || _transitionDeadline < next.Value))
                next = _transitionDeadline;
            return next is { } due
                ? new(due, _action.Kind == VisionActionKind.RightStickStroke && !_returnActive && _deadline.HasValue && due <= _strokeAnchor ? _strokeAnchor : null)
                : null;
        }
    }
    internal bool StrokeStartDue(long now) => _action.Kind == VisionActionKind.RightStickStroke && !_strokeStarted && !_returnActive && _deadline is { } due && due <= now;
    internal VisionMovement Movement { get; } = new();
    internal VisionAutopilot Autopilot { get; } = new();
    public ControllerState Output
    {
        get
        {
            bool shotActive = _shot != 0 || _strokeStarted || _ownsRightStick || _returnActive;
            var baseState = Autopilot.Apply(shotActive ? _composed : Movement.Apply(_composed), shotActive);
            int buttons = baseState.Buttons;
            if (_shot != 0 && _action.ContinueAfterTriggerRelease && _action.Kind == VisionActionKind.ButtonRelease)
                buttons |= (ushort)_settings.ShootButton;
            var output = baseState with { Buttons = (ushort)(buttons & ~_latched) };
            if (_returnActive)
                return output with { RightX = _rightX, RightY = _rightY };
            return _ownsRightStick || _axisLatched ? output with { RightX = _axisLatched ? (short)0 : _rightX, RightY = _axisLatched ? (short)0 : _rightY } : output;
        }
    }
    public VisionStatusSnapshot Status => new(State, _armed, _sourceReady, _message, _generation,
        _shot, _shotStarted, _held, _deadline, _confidence, _uncertainty, _accepted, _rejected, _releases, _missed)
        { CancelledAttempts = _cancelled, HoldingCancelledTriggerShot = _cancelledTriggerHold };

    private VisionRunState State => _latched != 0 || _axisLatched ? VisionRunState.ReleasedLatched
        : !_sourceReady ? (_armed ? VisionRunState.Suspended : VisionRunState.Disabled)
        : !_armed ? VisionRunState.Observing
        : !_eligible || _cancelledTriggerHold ? VisionRunState.Suspended
        : _deadline.HasValue && !_returnActive ? VisionRunState.ReleaseScheduled
        : _shot != 0 ? VisionRunState.TrackingShot : VisionRunState.Ready;

    internal void UpdateAction(VisionControllerAction action)
    {
        action.Validate();
        _action = action;
    }

    public void Configure(VisionSettings settings, VisionControllerAction? action = null)
    {
        settings.Validate();
        (action ?? new()).Validate();
        Invalidate("Vision configuration changed. Validate the source and model again.", sourceLost: true, disarm: true);
        _action = action ?? new();
        _settings = settings;
        _recoveredVideoMs = _shotRecoveryMs = _streamFps = 0;
        _sessionDrift = 0;
        ResetShotVariation();
        _delay = new(_frequency);
        _usualPing = null;
        _telemetry.Reset();
    }

    // The local stages measured above and the network round trip never overlap, so their changes add up.
    private void FollowPing()
    {
        _shotUsualPing = null;
        if (!_action.AdaptStreamDelay || !_settings.StreamTelemetry.Enabled) return;
        var settled = _ping.Settled;
        var usual = _settings.TimingPing(_action.ConfigurationKey);
        if (settled is not null && usual?.Source != settled.Source)
        {
            if (_usualPing?.Source != settled.Source) _usualPing = settled;
            usual = _usualPing;
        }
        _shotUsualPing = usual;
        _shotDelayMs += _ping.ShiftFrom(usual);
        _shotDelayChanging |= _ping.Changing(usual);
    }

    public bool TryAdjustTiming(Func<VisionSettings, VisionSettings> update, VisionControllerAction? action = null)
    {
        if (_shot != 0 || _strokeStarted || (_deadline.HasValue && !_returnActive) || _cancelledTriggerHold || _held) return false;
        var nextSettings = update(_settings);
        nextSettings.Validate();
        if (action is not null) action.Validate();
        _settings = nextSettings;
        if (action is not null) _action = action;
        return true;
    }
    // A review may follow a cancelled press or the opening of the player's
    // controls, so it must match the last attempt's session, not its ID.
    internal bool StageFeedbackTiming(VisionActionReceipt receipt, double timing, bool review = false, double? tempo = null)
    {
        if (tempo is { } t && (!double.IsFinite(t) || t is < -200 or > 200)) return false;
        if (receipt.Outcome != VisionActionOutcome.Completed || !receipt.EligibleForFeedback
            || receipt.RunId != _runId || (review ? LastAttempt?.SessionGeneration != receipt.SessionGeneration
                : LastAttempt?.Id != receipt.Id || receipt.SessionGeneration != _generation)
            || receipt.CorrectionMs != _settings.CorrectionMs || receipt.TempoCorrectionMs != _settings.TempoCorrectionMs
            || _nextShotSettings is not null || !VisionSettings.ValidFeedbackCorrection(timing)) return false;
        var next = _settings.WithActiveFeedback(timing, tempo);
        next.Validate();
        if (!_held && _shot == 0 && !_strokeStarted && (!_deadline.HasValue || _returnActive)) _settings = next;
        else _nextShotSettings = next;
        return true;
    }

    public long BeginSession()
    {
        // Only a transient pause on this source preserves the user's choice.
        // Stop, disarm, reconfiguration and source changes all clear this flag.
        if (_capturePaused)
        {
            _capturePaused = false;
            _sourceReady = true;
            if (_shot == 0) _needsPhysicalRelease = true;
            _message = _armed ? ArmedMessage : "Observation ready.";
            return _generation;
        }
        Invalidate("Observation ready. Release the trigger before turning on assistance.", disarm: true);
        _sessionDrift = 0;
        _streamFps = 0;
        _sourceReady = true;
        return _generation;
    }

    internal void PauseCapture(VisionSignalContext observed, long? backupAnchor, bool allowTiming, long now)
    {
        if (!_sourceReady) return;
        Movement.Cancel("Video paused. Release and hold again.");
        _capturePaused = true;
        _sourceReady = false;
        _needsPhysicalRelease = true;
        _message = "Waiting for fresh video.";
        if (_shot == 0)
        {
            if (!_cancelledTriggerHold) _ownsRightStick = false;
            return;
        }
        if (!allowTiming || !_armed || !_eligible || _trainingRecording || !TriggerAllowsOutput ||
            _action.Kind != VisionActionKind.RightStickStroke || !_action.HasAssignedTrigger)
        {
            CancelAttempt("Video paused before the action could finish.", now);
            return;
        }
        // A live deadline takes priority even if a newer frame never arrives.
        if (_deadline.HasValue)
        {
            _gapStroke = true;
            _message = "Video paused. Keeping this stroke's scheduled timing.";
            return;
        }
        // A press may have changed while the predictor was looking up the
        // reference. Never transfer its deadline to another press or session.
        if (observed.SessionGeneration != _generation || observed.ShotToken != _shot ||
            observed.ShotStartedTimestamp != _shotStarted || backupAnchor is not { } anchor ||
            !TryScheduleBackup(anchor, now))
            return;
        _gapStroke = true;
        _message = "Video paused. Using the last confirmed timing for this attempt.";
    }

    private bool TryScheduleBackup(long anchor, long now)
    {
        if (_strokeStarted || _action.Kind != VisionActionKind.RightStickStroke || !_action.HasAssignedTrigger ||
            _deadline.HasValue && !_usingBackup || anchor <= now ||
            Milliseconds((double)anchor - _shotStarted) > _settings.MaximumShotDurationMs) return false;
        long start = anchor - (long)Math.Round(_action.AnchorTimeFraction * EffectiveStrokeDurationMs * _frequency / 1000);
        if (start < _shotStarted || Milliseconds((double)now - start) > _settings.MaximumLatenessMs) return false;
        _strokeAnchor = anchor;
        _deadline = _strokeStart = start;
        _usingBackup = true;
        if (!_ownsRightStick)
        {
            _ownsRightStick = true;
            _rightY = short.MinValue;
        }
        else if (_downStarted != 0) UpdateDownRamp(now);
        return true;
    }

    public bool SetArmed(bool armed, bool suspendedByOverlay = false)
    {
        if (armed && _settings.PreprocessingBackend == VisionPreprocessingBackend.D3D11Cuda)
        {
            Invalidate("Automatic release is unavailable with experimental GPU image preparation. Select CPU image preparation. CUDA inference can stay on.", disarm: true);
            return false;
        }
        if (_trainingRecording)
        {
            Invalidate("Training recording is active. Automatic release is inhibited.", disarm: true);
            return false;
        }
        bool readyToArm = _sourceReady && (_eligible || (suspendedByOverlay && _hardwareReady));
        if (armed && !readyToArm)
        {
            _message = "To turn on assistance, validate the source and model, connect a physical controller, enable output, and stop any conflicting macro or recording.";
            return false;
        }
        Invalidate(!armed ? "Observation only. Automatic release is off."
            : suspendedByOverlay && !_eligible ? "Assistance is on. Close player controls to resume gameplay."
            : ArmedMessage);
        _armed = armed;
        _needsPhysicalRelease = _held || (_action.Kind == VisionActionKind.RightStickStroke && !_physicalNeutral);
        return true;
    }

    public void SetTrainingRecording(bool recording)
    {
        if (recording)
        {
            Movement.Configure(null);
            Autopilot.Stop("Training recording started. Autopilot stopped.");
        }
        _trainingRecording = recording;
        Invalidate(recording ? "Training recording is active. Automatic release is inhibited."
            : "Training recording ended. Release the trigger, then turn assistance back on.", disarm: true);
    }

    public void Invalidate(string reason, bool sourceLost = false, bool disarm = false)
    {
        if (_shot != 0) RecordCancelled(reason, _lastSampleAt);
        _capturePaused = _gapStroke = _usingBackup = false;
        if (_shot != 0 && _held && _action.ContinueAfterTriggerRelease && _action.Kind == VisionActionKind.ButtonRelease)
            _latched |= (ushort)_settings.ShootButton;
        if (_nextShotSettings is { } next) { _settings = next; _nextShotSettings = null; }
        _cancelledTriggerHold = false;
        _press = default;
        _movementCount = 0;
        _generation++;
        _shot = _shotStarted = 0;
        _deadline = null;
        if (_strokeStarted) _axisLatched = true;
        _ownsRightStick = _strokeStarted = false;
        ClearTransitions();
        ResetShotVariation();
        _strokeStart = _strokeAnchor = _holdStarted = _upStarted = 0;
        _lastFrame = -1;
        _needsPhysicalRelease = true;
        _message = reason;
        if (sourceLost)
        {
            _sourceReady = false;
            Movement.Configure(null);
            Autopilot.Stop(reason);
        }
        if (disarm) _armed = false;
        // A release latch survives reconfiguration/disarming while its physical button is still held.
    }

    /// <summary>Whether the next sample starts or continues an assisted shot, so scripts must release the controller first.</summary>
    internal bool ClaimsShot(ControllerState physical, PaddleButtons heldPaddles, PaddleButtons pressedPaddles) =>
        _armed && (_shot != 0 || TriggerDown(physical, heldPaddles)
            || (_action.ContinueAfterTriggerRelease && (_action.ReservedPaddles & pressedPaddles) != 0));

    private bool TriggerDown(ControllerState physical, PaddleButtons heldPaddles) =>
        !string.IsNullOrEmpty(_action.ControllerActionPluginId) && _action.TriggerControlsMask == 0 ? false
        : _action.Kind == VisionActionKind.RightStickStroke
            ? _action.IsTriggerStillHeld(physical, heldPaddles, _held)
            : (physical.Buttons & (ushort)_settings.ShootButton) != 0;

    public ControllerState Sample(ControllerState physical, ControllerState composed, bool connected,
        bool outputAvailable, bool conflictingAutomation, long now, long? inputTimestamp = null,
        PaddleButtons heldPaddles = PaddleButtons.None, PaddleButtons pressedPaddles = PaddleButtons.None,
        bool virtualTriggerHeld = false)
    {
        _composed = connected ? composed : default;
        _lastSampleAt = now;
        _latched &= physical.Buttons;
        // Only the active run may supply input during wireless sleep. Physical input
        // stays disconnected for manual triggers, macros, recording and movement.
        var run = Autopilot.Active;
        if (run is not null) run.ControllerDisconnected = !connected;
        bool handsFree = !connected && run?.Owner.WirelessRemotePlay == true && _sourceReady && _armed;
        bool hardwareReady = (connected || handsFree) && outputAvailable && !_trainingRecording;
        _hardwareReady = hardwareReady;
        bool eligible = hardwareReady && !conflictingAutomation;
        Autopilot.Poll(physical, _composed, heldPaddles, pressedPaddles, eligible, _armed && _sourceReady,
            _shot != 0 || _strokeStarted || _ownsRightStick || _returnActive, _lastAttempt?.Id ?? 0,
            _cancelledTriggerHold, _settings.MaximumShotDurationMs, now, _frequency);
        if (handsFree && Autopilot.Active is null) _hardwareReady = eligible = false;
        bool autopilotTrigger = Autopilot.VirtualTriggerHeld;
        bool usingAssignedTrigger = _action.Kind == VisionActionKind.RightStickStroke && (_action.HasAssignedTrigger || _action.AllowVirtualTrigger || autopilotTrigger);
        bool held = autopilotTrigger || (connected && (virtualTriggerHeld || TriggerDown(physical, heldPaddles)));
        _physicalNeutral = Math.Abs((int)physical.RightY) < 4000 && Math.Abs((int)physical.RightX) < 4000;
        if ((_physicalNeutral && !(usingAssignedTrigger && held)) || (!connected && !handsFree)) _axisLatched = false;
        bool tap = _action.ContinueAfterTriggerRelease;
        bool paddlePulse = tap && connected && (_action.ReservedPaddles & pressedPaddles) != 0;
        bool rising = !_held && (held || paddlePulse);
        Movement.Poll(physical, _composed, heldPaddles, connected && eligible && Autopilot.Active == null && _shot == 0 && !(_armed && (held || paddlePulse)), now, _frequency);
        long tick = inputTimestamp is > 0 && inputTimestamp <= now ? inputTimestamp.Value : now;
        if (eligible && (_sourceReady || _capturePaused)) RecordMovement(tick);
        else _movementCount = 0;
        if (rising)
        {
            _holdStarted = tick;
            var sample = new VisionTriggerSample(tick, physical.LeftX, physical.LeftY, _composed.LeftX, _composed.LeftY)
            { MovementHistory = MovementAtPress(tick) };
            if (!tap || _shot == 0) _press = sample;
            // Include brief presses, blocked output and presses during another attempt.
            Diagnostics.Press(_generation, sample);
        }
        _held = held;
        if (!eligible)
        {
            if (_eligible || _shot != 0 || _deadline.HasValue)
                Invalidate("Vision suspended: input/output unavailable, recording, or conflicting automation.");
            _eligible = false;
            return Output;
        }
        _eligible = true;
        if (!held && !(tap && (_shot != 0 || rising)))
        {
            if (_shot != 0 || (_deadline.HasValue && !_returnActive)) CancelAttempt(usingAssignedTrigger
                ? "Trigger release cancelled the pending action."
                : "Physical release cancelled the pending action.", now);
            _cancelledTriggerHold = false;
            if (_ownsRightStick && !_returnActive && _rightY != 0 && UseHumanTransitions)
                BeginReturnDecay(now, _rightX, _rightY);
            else _downStarted = 0;
            _ownsRightStick = false;
            if (_returnActive) UpdateReturnDecay(now);
            if (_action.Kind != VisionActionKind.RightStickStroke || _physicalNeutral) _needsPhysicalRelease = false;
            _holdStarted = 0;
            if (_nextShotSettings is { } next) { _settings = next; _nextShotSettings = null; }
            if (_armed && _sourceReady) _message = ArmedMessage;
            return Output;
        }
        if (_cancelledTriggerHold)
        {
            // Tracking failure must not manufacture a release while the user still holds the assigned control.
            // Explicit Stop/disconnect still neutralizes immediately; this watchdog is bounded.
            if (Milliseconds((double)now - _holdStarted) > _settings.MaximumShotDurationMs)
            { _cancelledTriggerHold = _ownsRightStick = false; ClearTransitions(); _axisLatched = true; _message = "Cancelled trigger hold timed out. Release the assigned control."; }
            return Output;
        }
        bool readyForTrigger = _armed && _sourceReady && !_needsPhysicalRelease && !_axisLatched && _latched == 0;
        if (usingAssignedTrigger && readyForTrigger && (!tap || rising || _shot != 0) && !_strokeStarted && (!_deadline.HasValue || _returnActive))
        {
            if (!_ownsRightStick) BeginDownRamp(now);
            else if (_downStarted != 0) UpdateDownRamp(now);
        }
        else if (_ownsRightStick && _downStarted != 0 && !_strokeStarted)
        {
            UpdateDownRamp(now);
        }
        else if (_returnActive)
        {
            UpdateReturnDecay(now);
        }
        bool qualified = !tap && (_action.Kind == VisionActionKind.RightStickStroke || _action.HoldQualificationMs > 0)
            ? _holdStarted != 0 && Milliseconds((double)now - _holdStarted) >= _action.HoldQualificationMs : rising;
        if (qualified && _shot == 0 && readyForTrigger)
        {
            _shot = ++_nextShot;
            _shotRecoveryMs = _recoveredVideoMs;
            (_shotDelayMs, _shotDelayChanging) = _action.AdaptStreamDelay && _settings.StreamTelemetry.Enabled ? _delay.At(now) : default;
            FollowPing();
            _forecastTarget = null;
            _gapStroke = _usingBackup = false;
            _forecastLimit = null;
            _strokeStart = _strokeAnchor = 0;
            ResetShotVariation();
            _shotStarted = tap || _action.HoldQualificationMs > 0 || _action.Kind == VisionActionKind.RightStickStroke ? _holdStarted : now;
            _deadline = null;
            _actualStrokeStart = _actualAnchor = 0;
            _submittedMotion = false;
            _lastFrame = -1;
            _message = "Tracking the current physical input.";
        }
        if (_shot != 0 && Milliseconds((double)now - _shotStarted) > _settings.MaximumShotDurationMs)
            CancelAttempt("Attempt expired. Release the trigger before another attempt.", now);
        TryAdvanceDeadline(now);
        return Output;
    }

    public bool Submit(VisionPrediction prediction, long now)
    {
        // A confirmed live deadline survives a gap. A provisional backup
        // can yield to a new, fully qualified live forecast before motion.
        if (_gapStroke && (!_usingBackup || _strokeStarted || prediction.ContinueCommittedAction ||
            prediction.WithdrawPendingForecast || _deadline <= now)) return false;
        if (_usingBackup && (_strokeStarted || (_deadline <= now && prediction.PlayerTracked &&
            !prediction.WithdrawPendingForecast))) return false;
        if (_trainingRecording || !_armed || !_sourceReady || !_eligible || !TriggerAllowsOutput || _shot == 0 || _latched != 0
            || prediction.SessionGeneration != _generation || prediction.ShotToken != _shot)
        {
            _rejected++;
            return false;
        }
        if (prediction.FrameSequence <= _lastFrame)
        {
            _rejected++;
            return false;
        }
        _lastFrame = prediction.FrameSequence;
        _confidence = prediction.Confidence;
        _uncertainty = prediction.UncertaintyMs;
        double age = Milliseconds((double)now - prediction.CaptureTimestamp);
        var telemetry = StreamTelemetry(now);
        // Observed stream variation adds uncertainty. Missing overlay data is explicit
        // and pauses adaptation, but never masquerades as zero network delay.
        if (double.IsFinite(prediction.UncertaintyMs) && prediction.UncertaintyMs >= 0)
            prediction = prediction with { UncertaintyMs = Math.Sqrt(prediction.UncertaintyMs * prediction.UncertaintyMs
            + telemetry.AdditionalUncertaintyMs * telemetry.AdditionalUncertaintyMs) };
        _uncertainty = prediction.UncertaintyMs;
        // A frame captured before the first report can arrive after it. Only an
        // explicit visual dropout may straddle that successful local handoff.
        if (prediction.ContinueCommittedAction)
        {
            bool dropout = !prediction.PlayerTracked && _submittedMotion;
            if (_action.Kind == VisionActionKind.RightStickStroke && _strokeStarted
                && !prediction.WithdrawPendingForecast && prediction.TrackingFailure is null && prediction.TimeToReleaseMs == 0
                && (dropout || prediction.CaptureTimestamp >= _strokeAnchor)
                && prediction.CaptureTimestamp >= _shotStarted && prediction.CaptureTimestamp <= prediction.CompletedTimestamp
                && Milliseconds((double)now - _lastSampleAt) <= 50
                && prediction.CompletedTimestamp <= now && age >= 0 && age <= _settings.MaximumFrameAgeMs)
            {
                _accepted++;
                _message = "Finishing the existing stick stroke without changing its timing.";
                return true;
            }
            _rejected++; CancelAttempt("Continuation rejected: no committed stroke or fresh completion frame.", now);
            return false;
        }
        string? rejection = null;
        if (prediction.CaptureTimestamp < _shotStarted) rejection = "The frame was captured before this attempt started.";
        else if (prediction.CaptureTimestamp > prediction.CompletedTimestamp || prediction.CompletedTimestamp > now || age < 0)
            rejection = "The frame and prediction timestamps are out of order.";
        else if (age > _settings.MaximumFrameAgeMs) rejection = $"The frame was {age:F1} ms old (limit {_settings.MaximumFrameAgeMs} ms).";
        else if (!prediction.PlayerTracked) rejection = prediction.TrackingFailure ?? "The predictor lost track of the subject or overlay.";
        else if (!double.IsFinite(prediction.TimeToReleaseMs) || prediction.TimeToReleaseMs < 0 || prediction.TimeToReleaseMs > _settings.MaximumShotDurationMs)
            rejection = "The predicted release time was outside this attempt's timing window.";
        else if (!double.IsFinite(prediction.Confidence) || prediction.Confidence < _settings.MinimumConfidence || prediction.Confidence > 1)
            rejection = $"Prediction confidence was {prediction.Confidence:P1} (minimum {_settings.MinimumConfidence:P1}).";
        else if (telemetry.ExecutionBlockReason is { } reason) rejection = reason;
        else if (!double.IsFinite(prediction.UncertaintyMs) || prediction.UncertaintyMs < 0 ||
            prediction.BackupAnchorTimestamp is null && prediction.UncertaintyMs > _settings.MaximumUncertaintyMs)
            rejection = $"Timing uncertainty was {prediction.UncertaintyMs:F1} ms (limit {_settings.MaximumUncertaintyMs} ms).";
        if (rejection is not null)
        {
            _rejected++;
            if (_usingBackup && (_gapStroke || prediction.PlayerTracked && prediction.TrackingFailure is null)) return false;
            CancelAttempt(rejection, now);
            return false;
        }
        if (prediction.WithdrawPendingForecast)
        {
            if (_action.Kind != VisionActionKind.RightStickStroke || _strokeStarted || !_deadline.HasValue)
            { _rejected++; return false; }
            _deadline = null; _strokeStart = _strokeAnchor = 0;
            _usingBackup = false;
            _accepted++;
            _message = "Meter evidence changed before stroke start. Waiting for a new forecast.";
            return true;
        }
        if (prediction.BackupAnchorTimestamp is { } backup)
        {
            // The reference is already a corrected controller time. Subtracting
            // stream latency again would make the stroke start too early.
            if (prediction.TimeToReleaseMs != 0 || prediction.TrackingFailure is not null ||
                _gapStroke || !TryScheduleBackup(backup, now)) { _rejected++; return false; }
            _lastCaptureAt = prediction.CaptureTimestamp;
            _message = "Last verified timing reserved while waiting for the current forecast.";
            _accepted++;
            return true;
        }
        // A started ramp has fixed deadlines. Fresh, valid observations still
        // refresh tracking, but their revised target cannot retroactively make
        // that ramp's start late. Tracking/input/freshness failures above still cancel.
        if (_action.Kind == VisionActionKind.RightStickStroke && _strokeStarted)
        { _lastCaptureAt = prediction.CaptureTimestamp; _accepted++; return true; }
        double waitMs = prediction.TimeToReleaseMs - VideoDelayMs
            - age - _settings.EstimatedInputDelayMs + _settings.CorrectionMs;
        double? predictedBaseStroke = prediction.StrokeDurationMs is { } sd && double.IsFinite(sd) && sd is >= 8 and <= 500 ? sd : null;
        double candidateStrokeMs = Math.Clamp((predictedBaseStroke ?? _shotBaseStrokeMs ?? _action.StrokeDurationMs) + _settings.TempoCorrectionMs + _shotTempoJitterMs, 8, 500);
        // The detector cannot budget the time spent waiting for the output lock.
        // An infeasible revision must not erase a still-valid start. Explicit
        // withdrawals and tracking failures have already been handled above.
        if (_action.Kind == VisionActionKind.RightStickStroke &&
            (waitMs <= 0 || prediction.TimeToReleaseMs < MinimumLeadFor(candidateStrokeMs) + age))
        {
            _rejected++;
            if (_deadline.HasValue) return false;
            _message = "Too little time for the full stick stroke. Waiting for a feasible forecast.";
            _forecastLimit ??= _message;
            return false;
        }
        if (!double.IsFinite(waitMs) || waitMs < -_settings.MaximumLatenessMs)
        {
            _missed++;
            _rejected++;
            CancelAttempt("Prediction arrived after the allowed release deadline.", now);
            return false;
        }
        double contextLoad = Math.Clamp(Math.Max(
            double.IsFinite(prediction.ContextLoad) ? prediction.ContextLoad : 0,
            Math.Clamp(telemetry.AdditionalUncertaintyMs / 10.0, 0, 1)), 0, 1);
        SampleShotVariation(contextLoad);
        _shotBaseStrokeMs = predictedBaseStroke ?? _shotBaseStrokeMs;
        if (_action.Variation is { Enabled: true })
        {
            if (_action.Kind == VisionActionKind.RightStickStroke)
            {
                double minWait = Math.Max(0.5, _shotAnchorTimeFraction * EffectiveStrokeDurationMs - _settings.MaximumLatenessMs + 1.0);
                waitMs = Math.Max(minWait, waitMs + _shotTimingJitterMs);
            }
            else
            {
                waitMs = Math.Max(0, waitMs + _shotTimingJitterMs);
            }
        }
        // Settings bound the horizon; double arithmetic avoids long subtraction/addition overflow.
        double deadline = now + waitMs * _frequency / 1000;
        if (deadline < 0 || deadline >= long.MaxValue)
        {
            _rejected++;
            CancelAttempt("Release deadline is outside the monotonic clock range.", now);
            return false;
        }
        _deadline = (long)Math.Round(deadline);
        if (_action.Kind == VisionActionKind.RightStickStroke)
        {
            _lastCaptureAt = prediction.CaptureTimestamp;
            _strokeAnchor = _deadline.Value;
            double strokeDurationMs = EffectiveStrokeDurationMs;
            _strokeStart = _strokeAnchor - (long)Math.Round(_shotAnchorTimeFraction * strokeDurationMs * _frequency / 1000);
            if (_strokeAnchor <= now || Milliseconds((double)now - _strokeStart) > _settings.MaximumLatenessMs)
            { _missed++; _rejected++; CancelAttempt("The complete stick stroke cannot start before its calibrated anchor.", now); return false; }
            _deadline = _strokeStart;
            if (!_ownsRightStick)
            {
                _ownsRightStick = true; _rightX = 0; _rightY = short.MinValue;
            }
            else if (_downStarted != 0) UpdateDownRamp(now);
        }
        _lastCaptureAt = prediction.CaptureTimestamp;
        _usingBackup = false;
        _forecastTarget = prediction.CaptureTimestamp + (long)Math.Round(prediction.TimeToReleaseMs * _frequency / 1000);
        _accepted++;
        _message = "Release scheduled from a current animation prediction.";
        return true;

    }

    public bool TryAdvanceDeadline(long now)
    {
        if (_returnActive) return AdvancePendingTransition(now);
        bool transitioned = AdvancePendingTransition(now);
        if (_deadline is not long deadline || now < deadline) return transitioned;
        if (_action.Kind == VisionActionKind.RightStickStroke) return AdvanceStroke(now, deadline);
        _deadline = null;
        if (_trainingRecording || !_armed || !_sourceReady || !_eligible || !TriggerAllowsOutput || _shot == 0) return false;
        if (Milliseconds((double)now - deadline) > _settings.MaximumLatenessMs
            || Milliseconds((double)now - _lastSampleAt) > 50
            || Milliseconds((double)now - _lastCaptureAt) > _settings.MaximumFrameAgeMs
            || Milliseconds((double)now - _shotStarted) > _settings.MaximumShotDurationMs)
        {
            _missed++;
            CancelAttempt("Release skipped because scheduling or physical-input freshness exceeded its limit.", now);
            return false;
        }
        if (!_action.ContinueAfterTriggerRelease || _held) _latched |= (ushort)_settings.ShootButton;
        _needsPhysicalRelease = !_action.ContinueAfterTriggerRelease || _held;
        _releases++;
        LastAction = LastAttempt = WithVariation(new(++_receiptId, _generation, _shot, now, deadline, now, 0, 0, _action.ConfigurationKey, _runId));
        LastAction = LastAttempt = LastAction with { TriggerSample = _press.Timestamp == _shotStarted ? _press : null, CorrectionMs = _settings.CorrectionMs, TempoCorrectionMs = _settings.TempoCorrectionMs, StreamTelemetry = StreamTelemetry(now),
            DecoderRecoveryMs = _shotRecoveryMs, StreamDelayAdjustmentMs = _shotDelayMs, StreamDelayChanging = _shotDelayChanging, TimingPing = _shotUsualPing };
        _shot = _shotStarted = 0;
        ResetShotVariation();
        _message = _needsPhysicalRelease ? "Released. Let go of the button before the next attempt." : ArmedMessage;
        return true;
    }

    public void RecordOutputSubmitted(ControllerState submitted, long timestamp)
    {
        if (_strokeStarted && _ownsRightStick && submitted.RightY == _rightY)
        {
            if (_actualStrokeStart == 0) _actualStrokeStart = timestamp;
            // The first report can land at phase zero and still be fully down.
            // Preserve the receipt time, but require real travel for dropout protection.
            if (submitted.RightY > short.MinValue) _submittedMotion = true;
            if (_actualAnchor == 0 && timestamp >= _strokeAnchor &&
                submitted.RightY - short.MinValue >= AnchorUnits) _actualAnchor = timestamp;
        }
        else if (_action.Kind == VisionActionKind.ButtonRelease && LastAction is { ActualAnchorTimestamp: 0 } receipt
            && (submitted.Buttons & (ushort)_settings.ShootButton) == 0 && receipt.SessionGeneration == _generation
            && (_latched != 0 || _action.ContinueAfterTriggerRelease && _shot == 0))
        {
            LastAction = LastAttempt = receipt with { ActualStartedTimestamp = timestamp, ActualAnchorTimestamp = timestamp,
                AnchorLatenessMs = Milliseconds((double)timestamp - receipt.AnchorTimestamp),
                EligibleForFeedback = Math.Abs(Milliseconds((double)timestamp - receipt.AnchorTimestamp)) <= _settings.MaximumLatenessMs };
        }
    }

    private void RecordCancelled(string message, long now)
    {
        _cancelled++;
        if (_forecastLimit is { } limit && !message.Contains(limit, StringComparison.Ordinal)) message = limit + " " + message;
        LastAttempt = WithVariation(new(++_receiptId, _generation, _shot, _strokeStart > 0 ? _strokeStart : _shotStarted, _strokeAnchor, now,
            _action.Kind == VisionActionKind.RightStickStroke ? EffectiveStrokeDurationMs : 0,
            _action.AnchorFraction, _action.ConfigurationKey, _runId)
        { TriggerSample = _press.Timestamp == _shotStarted ? _press : null, CorrectionMs = _settings.CorrectionMs, TempoCorrectionMs = _settings.TempoCorrectionMs, Outcome = VisionActionOutcome.Cancelled, CancellationReason = message,
            ActualStartedTimestamp = _actualStrokeStart, ActualAnchorTimestamp = _actualAnchor, StreamTelemetry = StreamTelemetry(now),
            DecoderRecoveryMs = _shotRecoveryMs, StreamDelayAdjustmentMs = _shotDelayMs, StreamDelayChanging = _shotDelayChanging, TimingPing = _shotUsualPing });
    }

    private void CancelAttempt(string message, long now)
    {
        if (_shot != 0) RecordCancelled(message, now);
        _gapStroke = _usingBackup = false;
        bool preserveDown = !_action.ContinueAfterTriggerRelease && !_strokeStarted && _armed && _eligible && _held
            && _action.Kind == VisionActionKind.RightStickStroke && _action.HasAssignedTrigger
            && Milliseconds((double)now - _holdStarted) <= _settings.MaximumShotDurationMs;
        if (_action.ContinueAfterTriggerRelease && _held && _action.Kind == VisionActionKind.ButtonRelease)
            _latched |= (ushort)_settings.ShootButton;
        _shot = _shotStarted = 0;
        _deadline = null;
        if (_strokeStarted) _axisLatched = true;
        _strokeStarted = false;
        _cancelledTriggerHold = _ownsRightStick = preserveDown;
        ClearTransitions();
        _rightX = 0;
        if (preserveDown) _rightY = short.MinValue;
        ResetShotVariation();
        _strokeStart = _strokeAnchor = _upStarted = 0;
        _needsPhysicalRelease = !_action.ContinueAfterTriggerRelease || _held;
        _message = preserveDown ? message + " Holding down until trigger release or timeout." : message;
    }

    private double Milliseconds(double ticks) => ticks * 1000.0 / _frequency;

    // The first representable stick position at or above the requested travel.
    private int AnchorUnits => (int)Math.Ceiling(ushort.MaxValue * _action.AnchorFraction);

    private bool AdvanceStroke(long now, long deadline)
    {
        if (_trainingRecording || !_armed || (!_sourceReady && !(_capturePaused && _gapStroke)) ||
            !_eligible || !TriggerAllowsOutput || _shot == 0
            || Milliseconds((double)now - _lastSampleAt) > 50
            // A forecast already accounts for its target horizon. Enforce the configured
            // freshness bound at stroke start too; a hidden 25 ms cutoff rejected valid
            // forecasts between 30 fps frames without any new negative observation.
            || (!_gapStroke && !_strokeStarted && Milliseconds((double)now - _lastCaptureAt) > _settings.MaximumFrameAgeMs)
            || Milliseconds((double)now - deadline) > _settings.MaximumLatenessMs)
        { _missed++; CancelAttempt("Stick action cancelled: input, capture or scheduler freshness was lost.", now); return true; }
        _strokeStarted = true;
        _downStarted = 0;
        _transitionDeadline = 0;
        double strokeDurationMs = EffectiveStrokeDurationMs;
        double elapsed = Milliseconds((double)now - _strokeStart);
        if (_upStarted != 0 && Milliseconds((double)now - _upStarted) >= Math.Max(2, _shotEndHoldMs))
        {
            short endX = _rightX, endY = _rightY;
            double returnDecayMs = _shotReturnDecayMs;
            _deadline = null; _ownsRightStick = false;
            _needsPhysicalRelease = !_action.ContinueAfterTriggerRelease || _held;
            _axisLatched = _needsPhysicalRelease || !_physicalNeutral;
            _releases++;
            LastAction = LastAttempt = WithVariation(new(++_receiptId, _generation, _shot, _strokeStart, _strokeAnchor, now,
                strokeDurationMs, _action.AnchorFraction, _action.ConfigurationKey, _runId)
            { TriggerSample = _press.Timestamp == _shotStarted ? _press : null, CorrectionMs = _settings.CorrectionMs, TempoCorrectionMs = _settings.TempoCorrectionMs, StreamTelemetry = StreamTelemetry(now), ActualStartedTimestamp = _actualStrokeStart, ActualAnchorTimestamp = _actualAnchor,
                DecoderRecoveryMs = _shotRecoveryMs, StreamDelayAdjustmentMs = _shotDelayMs, StreamDelayChanging = _shotDelayChanging, TimingPing = _shotUsualPing,
                ForecastTargetTimestamp = _usingBackup ? null : _forecastTarget,
                AnchorLatenessMs = _actualAnchor > 0 ? Milliseconds((double)_actualAnchor - _strokeAnchor) : null,
                UsedCaptureGapTiming = _gapStroke, UsedTimingBackup = _usingBackup,
                EligibleForFeedback = !_gapStroke && !_usingBackup && _actualAnchor > 0 &&
                    Math.Abs(Milliseconds((double)_actualAnchor - _strokeAnchor)) <= _settings.MaximumLatenessMs });
            _gapStroke = _usingBackup = false;
            _strokeStarted = false; _shot = _shotStarted = _upStarted = 0;
            ResetShotVariation();
            _shotReturnDecayMs = returnDecayMs;
            BeginReturnDecay(now, endX, endY);
            _message = !_needsPhysicalRelease ? ArmedMessage : _action.HasAssignedTrigger
                ? "Stick stroke completed. Release the assigned control before another attempt."
                : "Stick stroke completed. Return the physical stick to neutral before another attempt.";
            return true;
        }
        double rawU = Math.Clamp(elapsed / strokeDurationMs, 0, 1);
        var variation = _action.Variation is { Enabled: true } v ? v : null;
        if (_shotTemplate is null && variation is { MicroTremor: > 0 }) AdvanceTremor(now);
        double phase;
        if (_shotTemplate is { } tpl)
        {
            var (tx, ty) = tpl.Evaluate(rawU);
            phase = _upStarted != 0 || rawU >= 1 ? 1.0 : ty;
            double xFrac = _upStarted != 0 || rawU >= 1 ? tpl.Samples[^1].X : tx;
            _rightX = (short)Math.Clamp(Math.Round(xFrac * short.MaxValue), short.MinValue, short.MaxValue);
        }
        else
        {
            phase = _shotUsePerturbedBezier
                ? VisionControllerAction.EvaluateCurve(VisionStrokeCurve.CubicBezier, rawU, _shotBezierP1X, _shotBezierP2X, _shotBezierP1Y, _shotBezierP2Y)
                : VisionControllerAction.EvaluateCurve(_action.Curve, rawU, _shotBezierP1X, _shotBezierP2X, _shotBezierP1Y, _shotBezierP2Y);
            if (variation is { MicroTremor: > 0 } && rawU > 0 && rawU < 1)
                phase = Math.Clamp(phase + _tremorStateY * variation.MicroTremor * Math.Sin(Math.PI * rawU), 0, 1);
            if (variation is not null && (variation.AxisDriftMax > 0 || variation.MicroTremor > 0))
            {
                double xFrac;
                if (_upStarted != 0 || rawU >= 1)
                {
                    xFrac = _shotAxisEndX + (variation.MicroTremor > 0 ? _tremorStateX * variation.MicroTremor * 0.5 : 0);
                }
                else
                {
                    double s = Math.Pow(Math.Clamp(rawU, 1e-6, 1), Math.Log(0.5) / Math.Log(Math.Clamp(_shotAxisSkew, 0.1, 0.9)));
                    xFrac = _shotAxisStartX * (1 - rawU) + _shotAxisEndX * rawU + _shotAxisDriftPeak * Math.Sin(Math.PI * s)
                        + (variation.MicroTremor > 0 ? _tremorStateX * variation.MicroTremor : 0);
                }
                _rightX = (short)Math.Clamp(Math.Round(xFrac * short.MaxValue), short.MinValue, short.MaxValue);
            }
            else _rightX = 0;
        }
        // Quantization must neither cross the anchor early nor defer a fractional
        // threshold to the following motion sample. A late wake still uses the
        // current phase, never a replay of a missed intermediate position.
        int travel = (int)Math.Round(phase * ushort.MaxValue);
        travel = now < _strokeAnchor ? Math.Min(travel, Math.Max(0, AnchorUnits - 1)) : Math.Max(travel, AnchorUnits);
        _rightY = (short)(short.MinValue + travel);
        if (phase >= 1)
        {
            _upStarted = now;
            // Even a zero configured hold must actually submit the up endpoint
            // before a later report returns neutral; late wakes cannot skip it.
            _deadline = _upStarted + (long)Math.Ceiling(Math.Max(2, _shotEndHoldMs) * _frequency / 1000);
        }
        else
        {
            long next = _strokeStart + (long)Math.Ceiling(Math.Min(elapsed + 2, strokeDurationMs) * _frequency / 1000);
            // Wake at the anchor itself even when it falls between the regular
            // 2 ms output reports. Never schedule another wake in the past.
            _deadline = now < _strokeAnchor ? Math.Min(next, _strokeAnchor) : next;
        }
        _message = elapsed < strokeDurationMs ? "Executing the calibrated stick stroke." : "Completing the calibrated up hold.";
        return true;
    }
}
