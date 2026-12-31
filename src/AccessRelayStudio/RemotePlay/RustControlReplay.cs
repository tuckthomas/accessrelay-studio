using System.Runtime.InteropServices;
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
            if (action.Variation is { Enabled: true })
                throw new InvalidOperationException("Replay requires a fixed stroke template or disabled variation.");
            return new()
            {
                Generation = checked((ulong)generation), Frequency = frequency, Kind = (uint)action.Kind,
                Trigger = action.Kind == VisionActionKind.ButtonRelease ? (uint)settings.ShootButton :
                    action.TriggerControlsMask | (uint)(action.TriggerControl ?? 0) | ((uint)action.TriggerPaddle << 18),
                TriggerFlags = (action.TriggerPaddle != PaddleButtons.None ? 1u : 0) |
                    (!string.IsNullOrEmpty(action.ControllerActionPluginId) ? 2u : 0) | (action.AllowVirtualTrigger ? 4u : 0),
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
        public double ReleaseMs, Confidence, UncertaintyMs, DurationMs;
        public uint Flags, Reserved;
        internal static Prediction From(VisionPrediction p) => new()
        {
            Generation = checked((ulong)p.SessionGeneration), Token = checked((ulong)p.ShotToken),
            Sequence = checked((ulong)p.FrameSequence), Capture = p.CaptureTimestamp, Completed = p.CompletedTimestamp,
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
    private static partial int ar_controller_replay_v1(in ReplayConfig config, nuint configSize,
        in ReplayInput input, nuint inputSize, ref ReplayOutput output, nuint outputSize, nuint count);

    internal static ReplayOutput[] Replay(ReplayConfig config, ReplayInput[] events)
    {
        if (events.Length is 0 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(events));
        _ = CheckAbi();
        var rows = new ReplayOutput[events.Length];
        ThrowIfFailed(ar_controller_replay_v1(in config, (nuint)Marshal.SizeOf<ReplayConfig>(),
            in events[0], (nuint)Marshal.SizeOf<ReplayInput>(), ref rows[0], (nuint)Marshal.SizeOf<ReplayOutput>(),
            (nuint)events.Length), nameof(ar_controller_replay_v1));
        return rows;
    }
}
