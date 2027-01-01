using System.Diagnostics;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio;

internal sealed partial class StudioRuntime
{
    private EnginePhysicalTake? _nativeTake, _nativeStrokes;
    private StrokeCaptureStatus? _nativeStrokeResults;
    private bool _pendingStrokes, _takeHasInput;
    private CancellationTokenSource? _pendingTake;
    private bool _startingTake => _pendingTake is not null;
    private int _takeElapsed;
    private long _takeRequest, _takeRefresh;
    private uint _trialId;
    private long _trialRequest, _trialReceipt;
    private bool RecordingLocked => _recorder is not null || _startingTake || _nativeTake is not null || _nativeStrokes is not null;

    internal async Task StartRecordingAsync(RecordingChannels channels, CancellationToken cancellation = default)
    {
        if (!UsesNativeEngine) { StartRecording(channels); return; }
        await BeginNativeTakeAsync(false, (owner, epoch, token) => owner.RecordInputAsync(channels, epoch, token), cancellation);
    }

    internal async Task<object> StartStrokeCaptureAsync(bool verified, int target, int existing,
        int seconds, string profileId, CancellationToken cancellation)
    {
        if (!UsesNativeEngine) return StartStrokeCapture(verified, target, existing, seconds, profileId);
        await BeginNativeTakeAsync(true, (owner, epoch, token) => owner.RecordStrokesAsync(verified, target, existing,
            seconds, profileId, epoch, token), cancellation);
        return StrokeCaptureSnapshot();
    }

