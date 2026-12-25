namespace AccessRelayStudio.Vision;

// All times share the local Stopwatch clock. The marker is the last RTP
// packet of the picture at the jitter buffer, not the remote render time.
internal readonly record struct StreamFrameTiming(long? MarkerArrivalTicks, long? BufferExitTicks,
    long DecoderInputTicks, long DecoderOutputTicks)
{
    public long? FirstPacketTicks { get; init; }
}

/// <summary>Observed source deliveries and application loss counters.</summary>
internal readonly record struct CapturePipelineSnapshot(long SampleTicks, long FrameCallbacks, long FramesDequeued,
    long FramesSuperseded, long FramesPublished, long FailedPublications, long PendingReplacements,
    long BufferUnavailable, double? DefaultMinimumUpdateIntervalMs, double? EffectiveMinimumUpdateIntervalMs)
{
    internal const string WindowReceipt = "wgc-local-receipt-qpc-v1";
    internal const string DecoderReceipt = "xhome-decoder-callback-qpc-v1";
    public string CaptureTimeBasis { get; init; } = WindowReceipt;
    public StreamFrameTiming? FrameTiming { get; init; }
}
