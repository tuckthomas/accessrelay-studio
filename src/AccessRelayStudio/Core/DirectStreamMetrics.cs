namespace AccessRelayStudio.Core;

public sealed record DirectStreamMetrics(long CaptureTimestamp, double? RttMs, string? RttSource, double? JitterMs,
    double? DecodeMs, double? Fps, double? PacketLossPercent, double? JitterBufferMs, long? PacketsLost,
    long? FramesDropped, int Width, int Height)
{
    public double? MaxDecodeGapMs { get; init; }
    public VideoFrameGap? VideoGap { get; init; }
    public long? RecentLost { get; init; }
    public long? RecentLate { get; init; }
    public long? RecentRepaired { get; init; }
    public int RecoveryRequests { get; init; }
    public string? VideoDecoder { get; init; }
    public double RecoveredVideoDelayMs { get; init; }
    public ControllerHandoffStats? ControllerWrites { get; init; }
    public StreamPathSample? Path { get; init; }
}

// Monotonic timestamps of the last frame before a stall and the first frame back.
// A null recovery means the stall was still in progress at the sample time.
public sealed record VideoFrameGap(long StartedTimestamp, long? RecoveredTimestamp)
{
    public const int ThresholdMs = 100;
    public IngressWindow? Ingress { get; init; }
    public RuntimeSuspension[]? Suspensions { get; init; }
    public double? DecoderInputIntervalMs { get; init; }
    public double? SourceIntervalMs { get; init; }
    public double? DecodeMs { get; init; }
    public DecoderProbeWindow? DecoderProbes { get; init; }
    public OutputThreadWindow? OutputThread { get; init; }
    public TimerDispatchWindow? TimerDispatch { get; init; }
    public FenceWaitWindow[]? VisionFenceWaits { get; init; }
}

// Counts refer to observed input callbacks, not the hardware decoder's internal queue.
public sealed record DecoderProbeWindow(long? InputsSinceOutput, long? LastInputTicks, long? MatchedInputTicks,
    long? LaterInputsAtOutput);
// CPU deltas are meaningful only for callbacks on the same OS thread. Wall time includes waits.
public sealed record OutputThreadWindow(long StartTicks, long EndTicks, uint PreviousThreadId, uint ThreadId, double? CpuMs);
public sealed record TimerDispatchWindow(int PeriodMs, long PreviousTicks, long? CallbackTicks, long PendingWorkItems);
// Process-wide D3D12 waits grouped by operation. Longest wait selected by overlap with this gap.
public sealed record FenceWaitWindow(string Operation, int WaitCount, double TotalOverlapMs, long LongestStartTicks,
    long? LongestEndTicks, uint ThreadId);

// The video interval starts at the incoming frame marker, ends at decoder
// output and includes the jitter buffer. Never add its components again.
public sealed record StreamPathSample(int Frames, double? MarkerToDecodeMs, double? BufferResidenceMs,
    double? BeforeDecodeMs, double? DecodeMs, int QueueSamples, double? InputDrainMs)
{
    public LocalStageSample? Stages { get; init; }
}

public sealed record LocalStageSample(double? FirstPacketToAuMs, double? DecodeIntervalP95Ms, double? DecodeIntervalP99Ms,
    double? DecodeToDecisionMs, double? SampleToSctpMs, double? VideoMinusAudioPtsMs, double? GpuReadbackMs,
    int Collections, double GcPauseMs, double? DecodeToPresentMs, double? PresentIntervalP95Ms, double? PresentIntervalP99Ms);

public sealed record ControllerHandoffStats(long Accepted, long Rejected, int Samples, double MedianMs, double P95Ms)
{
    public double? P99Ms { get; init; }
}

public readonly record struct RuntimeSuspension(long StartTicks, long EndTicks);
public sealed record IngressWindow(int Packets, long? PreviousTicks, long? FirstTicks, long? LastTicks,
    long? SlowestNativeTicks, long? SlowestManagedTicks);
