using System.Diagnostics;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio;

// UI bindings describe a confirmed native run. Controller arbitration never
// consults the display copy and no tracker is invoked from this task.
internal sealed partial class StudioRuntime
{
    private const uint MotionConfigured = 1u << 11, VirtualHeld = 1u << 12, PolicyFresh = 1u << 13;
    private long _motionRevision;
    private bool _motionStarting;
    private string _motionMessage = "Off";
    private object? _motionDetails;
    private long _motionCaptureTicks;
    private sealed record TerminalProgress(string Id, object Details);
    private TerminalProgress? _terminalProgress;
    private ulong _lastPilotEpoch, _lastPilotOwner;

    internal object AutopilotStatus
    {
        get
        {
            if (!UsesNativeEngine) return Autopilot.Snapshot;
            lock (_sync)
            {
                var binding = Autopilot.Active?.Owner;
                bool asleep = binding?.WirelessRemotePlay == true && _nativeState.Physical.Connected == 0
                    && _nativeState.Motion != 0 && _nativeState.Armed && NativeOutputActive;
                return new { id = binding?.Id, active = binding != null,
                    virtualTriggerHeld = binding != null && (_nativeState.Status & VirtualHeld) != 0,
                    message = asleep
                        ? "Controller disconnected. Autopilot is still running. Press F9 or use Stop All to stop."
                        : _motionMessage,
                    details = binding == null ? null : _motionDetails,
                    terminal = binding == null ? _terminalProgress : null };
            }
        }
    }

    private object NativeMovementStatus
    {
        get
        {
            lock (_sync)
            {
                var binding = Movement.Current;
                return new { id = binding?.Id, enabled = binding != null,
                    held = binding != null && _nativeState.Motion != 0, control = binding?.Control.ToString(),
                    message = binding == null ? "Off" : _motionMessage };
            }
        }
    }

    private void ClearNativeMovementLocked(string message)
    {
        _motionDetails = null;
        _motionCaptureTicks = 0;
        _terminalProgress = null;
        _lastPilotEpoch = _lastPilotOwner = 0;
        _motionMessage = message;
        if (Movement.Current != null) Movement.Configure(null);
        if (Autopilot.Active != null) Autopilot.Stop(message);
    }

    internal void ClearTerminalProgress(string id)
    {
        lock (_sync)
        {
            if (_terminalProgress?.Id != id) return;
            _terminalProgress = null;
            _motionMessage = "Off";
        }
    }

    // At is the capture timestamp attached to this exact policy result.
    // Polling the status again must not make the observation look newer.
    private static object DescribeNativeMotion(PolicyStatus result) => new
    {
        goal = result.ReadGoal(), progress = new[] { result.First, result.Second, result.Third, result.Fourth },
        result.X, result.Y, result.Sequence, captureTicks = result.At, result.Flags,
        pluginStatus = result.ReadDisplay()
    };

    private void StopNativeMovementLocked(string reason)
    {
        _motionRevision++;
        bool active = _motionStarting || Movement.Current != null || Autopilot.Active != null;
        _motionStarting = false;
        if (active) _nativeOwner?.RevokeNow();
        ClearNativeMovementLocked(reason);
    }

    internal void ReleaseNativeMovement(RustEngineSession owner, string reason)
    {
        lock (_sync)
        {
            if (owner != _nativeOwner) return;
            ClearNativeMovementLocked(reason);
        }
    }

    internal void ObserveNativeMovement(RustEngineSession owner, PolicyStatus result)
    {
        lock (_sync)
        {
            if (owner != _nativeOwner || _motionStarting || Movement.Current == null && Autopilot.Active == null) return;
            var s = _nativeState;
            if ((s.Status & MotionConfigured) == 0)
            {
                var pilot = Autopilot.Active?.Owner;
                // The controller can acknowledge a stop between the display's
                // policy read and this lock. Read the final result once more.
                if (pilot != null) result = owner.ReadMovement();
                bool terminal = pilot != null && _lastPilotOwner != 0 && s.Epoch == _lastPilotEpoch &&
                    result.Epoch == _lastPilotEpoch && result.Owner == _lastPilotOwner &&
                    result.At > 0 && Stopwatch.GetElapsedTime(result.At).TotalSeconds is >= 0 and <= 2 &&
                    ((result.Flags & 4) != 0 || (result.Flags & 2) == 0);
                var reason = terminal ? result.ReadMessage() : "";
                ClearNativeMovementLocked(string.IsNullOrEmpty(reason)
                    ? "Movement stopped. Check physical input and fresh gameplay before restarting." : reason);
                if (terminal && (result.Flags & 512) != 0)
                    _terminalProgress = new(pilot!.Id, DescribeNativeMotion(result));
                return;
            }
            if (s.Motion == 0)
            {
                _motionMessage = "Release the activation control, then hold it to track.";
                _motionDetails = null;
                _motionCaptureTicks = 0;
                return;
            }
            if (result.Epoch != s.Epoch || result.Owner != s.Motion || result.At <= _motionCaptureTicks ||
                Stopwatch.GetElapsedTime(result.At).TotalMilliseconds is < 0 or > 500) return;
            _motionCaptureTicks = result.At;
            _motionMessage = result.ReadMessage();
            _motionDetails = DescribeNativeMotion(result);
        }
    }

    internal Task StartNativeHoldAsync(VisionSession capture, VisionMovement.Binding binding, CancellationToken cancellation) =>
        StartNativeMovementAsync(capture, binding, null, null, cancellation);

