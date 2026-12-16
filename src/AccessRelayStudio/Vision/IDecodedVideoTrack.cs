namespace EliteScriptStudio.Vision;

/// <summary>The decoder owns the mapped BGRA memory until the synchronous callback returns.</summary>
internal readonly record struct DecodedBgraFrame(nint Pixels, int ByteLength, int RowPitch, int Width, int Height, long? DecoderReceiptTicks = null);

internal interface IDecodedVideoTrack
{
    // An observation owns only its subscription. A new connection supplies a new track.
    EliteScriptStudio.Core.DirectStreamMetrics? LatestTelemetry => null;
    IDisposable Subscribe(Action<DecodedBgraFrame> onFrame, Action onEnded);
}
