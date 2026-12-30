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
    public double? DecoderInputIntervalMs { get; init; }
    public double? SourceIntervalMs { get; init; }
    public double? DecodeMs { get; init; }
}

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
