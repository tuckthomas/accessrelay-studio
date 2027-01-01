using System.Diagnostics;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;
using AccessRelayStudio.RemotePlay;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio;

internal sealed partial class StudioRuntime
{
    private static long _generations;
    private readonly SemaphoreSlim _nativeChanged = new(0, 1);
    private TaskCompletionSource<RustEngineSession> _nativeReady = NewNativeWaiter();
    private static TaskCompletionSource<RustEngineSession> NewNativeWaiter() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _requestedGeneration = Interlocked.Increment(ref _generations);
    private RustEngineSession? _nativeOwner;
    private RustMediaPeer? _nativePeer;
    private EngineRoute _requestedRoute;
    private long _routeRevision;
    private EngineSnapshot _nativeState;
    private ScriptTelemetry _scriptState;
    private bool _nativeDetach, _refreshDevices = true;
    private string? _nativeError;
    private ulong _eventSequence, _navSequence, _navEpoch;
    private long _navRevision;
    private int _menuToSend = -1;
    private long _nextCue;
    private readonly Queue<SwitchNavigationEvent> _navEdges = new(32);
    private readonly Queue<VisionActionReceipt> _attempts = new(64);
    private VisionActionReceipt? _lastNativeAttempt, _lastNativeAction;
    private long _nextAttempt;
    private VisionSnapshot _captureState;

    internal static bool Experimental => AppContext.TryGetSwitch("AccessRelayStudio.Experimental", out bool on) && on;
    internal bool UsesNativeEngine => _input is NativeInputCatalog;
    private NativeInputCatalog Catalog => (NativeInputCatalog)_input;
    internal RustEngineSession? NativeEngine => Volatile.Read(ref _nativeOwner);
    // Report an observed worker, not the chosen channel or an in-progress open.
    internal string? ActiveControllerEngine
    {
        get
        {
            if (!UsesNativeEngine) return "managed";
            lock (_sync)
                return _nativeOwner is { } owner && owner.Generation == (ulong)_requestedGeneration &&
                    _nativeState.Generation == owner.Generation && _nativeState.Sequence != 0 && !_nativeState.Failed
                    ? "rust" : null;
        }
    }
    internal bool SwitchesConnected => UsesNativeEngine ? (NativeStatus.Connected & 4) != 0 : Switches?.Connected == true;
    internal bool SwitchesEnabled => UsesNativeEngine ? Catalog.Keys.Enabled : Switches?.Enabled == true;
    internal string? NativeFailure { get { lock (_sync) return _nativeError; } }
    internal RustMediaPeer? NativePeer { get { lock (_sync) return _nativePeer; } }
    internal EngineSnapshot NativeStatus { get { lock (_sync) return _nativeState; } }
    internal ScriptTelemetry NativeScripts { get { lock (_sync) return _scriptState; } }
    private bool NativeOutputActive => _nativeState.Live && _nativeState.RouteReady && !_nativeState.Failed &&
        _requestedRoute != EngineRoute.Observe && !_nativeDetach && _nativeOwner?.Destination == _requestedRoute;
    internal Task<RustEngineSession> RequireNativeEngineAsync(CancellationToken cancellation = default)
    {
        lock (_sync)
        {
            if (!UsesNativeEngine) throw new InvalidOperationException("Start Experimental to use native control.");
            _stop.Token.ThrowIfCancellationRequested();
            if (_nativeError is { } failure) throw new InvalidOperationException(failure);
            return _nativeReady.Task.WaitAsync(cancellation);
        }
    }

    private void NotifyNativeLocked()
    {
        if (_nativeChanged.CurrentCount == 0) _nativeChanged.Release();
    }

    private void RetireNativeOwnerLocked(string reason)
    {
        // A retiring vision session can no longer release its own binding once
        // the owner changes. Revoke active and pending movement while it still can.
        if (_motionStarting || Movement.Current != null || Autopilot.Active != null)
            StopNativeMovementLocked(reason);
        _nativeOwner?.Interrupt();
        Volatile.Write(ref _nativeOwner, null);
        _nativeState = default;
        _scriptState = default;
        _captureState = default;
    }