    private async Task BeginNativeTakeAsync(bool strokes,
        Func<RustEngineSession, ulong, CancellationToken, Task<EnginePhysicalTake>> begin, CancellationToken cancellation)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stop.Token);
        long ticket, route;
        ulong device;
        lock (_sync)
        {
            request.Token.ThrowIfCancellationRequested();
            RequireTrainingStoppedLocked("starting manual capture");
            if (RecordingLocked || _voiceCommands.Enabled || _navigation.Enabled || _latest?.Input.IsConnected != true)
                throw new InvalidOperationException("Connect a controller and finish recording, voice commands and navigation first.");
            if (_pending is not null) throw new InvalidOperationException("Save or discard the last recording first.");
            if (strokes && _nativeState.Armed) throw new InvalidOperationException("Disarm assistance before capturing flicks.");
            InvalidateVisionLocked("Manual recording started. Automatic release is off.");
            ticket = ++_takeRequest;
            route = _routeRevision;
            device = _nativeState.Physical.DeviceEpoch;
            _pendingTake = request;
            _pendingStrokes = strokes;
            _takeHasInput = false;
            _takeElapsed = 0;
            _recordingNote = null;
        }
        EnginePhysicalTake? take = null;
        try
        {
            var owner = await RequireNativeEngineAsync(request.Token).ConfigureAwait(false);
            // A revoke cancels any prior automatic action. Wait for the native
            // neutral gate without requiring a dispatcher callback or synthetic sample.
            long began = Stopwatch.GetTimestamp();
            ulong epoch;
            while (true)
            {
                request.Token.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(began).TotalMilliseconds >= 500)
                    throw new InvalidOperationException("Release the controller controls before starting manual capture.");
                var state = owner.Read(0, [], out _);
                if (state.Failed || state.Physical.DeviceEpoch != device || state.Physical.Connected == 0)
                    throw new InvalidOperationException("The physical controller changed while starting manual capture.");
                if (state.Physical.At > began && (state.Status & 8) != 0 && !state.Armed)
                {
                    epoch = state.Epoch;
                    break;
                }
                await Task.Delay(15, request.Token).ConfigureAwait(false);
            }
            request.Token.ThrowIfCancellationRequested();
            take = await begin(owner, epoch, request.Token).ConfigureAwait(false);
            lock (_sync)
            {
                request.Token.ThrowIfCancellationRequested();
                if (ticket != _takeRequest || owner != _nativeOwner || route != _routeRevision
                    || owner.Read(0, [], out _).Epoch != epoch)
                    throw new OperationCanceledException("The controller session changed.");
                _pendingTake = null;
                if (strokes)
                {
                    _nativeStrokes = take;
                    _nativeStrokeResults = null;
                }
                else _nativeTake = take;
                _takeRefresh = 0;
                take = null;
            }
        }
        finally
        {
            lock (_sync)
            {
                if (ticket == _takeRequest) _pendingTake = null;
            }
            if (take is not null)
            {
                try { _ = take.Read(true); }
                catch (Exception error) { Trace.TraceWarning("Closing superseded capture. {0}", error.GetType().Name); }
            }
        }
    }

    // Stop can arrive while the native grant is in flight. Invalidate that
    // ticket before signalling cancellation, without affecting the other mode.
    private void CancelPendingTakeLocked(bool? strokes = null)
    {
        if (_pendingTake is not { } pending || strokes.HasValue && strokes.Value != _pendingStrokes) return;
        _takeRequest++;
        _pendingTake = null;
        pending.Cancel();
        _nativeOwner?.RevokeNow();
    }

    private void CancelNativeTakeLocked()
    {
        CancelPendingTakeLocked();
        var take = _nativeTake ?? _nativeStrokes;
        if (take is null) return;
        _nativeTake = _nativeStrokes = null;
        _recordingNote = "Manual recording cancelled because controller ownership changed.";
        if (_nativeStrokeResults is { } status) _nativeStrokeResults = status with { Active = false, Message = _recordingNote };
        _nativeOwner?.RevokeNow();
        _ = Task.Run(() =>
        {
            try { _ = take.Read(true); }
            catch (Exception error) { Trace.TraceWarning("Closing manual capture. {0}", error.GetType().Name); }
        });
    }

    private void FinishNativeInputLocked()
    {
        CancelPendingTakeLocked(strokes: false);
        if (_nativeTake is not { } take) return;
        _nativeTake = null;
        try
        {
            _pending = take.FinishInput();
            _recordingNote = _pending is null ? "No input was captured. Move an included control and try again." : null;
        }
        catch (Exception error) { _recordingNote = error.Message; }
    }

    private StrokeCaptureStatus NativeStrokesLocked(bool stop = false, bool clear = false)
    {
        if (stop || clear) CancelPendingTakeLocked(strokes: true);
        if (_nativeStrokes is { } strokes)
        {
            try
            {
                var status = strokes.Strokes(stop || clear);
                if (status.Phase is not null) _nativeStrokeResults = status;
                if (stop || clear || !status.Active) _nativeStrokes = null;
            }
            catch (Exception error)
            {
                _nativeStrokes = null;
                _nativeStrokeResults = (_nativeStrokeResults ?? _strokeCapture.Status(Stopwatch.GetTimestamp())) with
                    { Active = false, Message = error.Message };
            }
        }
        if (clear) _nativeStrokeResults = null;
        return _nativeStrokeResults ?? _strokeCapture.Status(Stopwatch.GetTimestamp());
    }

    private void StartNativeTrialLocked(ControlId control, int duration, int delay)
    {
        var owner = _nativeOwner ?? throw new InvalidOperationException("Wait for controller startup.");
        _trialId = (_trialId % 0x7FFFF) + 1;
        var value = (ulong)_trialId << 45 | (ulong)(uint)delay << 31 | (ulong)(uint)duration << 22 | (uint)control;
        owner.Command(EngineCommand.Trial, value);
        _trialRequest = Stopwatch.GetTimestamp();
        _lastLuaCalibrationAction = null;
    }

    private void ObserveNativePracticeLocked(RustEngineSession owner, EngineSnapshot s, ScriptTelemetry scripts)
    {
        if (_nativeTake is { } take && Environment.TickCount64 >= _takeRefresh)
        {
            _takeRefresh = Environment.TickCount64 + 100;
            try
            {
                var data = take.Read();
                _takeHasInput = data.TryGetProperty("hasInput", out var input) && input.GetBoolean();
                _takeElapsed = data.TryGetProperty("elapsedMs", out var elapsed) ? elapsed.GetInt32() : 0;
                if (data.TryGetProperty("finished", out var done) && done.GetBoolean()) FinishNativeInputLocked();
            }
            catch (Exception error) { CancelNativeTakeLocked(); _recordingNote = error.Message; }
        }
        if (_trialRequest == 0)
        {
            if (_lastLuaCalibrationAction is not null && (s.TrialKey != _trialId || s.TrialPhase != 3 || scripts.Latest.Control != 0))
            {
                _lastLuaCalibrationAction = null;
                _luaCalibrationMessage = "The controller changed. Complete a new trial before saving.";
            }
            return;
        }
        if (s.TrialKey != _trialId)
        {
            if (Stopwatch.GetElapsedTime(_trialRequest).TotalMilliseconds < 500) return;
            owner.RevokeNow();
        }
        uint phase = s.TrialKey == _trialId ? s.TrialPhase : 5u;
        if (phase is 1 or 2) { _luaCalibrationRunning = phase == 2; return; }
        _trialRequest = 0;
        if (phase == 3 && _luaCalibrationControl is { } control && s.TrialEnded >= s.TrialStarted && s.TrialStarted > 0)
        {
            long ToMs(long at) => Math.Max(0, s.NowMs - (long)((s.At - at) * 1000d / Stopwatch.Frequency));
            _lastLuaCalibrationAction = new(++_trialReceipt, owner.RunId, _luaCalibrationKey, _visionProfile.Id, control,
                _luaCalibrationScript, _luaCalibrationHash, ToMs(s.TrialStarted), ToMs(s.TrialEnded));
            _luaCalibrationMessage = "Complete scripted replay delivered. Save the result to adjust its timing.";
        }
        else
        {
            _lastLuaCalibrationAction = null;
            _luaCalibrationMessage = phase == 4 ? "Preparation input sent. Check the result before starting a trial."
                : "Trial stopped. Check the controller, release all controls, and try again.";
        }
        _luaCalibrationControl = _luaCalibrationTrigger = null;
        _luaCalibrationPickupAt = 0;
        _luaCalibrationRunning = false;
    }
}
