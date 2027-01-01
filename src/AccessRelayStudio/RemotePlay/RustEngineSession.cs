using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;
using AccessRelayStudio.Output;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal enum EngineRoute : uint { Observe, Local, Remote }
internal enum EngineCommand : uint { Arm = 1, Suppress, Menu, CancelMovement, OfflineMovement, HoldMovement, PreviewCue, ProfileChanged, Review, Scripts, Guide, Mute, Trial, ResumeRoute }

internal sealed record EngineSettings(long Generation, StudioProfile Profile, VisionSettings Vision,
    VisionControllerAction Action, StickDeadzone Deadzone, FeedbackSettings Feedback,
    SwitchNavigationSettings Navigation, GameSwitchSettings Switches, CoPilotSettings CoPilot,
    ControllerDevice? Primary, Guid PrimaryContainer, ControllerDevice? Companion, Guid CompanionContainer,
    EngineRoute Route = EngineRoute.Observe, nint Editor = 0);

internal static partial class RustMediaEngineNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct EngineDevice
    {
        public ushort Vendor, Product;
        public Guid Container;
        public uint Flags;
        public static EngineDevice From(ControllerDevice? device, Guid container, bool primary)
        {
            if (device is null) return default;
            if (container == Guid.Empty) throw new InvalidOperationException("Select an unambiguous physical controller.");
            return new()
            {
                Vendor = device.VendorId, Product = device.ProductId, Container = container,
                Flags = 1u | (device.Transport == "Wireless adapter" ? 2u : 0u) |
                    (primary && device.SupportsEliteKeypad ? 4u : 0u)
            };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct EngineOptions
    {
        public ReplayConfig Shot;
        public EngineDevice Primary, Companion;
        public double LeftDeadzone, RightDeadzone, LeftSmoothing, RightSmoothing, Volume, Strength, PingMs;
        public uint Sticky, PingKind, Route, Flags;
        public ushort PrimaryOnly, CompanionOnly;
        public uint LeftOwner, RightOwner, TriggerOwner, Step, Activate, Debounce;
        public fixed uint Switches[19];
        public fixed byte SwitchId[64];
        public nint Editor;

        public static EngineOptions From(EngineSettings settings)
        {
            var co = settings.CoPilot;
            var profile = settings.Profile;
            var feedback = settings.Feedback;
            var nav = settings.Navigation;
            var keys = settings.Switches;
            keys.Validate();
            co.Validate();
            nav.Validate();
            profile.Smoothing.Validate();
            feedback.Validate();
            if (!settings.Deadzone.IsValid || settings.Generation <= 0 || !Enum.IsDefined(settings.Route))
                throw new InvalidDataException("Invalid native engine configuration.");
            if (co.Enabled && (settings.Primary?.Id != co.PrimaryDeviceId || settings.Companion?.Id != co.CompanionDeviceId))
                throw new InvalidOperationException("Select both physical co-pilot devices before starting.");
            var ping = settings.Vision.TimingPing(settings.Action.ConfigurationKey);
            var output = new EngineOptions
            {
                Editor = settings.Editor,
                Shot = ReplayConfig.From(settings.Generation, Stopwatch.Frequency, settings.Vision, settings.Action),
                Primary = EngineDevice.From(settings.Primary, settings.PrimaryContainer, true),
                Companion = co.Enabled ? EngineDevice.From(settings.Companion, settings.CompanionContainer, false) : default,
                LeftDeadzone = settings.Deadzone.LeftPercent, RightDeadzone = settings.Deadzone.RightPercent,
                LeftSmoothing = profile.Smoothing.LeftTimeConstantMs, RightSmoothing = profile.Smoothing.RightTimeConstantMs,
                Volume = feedback.AudioEnabled ? feedback.Volume : 0,
                Strength = feedback.HapticsEnabled ? feedback.Strength : 0,
                Sticky = profile.StickyControls.Aggregate(0u, (mask, key) => mask | (uint)key),
                PingKind = ping?.Source switch { "Rust str0m video RTCP" => 1u, "Rust str0m peer" => 2u, "Rust str0m ICE" => 3u, _ => 0u },
                PingMs = ping?.Ms ?? 0, Route = (uint)settings.Route,
                Flags = (settings.Action.AdaptStreamDelay ? 1u : 0u) | (nav.Enabled ? 2u : 0u) |
                    (settings.Vision.StreamTelemetry.Enabled ? 8u : 0u),
                LeftOwner = (uint)co.LeftStick, RightOwner = (uint)co.RightStick, TriggerOwner = (uint)co.Triggers,
                Step = nav.Automatic ? 0u : (uint)nav.Step, Activate = (uint)nav.Activate, Debounce = (uint)nav.DebounceMs
            };
            if (co.Enabled)
            {
                foreach (var (button, owner) in co.Buttons)
                {
                    if (owner == CoPilotButtonOwner.Primary) output.PrimaryOnly |= (ushort)button;
                    if (owner == CoPilotButtonOwner.Companion) output.CompanionOnly |= (ushort)button;
                }
            }
            if (keys.Enabled)
            {
                for (int i = 0; i < keys.DeviceId.Length; i++) output.SwitchId[i] = checked((byte)keys.DeviceId[i]);
                foreach (var binding in keys.Bindings) output.Switches[GameSwitchInput.Keys.IndexOf(binding.Key)] = (uint)binding.Control;
            }
            return output;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EngineSnapshot
    {
        public ulong Generation, Epoch, Sequence;
        public long At;
        public Physical Physical;
        public Pad Output;
        public uint Status, Connected, Menu;
        public ulong RouteEpoch, Motion, Token;
        public long Started, Deadline, Anchor, Scheduled, Actual;
        public ulong Receipt;
        public uint Outcome, Reserved;
        public ulong InputLost, PublishLost, CommandsLost, EventsLost, Accepted, Rejected, Cancelled, Missed,
            RouteFailures, MaxHandoffUs, CueCount, CuesLost;
        public double PollMeanMs, PollP95Ms, PollP99Ms;
        public ulong NavigationGeneration;
        public long NowMs;
        public ulong PaddlePulses;
        public uint LastPaddles, Visible;
        public long ReceiptPress, ReceiptStart, ActualStart, Completed, Target;
        public double DurationMs, Fraction, CorrectionMs, TempoMs, RecoveryMs, AdjustmentMs, EndMs, Drift,
            Jitter, TempoJitter, Context;
        public uint Curve, More;
        public ulong Releases;
        public uint TrialKey, TrialPhase;
        public long TrialStarted, TrialEnded;
        public StreamSummary Stream;
        public readonly bool Failed => (Status & 0x8000_0000) != 0;
        public readonly bool RouteReady => (Status & 1) != 0;
        public readonly bool Live => (Status & 2) != 0;
        public readonly bool Armed => (Status & 4) != 0;
        public readonly bool ProviderReady => (Status & 128) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EngineEvent
    {
        public ulong Sequence;
        public long At;
        public uint Kind, Value;
        public ulong Epoch, Id;
    }

    [LibraryImport(Library)]
    private static partial int ar_engine_open_v2(nint media, in EngineOptions config, nuint configSize,
        nuint snapshotSize, nuint eventSize, in byte variation, nuint length, ulong seed,
        in byte profile, nuint profileLength, out ulong id);
    [LibraryImport(Library)]
    internal static partial int ar_engine_command_v1(ulong id, ulong generation, ulong epoch, uint op, ulong value);
    [LibraryImport(Library)]
    internal static partial int ar_engine_read_v1(ulong id, out EngineSnapshot snapshot, ulong after,
        ref EngineEvent first, nuint capacity, out nuint count);
    [LibraryImport(Library)] internal static partial int ar_engine_stop_v1(ulong id);
    [LibraryImport(Library)] internal static partial int ar_engine_close_v1(ulong id);

    internal static unsafe ulong OpenRuntime(nint media, EngineOptions options, VisionStrokeVariation? variation, byte[] scripts)
    {
        byte[] bytes = StrokeBytes(variation);
        ulong seed = BitConverter.ToUInt64(System.Security.Cryptography.RandomNumberGenerator.GetBytes(sizeof(ulong)));
        ThrowIfFailed(ar_engine_open_v2(media, in options, (nuint)sizeof(EngineOptions),
            (nuint)sizeof(EngineSnapshot), (nuint)sizeof(EngineEvent), in MemoryMarshal.GetArrayDataReference(bytes),
            (nuint)bytes.Length, seed, in scripts[0], (nuint)scripts.Length, out ulong id), nameof(ar_engine_open_v2));
        return id;
    }
}

/// <summary>Studio owns configuration transactions and process-wide isolation only.
/// Polling, releases, retries and native destination lifetime do not wait for the UI.</summary>
internal sealed partial class RustEngineSession : IAsyncDisposable
{
    private static readonly SemaphoreSlim Ownership = new(1, 1);
    private readonly ControllerIsolation? _isolation;
    private IDisposable? _usb;
    private readonly RustMediaPeer? _peer;
    private readonly EngineSettings _settings;
    private readonly ulong _generation;
    private readonly object _gate = new();
    private ulong _id;
    private Task? _closing;

    private RustEngineSession(ulong id, EngineSettings settings, RustMediaPeer? peer, ControllerIsolation? isolation, IDisposable? usb)
    {
        _id = id;
        _settings = settings;
        _generation = checked((ulong)settings.Generation);
        _peer = peer;
        _isolation = isolation;
        _usb = usb;
        _destination = settings.Route;
    }

    internal ulong NativeId => Id;
    internal ulong Generation => _generation;
    private ulong Id
    {
        get
        {
            ulong id = Volatile.Read(ref _id);
            ObjectDisposedException.ThrowIf(id == 0, this);
            return id;
        }
    }

    internal static async Task<RustEngineSession> OpenAsync(EngineSettings settings, RustMediaPeer? peer,
        ControllerIsolation? isolation, bool exclusive, CancellationToken cancellation)
    {
        if (!AppContext.TryGetSwitch("AccessRelayStudio.Experimental", out bool experimental) || !experimental)
            throw new InvalidOperationException("The native controller owner requires the Experimental installation.");
        if (settings.Route != EngineRoute.Observe && !exclusive)
            throw new InvalidOperationException("The managed controller and output must be detached first.");
        if ((settings.Route == EngineRoute.Local && peer is not null) ||
            (settings.Route == EngineRoute.Remote && peer is null) ||
            (settings.Route == EngineRoute.Observe && isolation is not null))
            throw new InvalidOperationException("The selected output and controller isolation settings conflict.");
        if (!await Ownership.WaitAsync(0, cancellation).ConfigureAwait(false))
            throw new InvalidOperationException("Close the active controller session before starting another.");
        IDisposable? usb = null;
        ulong id = 0;
        try
        {
            settings = settings with { Action = ResolveAction(settings.Profile, settings.Action) };
            var options = EngineOptions.From(settings);
            if (TraceControllerSteps) options.Flags |= 16u;
            _ = CheckAbi();
            if (settings.Route == EngineRoute.Local)
                usb = await VirtualOutput.ReserveNativeAsync(cancellation).ConfigureAwait(false);
            id = await Task.Run(() =>
            {
                var scripts = ScriptProfile(settings.Profile, settings.Action);
                if (isolation is not null)
                {
                    if (isolation.NeedsRestore) isolation.Release();
                    var containers = new[] { options.Primary.Container, options.Companion.Container }
                        .Where(c => c != Guid.Empty).Distinct().ToArray();
                    if (containers.Length == 0) throw new InvalidOperationException("Choose a physical controller to hide.");
                    var devices = containers.Select(PhysicalGamepadInventory.FindInstances).ToArray();
                    if (devices.Any(d => d.Length == 0)) throw new InvalidOperationException("A selected physical controller disappeared.");
                    isolation.Hide(devices.SelectMany(d => d).ToArray());
                }
                cancellation.ThrowIfCancellationRequested();
                if (exclusive) options.Flags |= 4u;
                return peer is null ? OpenRuntime(0, options, settings.Action.Variation, scripts)
                    : peer.OpenEngine(options, settings.Action.Variation, scripts);
            }, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            var session = new RustEngineSession(id, settings, peer, isolation, usb);
            session.Watch();
            if ((options.Flags & 16u) != 0) session.StartStepTrace(id);
            return session;
        }
        catch
        {
            try
            {
                if (id != 0)
                {
                    _ = ar_engine_stop_v1(id);
                    _ = await Task.Run(() => ar_engine_close_v1(id)).ConfigureAwait(false);
                    peer?.EngineClosed(id);
                }
                if (isolation?.NeedsRestore == true) await Task.Run(isolation.Release).ConfigureAwait(false);
            }
            finally { usb?.Dispose(); Ownership.Release(); }
            throw;
        }
    }

    public void Send(ulong epoch, EngineCommand command, ulong value = 0) =>
        ThrowIfFailed(ar_engine_command_v1(Id, _generation, epoch, (uint)command, value), nameof(ar_engine_command_v1));

    public EngineSnapshot Read(ulong after, Span<EngineEvent> events, out int count)
    {
        if (events.Length > 128) throw new ArgumentOutOfRangeException(nameof(events));
        ThrowIfFailed(ar_engine_read_v1(Id, out var snapshot, after, ref MemoryMarshal.GetReference(events),
            (nuint)events.Length, out nuint used), nameof(ar_engine_read_v1));
        count = checked((int)used);
        return snapshot;
    }

    private void Watch()
    {
        // Restore driver state even if a device worker exits while the UI is blocked.
        _ = Task.Run(async () =>
        {
            try
            {
                while (Volatile.Read(ref _id) != 0)
                {
                    await Task.Delay(1000).ConfigureAwait(false);
                    if (Volatile.Read(ref _id) == 0) return;
                    if (Read(0, [], out _).Failed) break;
                }
            }
            catch (Exception error) { Trace.TraceWarning("Engine health read failed. {0}", error.Message); }
            if (Volatile.Read(ref _id) != 0)
            {
                try { await DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { Trace.TraceError("Engine cleanup failed. {0}", error.Message); }
            }
        });
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new(_closing ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        ulong id = Interlocked.Exchange(ref _id, 0);
        if (id == 0) return;
        try
        {
            _ = ar_engine_stop_v1(id);
            await _routeTransition.WaitAsync().ConfigureAwait(false);
            await _visionTransaction.WaitAsync().ConfigureAwait(false);
            try
            {
                try
                {
                    await EndCaptureAsync(id).ConfigureAwait(false);
                    await FinishRecordingsAsync(all: true).ConfigureAwait(false);
                }
                finally { await Task.Run(() => ThrowIfFailed(ar_engine_close_v1(id), nameof(ar_engine_close_v1))).ConfigureAwait(false); }
            }
            finally { _visionTransaction.Release(); _routeTransition.Release(); }
        }
        finally
        {
            try
            {
                _peer?.EngineClosed(id);
                if (_isolation is not null) await Task.Run(_isolation.Release).ConfigureAwait(false);
            }
            finally { _usb?.Dispose(); Ownership.Release(); }
        }
    }
}
