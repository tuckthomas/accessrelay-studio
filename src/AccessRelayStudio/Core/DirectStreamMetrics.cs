namespace EliteScriptStudio.Core;

public sealed record DirectStreamMetrics(long CaptureTimestamp, double? RttMs, string? RttSource, double? JitterMs,
    double? DecodeMs, double? Fps, double? PacketLossPercent, double? JitterBufferMs, long? PacketsLost,
    long? FramesDropped, int Width, int Height)
{
    public string? VideoDecoder { get; init; }
    public double RecoveredVideoDelayMs { get; init; }
    public ControllerHandoffStats? ControllerWrites { get; init; }
}

public sealed record ControllerHandoffStats(long Accepted, long Rejected, int Samples, double MedianMs, double P95Ms);