    private void RestartNativeLocked()
    {
        if (!UsesNativeEngine || _stop.IsCancellationRequested) return;
        _requestedGeneration = Interlocked.Increment(ref _generations);
        _nativeError = null;
        CancelNativeTakeLocked();
        CancelLuaCalibrationLocked("Controller configuration changed.");
        ResetVoiceCommandsLocked("Controller configuration changed.");
        _nativeReady.TrySetCanceled();
        _nativeReady = NewNativeWaiter();
        RetireNativeOwnerLocked("Controller configuration changed.");
        _nativeDetach = false;
        _eventSequence = _navSequence = _navEpoch = 0;
        _navEdges.Clear();
        _navRevision++;
        _attempts.Clear();
        _lastNativeAction = _lastNativeAttempt = null;
        _menuToSend = _playerNavigation?.View ?? 0;
        _latest = _latest is { } previous ? previous with { Output = default, OutputActive = false, OutputStatus = "Updating controller settings…" } : null;
        NotifyNativeLocked();
    }

    internal void RefreshNativeDevices()
    {
        if (!UsesNativeEngine) return;
        lock (_sync) { _refreshDevices = true; NotifyNativeLocked(); }
    }

    internal void SelectNativePeer(RustMediaPeer? peer)
    {
        lock (_sync)
        {
            if (!UsesNativeEngine || ReferenceEquals(_nativePeer, peer)) return;
            _nativePeer = peer;
            if (_requestedRoute != EngineRoute.Observe) _requestedRoute = peer is null ? EngineRoute.Local : EngineRoute.Remote;
            InvalidateVisionLocked("The controller destination changed. Re-enable assistance when connected.");
            RestartNativeLocked();
        }
    }

    internal readonly record struct NativeOutputRequest(long Generation, long Revision);
    private NativeOutputRequest CurrentOutputRequestLocked => new(_requestedGeneration, _routeRevision);

    internal bool OwnsNativeOutputRequest(NativeOutputRequest request)
    {
        lock (_sync)
            return !_stop.IsCancellationRequested && _requestedRoute != EngineRoute.Observe && request == CurrentOutputRequestLocked;
    }

    internal NativeOutputRequest RequestNativeOutput(RustMediaPeer? peer, EngineRoute route)
    {
        lock (_sync)
        {
            if (!UsesNativeEngine || _stop.IsCancellationRequested) return default;
            if (_requestedRoute != route || route == EngineRoute.Observe && _nativeState.Live)
            {
                _routeRevision++;
                _nativeDetach = true;
                _nativeState.Status &= ~15u;
                _nativeState.Output = default;
                _nativeOwner?.MuteNow();
            }
            _requestedRoute = route;
            if (!ReferenceEquals(_nativePeer, peer)) SelectNativePeer(peer);
            else if (_nativeError is not null && route != EngineRoute.Observe) RestartNativeLocked();
            NotifyNativeLocked();
            return CurrentOutputRequestLocked;
        }
    }

    private EngineSettings CaptureNativeConfiguration()
    {
        var (primary, first) = Catalog.Primary;
        var (companion, second) = Catalog.Companion;
        return new(_requestedGeneration, _visionProfile with { ScriptsEnabled = _engine.ScriptsEnabled },
            _vision.Settings, _baseVisionAction, _stickDeadzone, Catalog.Feedback, Catalog.Navigation, Catalog.Keys,
            Catalog.CoPilotSettings, primary, first, companion, second, Editor: Catalog.Editor);
    }

    private void NativeMenuChanged(int mode)
    {
        lock (_sync) { _menuToSend = mode; NotifyNativeLocked(); }
    }

