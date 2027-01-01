using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct ReplayConfig
    {
        public ulong Generation;
        public long Frequency;
        public uint Kind, Trigger, Curve, Tap;
        public int Threshold;
        public uint Direction, TriggerFlags;
        public double Confidence, UncertaintyMs, AgeMs, MaxLateMs, MaxAttemptMs, VideoMs, InputMs,
            CorrectionMs, TempoMs, HoldMs, DurationMs, Anchor, EndMs;

        public static ReplayConfig From(long generation, long frequency, VisionSettings settings, VisionControllerAction action)
        {
            settings.Validate();
            action.Validate();
            return new()
            {
                Generation = checked((ulong)generation), Frequency = frequency, Kind = (uint)action.Kind,
                Trigger = action.Kind == VisionActionKind.ButtonRelease ? (uint)settings.ShootButton :
                    action.TriggerControlsMask | (uint)(action.TriggerControl ?? 0) | ((uint)action.TriggerPaddle << 18),
                TriggerFlags = (action.TriggerPaddle != PaddleButtons.None ? 1u : 0) |
                    (!string.IsNullOrEmpty(action.ControllerActionPluginId) ? 2u : 0) | (action.AllowVirtualTrigger ? 4u : 0) |
                    (action.Variation?.Enabled == true ? 8u : 0u) | (!string.IsNullOrEmpty(action.ConfigurationKey) ? 16u : 0u),
                Curve = (uint)action.Curve, Tap = action.ContinueAfterTriggerRelease ? 1u : 0u,
                Threshold = action.AxisThreshold, Direction = action.TriggerDirection is { } d ? 1 + (uint)d : 0,
                Confidence = settings.MinimumConfidence, UncertaintyMs = settings.MaximumUncertaintyMs,
                AgeMs = settings.MaximumFrameAgeMs, MaxLateMs = settings.MaximumLatenessMs,
                MaxAttemptMs = settings.MaximumShotDurationMs, VideoMs = settings.EstimatedVideoDelayMs,
                InputMs = settings.EstimatedInputDelayMs, CorrectionMs = settings.CorrectionMs,
                TempoMs = settings.TempoCorrectionMs, HoldMs = action.HoldQualificationMs,
                DurationMs = action.StrokeDurationMs, Anchor = action.AnchorFraction, EndMs = action.EndHoldMs
            };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Prediction
    {
        public ulong Generation, Token, Sequence;
        public long Capture, Completed, Backup;
        public double ContextLoad, ReleaseMs, Confidence, UncertaintyMs, DurationMs;
        public uint Flags, Reserved;
        internal static Prediction From(VisionPrediction p) => new()
        {
            Generation = checked((ulong)p.SessionGeneration), Token = checked((ulong)p.ShotToken),
            Sequence = checked((ulong)p.FrameSequence), Capture = p.CaptureTimestamp, Completed = p.CompletedTimestamp,
            ContextLoad = double.IsFinite(p.ContextLoad) ? Math.Clamp(p.ContextLoad, 0, 1) : 0,
            Backup = p.BackupAnchorTimestamp ?? 0, ReleaseMs = p.TimeToReleaseMs, Confidence = p.Confidence,
            UncertaintyMs = p.UncertaintyMs, DurationMs = p.StrokeDurationMs ?? 0,
            Flags = (p.PlayerTracked ? 1u : 0) | (p.WithdrawPendingForecast ? 2u : 0) |
                (p.ContinueCommittedAction ? 4u : 0) | (p.BackupAnchorTimestamp.HasValue ? 8u : 0) |
                (p.TrackingFailure is null ? 0u : 16u)
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Physical
    {
        public long At;
        public ulong DeviceEpoch;
        public Pad Pad;
        public byte Held, Taps, Connected, Wireless;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ReplayInput
    {
        public long Now;
        public uint Action, Flags;
        public Physical Sample;
        public Pad Composed;
        public Prediction Prediction;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ReplayOutput
    {
        public Pad Pad;
        public uint Changed;
        public ulong Token;
        public long Deadline, Anchor;
        public ulong Accepted, Rejected, Missed, Cancelled;
    }

    [LibraryImport(Library)]
    private static partial int ar_controller_replay_v2(in ReplayConfig config, nuint configSize,
        in ReplayInput input, nuint inputSize, ref ReplayOutput output, nuint outputSize, nuint count,
        in byte variation, nuint length, ulong seed);

    internal static byte[] StrokeBytes(VisionStrokeVariation? variation)
    {
        if (variation is not { Enabled: true }) return [];
        variation.Validate();
        return JsonSerializer.SerializeToUtf8Bytes(variation);
    }

    // The media ABI probe also creates a D3D12 device. Validate the resolved
    // module once for offline replay. Failed probes remain retryable.
    private static readonly Lazy<AbiInfo> ReplayAbi = new(CheckAbi, LazyThreadSafetyMode.PublicationOnly);

    internal static ReplayOutput[] Replay(ReplayConfig config, ReplayInput[] events,
        VisionStrokeVariation? variation = null, ulong seed = 1)
    {
        if (events.Length is 0 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(events));
        _ = ReplayAbi.Value;
        var rows = new ReplayOutput[events.Length];
        var bytes = StrokeBytes(variation);
        ThrowIfFailed(ar_controller_replay_v2(in config, (nuint)Marshal.SizeOf<ReplayConfig>(),
            in events[0], (nuint)Marshal.SizeOf<ReplayInput>(), ref rows[0], (nuint)Marshal.SizeOf<ReplayOutput>(),
            (nuint)events.Length, in MemoryMarshal.GetArrayDataReference(bytes), (nuint)bytes.Length, seed), nameof(ar_controller_replay_v2));
        return rows;
    }
}
