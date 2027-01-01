using System.Diagnostics;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio;

internal sealed partial class StudioRuntime
{
    private string? _nativeBlocker;
    private long _activityVersion, _pulseOffset;
    private ulong _previousPulses;
    private Guid _previousController;
    private ulong _previousDeviceEpoch;

    private void PublishNativeLocked(RustEngineSession current, EngineSnapshot state, ScriptTelemetry scripts,
        EngineEvent[] events, int count)
    {
        var profile = current.Settings;
        var p = state.Physical;
        bool first = (state.Connected & 1) != 0, second = (state.Connected & 2) != 0;
        if (p.DeviceEpoch != _previousDeviceEpoch || _previousController != profile.PrimaryContainer ||
            _nativeState.Generation != state.Generation)
        {
            _activityVersion++;
            _previousController = profile.PrimaryContainer;
            _previousDeviceEpoch = p.DeviceEpoch;
            _pulseOffset += (long)_previousPulses;
            _previousPulses = 0;
        }
        if (_navEpoch != state.NavigationGeneration)
        {
            _navRevision++;
            _navEpoch = state.NavigationGeneration;
            _navEdges.Clear();
            _navSequence = 0;
        }
        for (int i = 0; i < count; i++)
        {
            ref readonly var e = ref events[i];
            if (e.Sequence <= _eventSequence) continue;
            _eventSequence = e.Sequence;
            if (e.Kind == 1 && e.Epoch == _navEpoch && e.Id > _navSequence && e.Value <= 1)
            {
                if (_navEdges.Count == 32) _navEdges.Dequeue();
                _navSequence = e.Id;
                long when = state.NowMs - (long)(1000.0 * (state.At - e.At) / Stopwatch.Frequency);
                _navEdges.Enqueue(new((long)e.Id, Math.Max(0, when), (SwitchNavigationAction)e.Value));
            }
            else if (e.Kind == 2 && e.Epoch == state.Epoch && e.Value is >= 1 and <= 6 &&
                e.At > 0 && Stopwatch.GetElapsedTime(e.At).TotalMilliseconds < 500)
                _playerNavigation?.Forward((PlayerCommand)(e.Value - 1));
        }
        if (p.At > 0) Volatile.Write(ref _latestInputSampleTicks, p.At);
        bool elite = profile.Primary?.IsElite == true;
        var sample = new ControllerSample(p.Connected != 0, p.Pad.Value, "Native physical input",
            profile.Primary?.Id ?? "", elite && first, elite ? "Native paddles" : "",
            (PaddleButtons)p.Held, (PaddleButtons)p.Taps, _activityVersion)
        {
            Device = first ? profile.Primary : second ? profile.Companion : null,
            Devices = Catalog.Devices,
            Container = first ? profile.PrimaryContainer : Guid.Empty,
            CompanionContainer = second ? profile.CompanionContainer : Guid.Empty,
            PrimaryConnected = first, CompanionConnected = second,
            CompanionDeviceId = profile.Companion?.Id ?? "",
            NavigationConnected = first, SupportsBackgroundInput = p.Connected != 0
        };
        var lua = scripts.Latest;
        var macro = new MacroStatus((ScriptKind)lua.Kind, lua.Control == 0 ? null : (ControlId)lua.Control,
            (lua.Flags & 1) != 0, (int)lua.Phase, (int)lua.Elapsed, (int)lua.Duration, null,
            Error: lua.Failed == 0 ? null : "A native script stopped. Check its source and execution budget.");
        _nativeState = state;
        _scriptState = scripts;
        _inPlayerMenu = (state.Status & 16) != 0;
        _navigationNeedsNeutral = _inputNeedsNeutral = (state.Status & 8) == 0;
        bool live = NativeOutputActive;
        _outputStatus = live ? current.Destination == EngineRoute.Remote ? "Connected to Xbox." : "Connected to the virtual controller."
            : _requestedRoute == EngineRoute.Observe ? "Controller output off." : "Waiting for the controller destination.";
        _previousPulses = state.PaddlePulses;
        Volatile.Write(ref _latest, new(sample, state.Output.Value, live, _outputStatus, macro,
            state.PollMeanMs, state.PollP95Ms, state.PollP99Ms, _pulseOffset + (long)state.PaddlePulses,
            (PaddleButtons)state.LastPaddles, state.Visible));
        PublishAttemptLocked(current, state);
        ObserveNativePracticeLocked(current, state, scripts);
    }

    private void PublishAttemptLocked(RustEngineSession owner, EngineSnapshot s)
    {
        if (s.Receipt == 0 || s.Completed <= 0 || (s.Outcome & 3) == 0 ||
            _lastNativeAttempt?.ShotToken == (long)s.Receipt) return;
        bool cancelled = (s.Outcome & 2) != 0;
        var attempt = new VisionActionReceipt(++_nextAttempt, (long)s.Generation, (long)s.Receipt,
            s.ReceiptStart, s.Scheduled, s.Completed, s.DurationMs, s.Fraction,
            owner.Settings.Action.ConfigurationKey ?? "", owner.RunId)
        {
            Outcome = cancelled ? VisionActionOutcome.Cancelled : VisionActionOutcome.Completed,
            CancellationReason = cancelled ? "Native output was cancelled." : null,
            ActualStartedTimestamp = s.ActualStart, ActualAnchorTimestamp = s.Actual,
            AnchorLatenessMs = s.Actual > 0 && s.Scheduled > 0 ? (s.Actual - s.Scheduled) * 1000.0 / Stopwatch.Frequency : null,
            EligibleForFeedback = (s.Outcome & 8) != 0, UsedTimingBackup = (s.Outcome & 4) != 0,
            UsedCaptureGapTiming = (s.More & 1) != 0, DecoderRecoveryMs = s.RecoveryMs,
            ForecastTargetTimestamp = s.Target > 0 ? s.Target : null, StreamDelayAdjustmentMs = s.AdjustmentMs,
            StreamDelayChanging = (s.More & 4) != 0, CorrectionMs = s.CorrectionMs, TempoCorrectionMs = s.TempoMs,
            AppliedTimingJitterMs = s.Jitter, AppliedTempoJitterMs = s.TempoJitter, AppliedAxisDrift = s.Drift,
            AppliedCurve = (VisionStrokeCurve)s.Curve, AppliedContextLoad = s.Context, IsJitterOutlier = (s.More & 2) != 0,
            AppliedEndHoldMs = s.EndMs
        };
        if (_attempts.Count == 64) _attempts.Dequeue();
        _attempts.Enqueue(attempt);
        _lastNativeAttempt = attempt;
        if (!cancelled) _lastNativeAction = attempt;
    }