    // This task reads status at desktop cadence. No timing, polling, controller
    // output, recognition, recording or frame decision depends on its execution.
    private async Task RunNativeDesktopAsync()
    {
        RustEngineSession? current = null;
        var events = new EngineEvent[128];
        CancellationToken stop = _stop.Token;
        long discoveryAt = 0, failed = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                long revision;
                bool discover;
                lock (_sync)
                {
                    discover = _refreshDevices || Environment.TickCount64 >= discoveryAt;
                    _refreshDevices = false;
                    revision = _requestedGeneration;
                }
                try
                {
                    if (discover)
                    {
                        discoveryAt = Environment.TickCount64 + (Latest?.Input.IsConnected == true ? 10000 : 1800);
                        try
                        {
                            var choices = Catalog.Discover();
                            lock (_sync)
                            {
                                Catalog.Publish(choices);
                                // Keep the verified binding during sleep, focus changes and hot-plug.
                                // Never silently transfer a live controller to a different container.
                                if (current is not null && current.Settings.Primary is null && Catalog.Primary.Device is not null
                                    && _requestedGeneration == revision && !_visionTrainingRecording && !current.HasCapture)
                                    RestartNativeLocked();
                                revision = _requestedGeneration;
                            }
                        }
                        catch (Exception error) { Trace.TraceWarning("Controller inventory unavailable. {0}", error.GetType().Name); }
                    }
                    if (current is not null && current.Generation != (ulong)revision)
                    {
                        var previous = current;
                        current = null;
                        await previous.DisposeAsync().ConfigureAwait(false);
                    }
                    if (current is null && failed != revision)
                    {
                        EngineSettings settings;
                        RustMediaPeer? peer;
                        lock (_sync)
                        {
                            if (revision != _requestedGeneration) continue;
                            settings = CaptureNativeConfiguration();
                            peer = _nativePeer;
                        }
                        current = await RustEngineSession.OpenAsync(settings, peer, null, exclusive: true, stop).ConfigureAwait(false);
                        lock (_sync)
                        {
                            if (revision != _requestedGeneration) continue;
                            // Stop All can run while OpenAsync is preparing a profile.
                            if (!_engine.ScriptsEnabled && settings.Profile.ScriptsEnabled)
                                current.DisableScriptsNow();
                            Volatile.Write(ref _nativeOwner, current);
                            _menuToSend = _playerNavigation?.View ?? 0;
                        }
                    }
                    if (current is not null)
                    {
                        EngineRoute route;
                        long routeRevision;
                        bool change;
                        lock (_sync)
                        {
                            if (revision != _requestedGeneration) continue;
                            route = _requestedRoute;
                            routeRevision = _routeRevision;
                            change = _nativeDetach || current.Destination != route;
                            if (change)
                            {
                                _nativeDetach = true;
                                current.MuteNow();
                            }
                        }
                        if (change)
                        {
                            await current.ChangeRouteAsync(EngineRoute.Observe, stop).ConfigureAwait(false);
                            lock (_sync) if (routeRevision != _routeRevision || revision != _requestedGeneration) continue;
                            await current.ChangeRouteAsync(route, stop).ConfigureAwait(false);
                            lock (_sync)
                            {
                                // A stop or a stop/start pair during provisioning
                                // must win over completion of an older exchange.
                                if (stop.IsCancellationRequested || routeRevision != _routeRevision
                                    || revision != _requestedGeneration || _nativeOwner != current) continue;
                                current.ResumeRoute();
                                _nativeDetach = false;
                            }
                        }
                        var state = current.Read(_eventSequence, events, out int count);
                        if (state.Failed) throw new InvalidOperationException("The controller worker stopped. Reconnect the device before restarting output.");
                        if (state.Sequence != 0 && state.Generation == current.Generation)
                        {
                            var scripts = current.ReadScripts();
                            lock (_sync)
                            {
                                if (revision != _requestedGeneration || routeRevision != _routeRevision || _nativeOwner != current) continue;
                                _nativeReady.TrySetResult(current);
                                if (_menuToSend >= 0)
                                {
                                    if (current.TryCommand(state.Epoch, EngineCommand.Menu, (ulong)_menuToSend)) _menuToSend = -1;
                                }
                                if (_nextCue != 0 && current.TryCommand(state.Epoch, EngineCommand.ProfileChanged, (ulong)_nextCue)) _nextCue = 0;
                                PublishNativeLocked(current, state, scripts, events, count);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    lock (_sync)
                    {
                        if (revision == _requestedGeneration)
                        {
                            failed = revision;
                            _nativeError = error.Message;
                            _nativeReady.TrySetException(error);
                            CancelNativeTakeLocked();
                            CancelLuaCalibrationLocked("Controller session stopped.");
                            ResetVoiceCommandsLocked("Controller session stopped.");
                            RetireNativeOwnerLocked("Controller session stopped.");
                            _engine.SetEnabled(false);
                            _outputStatus = "Controller stopped. " + error.Message;
                            Volatile.Write(ref _latest, new(default(ControllerSample) with { Devices = Catalog.Devices },
                                default, false, _outputStatus, default, 0, 0, 0, 0, 0, 0));
                        }
                    }
                    if (current is not null)
                    {
                        var previous = current;
                        current = null;
                        try { await previous.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception cleanup) { Trace.TraceWarning("Native shutdown failed. {0}", cleanup.Message); }
                    }
                }
                await _nativeChanged.WaitAsync(current is null ? 500 : 33, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) { _shutdownFailure = error; }
        finally
        {
            try
            {
                lock (_sync)
                {
                    _nativeReady.TrySetCanceled();
                    RetireNativeOwnerLocked("Controller session ended.");
                    if (_playerNavigation is not null) _playerNavigation.ViewChanged -= NativeMenuChanged;
                }
            }
            catch (Exception error) { _shutdownFailure ??= error; }
            try { if (current is not null) await current.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { _shutdownFailure ??= error; }
            finally { _pollingEnded.TrySetResult(); }
        }
    }
}