    internal Task StartNativePilotAsync(VisionSession capture, VisionAutopilot.Binding binding,
        IVisionAutopilotSession session, CancellationToken cancellation) =>
        StartNativeMovementAsync(capture, null, binding, session, cancellation);

    private async Task StartNativeMovementAsync(VisionSession capture, VisionMovement.Binding? hold,
        VisionAutopilot.Binding? pilot, IVisionAutopilotSession? session, CancellationToken cancellation)
    {
        bool offline = pilot != null;
        if (offline != (session != null) || offline == (hold != null))
            throw new ArgumentException("Choose exactly one movement mode.");
        var implementation = (offline ? (object)pilot!.Plugin : hold!.Plugin) as IVisionGamePlugin
            ?? throw new InvalidOperationException("Install a game policy with a native implementation.");
        var selection = new EngineMovement(implementation, offline ? pilot!.Settings : hold!.Settings,
            hold?.Control ?? 0, session);
        RustEngineSession owner;
        long revision;
        lock (_sync)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_motionStarting) throw new InvalidOperationException("A movement change is already pending.");
            if (!UsesNativeEngine || _nativeOwner is not { HasCapture: true } engine)
                throw new InvalidOperationException("Wait for native gameplay capture.");
            ValidateMotionLocked(hold, offline);
            owner = engine;
            _motionStarting = true;
            revision = ++_motionRevision;
        }
        bool accepted = false, requested = false, wireless = false, arming = false;
        ulong epoch = 0, requestedAfter = 0;
        try
        {
            await capture.StageMovementAsync(selection, pilot?.Models ?? hold!.Plugin.MovementModels,
                pilot?.ModelRoot ?? hold!.Root, cancellation).ConfigureAwait(false);
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start).TotalSeconds < 5)
            {
                await Task.Delay(20, cancellation).ConfigureAwait(false);
                lock (_sync)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var s = _nativeState;
                    if (revision != _motionRevision || owner != _nativeOwner || !owner.HasCapture ||
                        !NativeOutputActive || epoch != 0 && s.Epoch != epoch)
                        throw new InvalidOperationException("Controller ownership changed while starting movement.");
                    if (owner.CurrentModels?.Error is { } failure) throw new InvalidOperationException(failure);
                    if (requested)
                    {
                        if (s.Sequence <= requestedAfter || (s.Status & MotionConfigured) == 0 || offline && s.Motion == 0)
                            continue;
                        ClearNativeMovementLocked("Movement enabled.");
                        if (pilot != null)
                        {
                            _lastPilotEpoch = s.Epoch;
                            _lastPilotOwner = s.Motion;
                            Autopilot.Start(pilot with { Actions = null, Deadzone = _stickDeadzone, WirelessRemotePlay = wireless },
                                session!, Stopwatch.GetTimestamp());
                            _motionMessage = "Autopilot active. Move a physical control or press F9 to stop.";
                        }
                        else
                        {
                            Movement.Configure(hold);
                            _motionMessage = "Release the activation control, then hold it to track.";
                        }
                        accepted = true;
                        return;
                    }
                    if (_latest?.Input is not { IsConnected: true } input ||
                        _inPlayerMenu || _latestInputSampleTicks <= start || (s.Status & PolicyFresh) == 0 ||
                        (s.Status & (8 | 16 | 32 | 64 | 256 | 512 | MotionConfigured)) != 8 ||
                        offline && !s.ProviderReady) continue;
                    ValidateMotionLocked(hold, offline);
                    if (VisionAutopilot.ActiveControl(input.State, input.HeldPaddles | input.PressedPaddles, _stickDeadzone) != null)
                    {
                        if (arming) throw new InvalidOperationException("Physical input cancelled Autopilot startup.");
                        continue;
                    }
                    epoch = s.Epoch;
                    if (offline && !s.Armed)
                    {
                        if (!arming && !NativeArmLocked(true, autopilot: true))
                            throw new InvalidOperationException(_nativeBlocker ?? "Controller could not arm.");
                        arming = true;
                        continue;
                    }
                    wireless = offline && owner.Destination == EngineRoute.Remote && !owner.Settings.CoPilot.Enabled &&
                        input.Device is { Transport: "Wireless adapter" };
                    if (!owner.TryCommand(epoch, offline ? EngineCommand.OfflineMovement : EngineCommand.HoldMovement,
                            offline ? (wireless ? 1ul : 0ul) : (uint)hold!.Control))
                        throw new InvalidOperationException("The controller rejected the movement request.");
                    requested = true;
                    requestedAfter = s.Sequence;
                }
            }
            throw new InvalidOperationException("Movement did not start. Close the menu, release all controls and wait for fresh gameplay.");
        }
        finally
        {
            lock (_sync)
            {
                if (revision == _motionRevision)
                {
                    _motionStarting = false;
                    if (!accepted && owner == _nativeOwner && (arming || requested)) owner.RevokeNow();
                }
            }
        }
    }

    private void ValidateMotionLocked(VisionMovement.Binding? hold, bool offline)
    {
        RequireTrainingStoppedLocked("enabling movement");
        if (_nativeOwner?.CurrentModels?.Error is { } failure) throw new InvalidOperationException(failure);
        if (_luaCalibrationControl.HasValue || _luaCalibrationPickupAt != 0)
            throw new InvalidOperationException("End the calibration trial before starting movement.");
        if (VisionArmBlockerLocked(offline) is { } error) throw new InvalidOperationException(error);
        if (hold != null) ValidateHoldLocked(hold);
    }
}