    internal void ObserveNativeVision(RustEngineSession owner, VisionSnapshot value)
    {
        lock (_sync) if (owner == _nativeOwner) _captureState = value;
    }

    private VisionStatusSnapshot NativeVisionStatusLocked()
    {
        var s = _nativeState;
        var analysisError = _nativeOwner?.CurrentModels?.Error;
        bool ready = analysisError == null && s.ProviderReady && _nativeOwner?.HasCapture == true;
        bool armed = ready && s.Armed && NativeOutputActive;
        var phase = !ready ? VisionRunState.Disabled : !armed ? VisionRunState.Observing :
            s.Deadline > 0 ? VisionRunState.ReleaseScheduled :
            s.Receipt != 0 && s.Token == s.Receipt ? VisionRunState.ReleasedLatched :
            s.Token > 0 ? VisionRunState.TrackingShot : VisionRunState.Ready;
        string message = _nativeError ?? analysisError ?? (armed ? "Native assistance is on." :
            _nativeBlocker ?? (ready ? "Ready. Assistance is off." : "Waiting for fresh video evidence."));
        return new(phase, armed, ready, message, _requestedGeneration, (long)s.Token, s.Started,
            (s.Status & 32768) != 0, s.Deadline > 0 ? s.Deadline : null, _captureState.Confidence,
            _captureState.UncertaintyMs, (long)s.Accepted, (long)s.Rejected, (long)s.Releases, (long)s.Missed)
        {
            HoldingCancelledTriggerShot = (s.Status & 16384) != 0, CancelledAttempts = (long)s.Cancelled
        };
    }

    private bool NativeArmLocked(bool armed, bool autopilot = false)
    {
        _nativeBlocker = null;
        if (!armed)
        {
            _nativeOwner?.RevokeNow();
            _nativeState.Status &= ~4u;
            _nativeBlocker = "Assistance is off.";
            return true;
        }
        // The provider may still have fresh frames from before a failed model change.
        if (_nativeOwner?.CurrentModels?.Error != null) return false;
        _nativeBlocker = VisionArmBlockerLocked(autopilot);
        if (_nativeBlocker is null && (!_nativeState.ProviderReady || _nativeOwner?.HasCapture != true))
            _nativeBlocker = "Wait for live video and the configured model before enabling assistance.";
        if (_nativeBlocker is not null) return false;
        if (_nativeOwner?.TryCommand(_nativeState.Epoch, EngineCommand.Arm, 1) != true)
        {
            _nativeBlocker = "The controller changed. Release the controls and try again.";
            return false;
        }
        return true;
    }

    internal async Task WaitForNativeOutputAsync(CancellationToken cancellation, NativeOutputRequest? requested = null)
    {
        if (!UsesNativeEngine) return;
        NativeOutputRequest request;
        lock (_sync) request = requested ?? CurrentOutputRequestLocked;
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (_stop.IsCancellationRequested || request != CurrentOutputRequestLocked)
                    throw new OperationCanceledException("The controller output request was superseded.");
                if (_nativeError is { } error) throw new InvalidOperationException(error);
                if (_requestedRoute == EngineRoute.Observe)
                    throw new InvalidOperationException("Connect controller output before enabling assistance.");
                if (NativeOutputActive) return;
            }
            if (Stopwatch.GetElapsedTime(start).TotalSeconds > 8)
                throw new InvalidOperationException("The native controller did not reconnect. Check the selected output.");
            await Task.Delay(35, cancellation).ConfigureAwait(false);
        }
    }

    internal async Task WaitForNativeArmAsync(CancellationToken cancellation)
    {
        if (!UsesNativeEngine) return;
        long revision;
        lock (_sync) revision = _requestedGeneration;
        var start = Stopwatch.GetTimestamp();
        bool confirmed = false;
        try
        {
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 500)
            {
                cancellation.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    if (_requestedGeneration != revision || !NativeOutputActive || _nativeOwner?.HasCapture != true) break;
                    if (_nativeOwner?.CurrentModels?.Error is { } error)
                        throw new InvalidOperationException(error);
                    if (_nativeState.Armed) { confirmed = true; return; }
                }
                await Task.Delay(15, cancellation).ConfigureAwait(false);
            }
            throw new InvalidOperationException("The native controller did not arm. Release all controls and check the capture source.");
        }
        finally
        {
            lock (_sync) if (!confirmed && _requestedGeneration == revision) NativeArmLocked(false);
        }
    }
}
