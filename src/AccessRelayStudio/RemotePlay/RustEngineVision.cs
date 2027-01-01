using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct CaptureOptions
    {
        public nint Window;
        public uint ProcessId, Flags;
        public double MaximumAge;
        public float Hue, Tolerance, Peak, Chroma, NeutralFloor, NeutralLimit, RedFloor, RedBlue,
            GreenBlue, RedGreenMin, RedGreenMax;
        public uint Reserved;
        public double StatsLeft, StatsTop, StatsWidth, StatsHeight;
        public ulong Lease;

        public static CaptureOptions Create(nint window, uint pid, VisionSettings settings, VisionColorRules? rules)
        {
            var c = rules.GetValueOrDefault();
            var region = settings.StreamTelemetry.Region;
            return new()
            {
                Window = window, ProcessId = pid, MaximumAge = settings.MaximumFrameAgeMs,
                Flags = (rules.HasValue ? 1u : 0u) | (settings.PreprocessingBackend == VisionPreprocessingBackend.D3D11Cuda ? 2u : 0u) |
                    (window != 0 && settings.StreamTelemetry.Enabled ? 16u : 0u),
                StatsLeft = region.Left, StatsTop = region.Top, StatsWidth = region.Width, StatsHeight = region.Height,
                Hue = (float)c.HueDegrees, Tolerance = (float)c.ToleranceDegrees, Peak = c.MinimumPeak,
                Chroma = c.MinimumChroma, NeutralFloor = c.NeutralFloor, NeutralLimit = c.NeutralChromaLimit,
                RedFloor = c.RedFloor, RedBlue = c.RedMinusBlue, GreenBlue = c.GreenMinusBlue,
                RedGreenMin = c.RedMinusGreenMin, RedGreenMax = c.RedMinusGreenMax
            };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VisionSnapshot
    {
        public ulong SourceEpoch;
        public long Sequence, Capture, Completed, PtsNs, Compositor;
        public uint Width, Height, Backend, Flags;
        public long Token;
        public double Left, Top, RegionWidth, RegionHeight, Progress, Confidence, TimeMs, UncertaintyMs;
        public ulong Observed, Decisions, Gaps, Expired, Dropped, ReadbackUs, CallsUs, MaxCallUs;
        public ulong PoseCount, ObjectCount, PoseUs, ObjectUs, HistoryGaps;
        public uint WorkerFailures, Modes;
        public int Failed;
        public uint Ready;
        public ulong Received, CaptureDrops, Superseded;
    }

    [LibraryImport(Library)]
    internal static partial int ar_engine_bind_vision_v1(ulong id, ulong generation, uint kind, nint resolve,
        nint root, in byte configuration, nuint length);
    [LibraryImport(Library)]
    internal static partial int ar_engine_start_vision_v1(ulong id, ulong generation, in CaptureOptions options,
        nuint bytes, nuint statusSize);
    [LibraryImport(Library)]
    internal static partial int ar_engine_vision_status_v1(ulong id, out VisionSnapshot snapshot, nuint size);
    [LibraryImport(Library)] internal static partial int ar_engine_stop_vision_v1(ulong id);
}

internal sealed partial class RustEngineSession
{
    private readonly SemaphoreSlim _visionTransaction = new(1, 1);
    private bool _visionActive;
    internal string? AnalysisManifestHash { get; private set; }

    private void Bind(ulong id, INativeLiveProfile profile, uint kind)
    {
        profile.OpenNative(_settings.Vision, (resolve, root, bytes) =>
        {
            if (bytes.Length == 0) throw new InvalidDataException("Empty native profile.");
            if (kind == 128)
            {
                using var json = JsonDocument.Parse(bytes);
                var owner = (IVisionCaptureProfile)profile;
                var idValue = json.RootElement.GetProperty("id");
                if (idValue.GetGuid() != owner.Id) throw new InvalidDataException("Incorrect native profile.");
                bytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    id = idValue, settings = json.RootElement.GetProperty("settings"),
                    engine = new { runId = RunId, profileId = idValue, profileName = owner.Name,
                        actionKey = _settings.Action.ConfigurationKey ?? "" }
                });
            }
            ThrowIfFailed(ar_engine_bind_vision_v1(id, _generation, kind, resolve, root, in bytes[0], (nuint)bytes.Length),
                nameof(ar_engine_bind_vision_v1));
            return true;
        });
    }

    internal async Task StartVisionAsync(IVisionCaptureProfile? profile, nint window, uint pid, CancellationToken cancellation,
        EngineVisionPlan? setup = null)
    {
        var plan = setup ?? new();
        var native = profile as INativeLiveProfile;
        bool tracking = plan.TrackPlayer || plan.Mode is EngineVisionMode.Acquisition or EngineVisionMode.Calibration;
        if (tracking && native is null)
            throw new InvalidOperationException("Install the matching native vision provider for Experimental.");
        await _visionTransaction.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_visionActive) throw new InvalidOperationException("Stop the current capture before changing its source.");
            ulong lease = PrepareCapture(plan, profile);
            ulong id = Id;
            await Task.Run(() =>
            {
                var settings = _settings.Vision;
                settings.Validate();
                if (!Enum.IsDefined(plan.Mode)) throw new InvalidDataException("Unknown native vision mode.");
                bool live = plan.Mode == EngineVisionMode.Live;
                // A preview may show the predictor's signal while live release stays disabled by flag 8.
                bool observe = plan.Mode == EngineVisionMode.CaptureOnly && plan.ObservePredictor;
                using var descriptor = (live || observe) && !tracking ? profile?.CreateLivePredictor(settings) : null;
                if (observe && descriptor is null)
                    throw new InvalidOperationException("The preview predictor changed. Reopen the selected profile.");
                string? manifestHash = descriptor is null ? null : native?.ManifestHash;
                if (descriptor is not null)
                {
                    if (native is null) throw new InvalidOperationException("Install the native predictor for Experimental.");
                    var actual = ReplayConfig.From(_settings.Generation, Stopwatch.Frequency, settings, ResolveAction(_settings.Profile, descriptor.Action));
                    var selected = ReplayConfig.From(_settings.Generation, Stopwatch.Frequency, settings, _settings.Action);
                    if (!actual.Equals(selected) || descriptor.Action.ConfigurationKey != _settings.Action.ConfigurationKey ||
                        !StrokeBytes(descriptor.Action.Variation).AsSpan().SequenceEqual(StrokeBytes(_settings.Action.Variation)))
                        throw new InvalidDataException("The active controller configuration and predictor differ.");
                }
                var options = CaptureOptions.Create(window, pid, settings, (descriptor as IVisionClassifiedPredictor)?.ColorRules);
                // The tensor binding applies only to a temporal ONNX model.
                // A saved preprocessing preference cannot block a plugin-only predictor.
                if (!live || descriptor is not null) options.Flags &= ~2u;
                options.Lease = lease;
                // Demand for overlays expires when the desktop stops polling.
                if (!live) options.Flags |= 8;
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (descriptor is not null) Bind(id, native!, 1);
                    if (tracking) Bind(id, native!, 2);
                    if (plan.Feedback)
                    {
                        if (tracking || !live || native is null || plan.OnHistory is null)
                            throw new InvalidOperationException("Feedback requires a live native profile and a history destination.");
                        Bind(id, native, 128);
                    }
                    if (live && descriptor is null)
                    {
                        if (string.IsNullOrWhiteSpace(settings.ModelManifestPath))
                            throw new InvalidOperationException("Select a model or a configured live predictor.");
                        if (settings.PreprocessingBackend == VisionPreprocessingBackend.D3D11Cuda && (window == 0 || tracking))
                            throw new InvalidOperationException("D3D11/CUDA requires a fixed crop and a selected window.");
                        manifestHash = StageTemporal(id, cancellation);
                    }
                    if (plan.Movement is not null && (tracking || plan.MovementId is null))
                        throw new InvalidOperationException("Movement requires a live or capture-only source and a configured model.");
                    StageAnalysis(id, cancellation, plan, profile, descriptor, tracking, ref options);
                    StageGuides(id, plan);
                    cancellation.ThrowIfCancellationRequested();
                    ThrowIfFailed(ar_engine_start_vision_v1(id, _generation, in options,
                        (nuint)Marshal.SizeOf<CaptureOptions>(), (nuint)Marshal.SizeOf<VisionSnapshot>()), nameof(ar_engine_start_vision_v1));
                    cancellation.ThrowIfCancellationRequested();
                    ActivateFeedback(id, lease);
                    var persistence = plan.Movement?.Pilot as INativePolicySession;
                    if (plan.Feedback || persistence is not null)
                        StartHistory(id, profile?.Id ?? Guid.Empty, plan.OnHistory, persistence);
                    AnalysisManifestHash = manifestHash;
                    _visionActive = true;
                }
                catch
                {
                    _modelSelection = null;
                    DetachFeedback();
                    _ = ar_engine_stop_vision_v1(id);
                    throw;
                }
            }, cancellation).ConfigureAwait(false);
        }
        finally { _visionTransaction.Release(); }
    }

    internal VisionSnapshot ReadVision()
    {
        ThrowIfFailed(ar_engine_vision_status_v1(Id, out var value, (nuint)Marshal.SizeOf<VisionSnapshot>()),
            nameof(ar_engine_vision_status_v1));
        return value;
    }

    internal async Task StopVisionAsync()
    {
        await _visionTransaction.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_visionActive) return;
            ulong id = Id;
            await EndCaptureAsync(id).ConfigureAwait(false);
            await FinishRecordingsAsync(all: false).ConfigureAwait(false);
            _modelSelection = null;
            AnalysisManifestHash = null;
            _visionActive = false;
        }
        finally { _visionTransaction.Release(); }
    }
}
