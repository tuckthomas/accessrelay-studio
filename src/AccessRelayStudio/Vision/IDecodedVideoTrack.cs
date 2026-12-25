using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Vision;

internal interface ICompressedVideoSource
{
    void AttachDiagnostics(IStreamRecorder recorder);
    void DetachDiagnostics(IStreamRecorder recorder);
}

/// <summary>The decoder owns the mapped BGRA memory until the synchronous callback returns.</summary>
internal readonly record struct DecodedBgraFrame(nint Pixels, int ByteLength, int RowPitch, int Width, int Height, long? DecoderReceiptTicks = null, long? SourcePtsNs = null);

// The subscriber must copy while the sample is valid. False requests the same frame on the CPU.
internal delegate bool TryPublishTexture(nint buffer, int width, int height, long? receipt);

internal interface IDecodedVideoTrack
{
    ICompressedVideoSource? Compressed => null;
    // An observation owns only its subscription. A new connection supplies a new track.
    AccessRelayStudio.Core.DirectStreamMetrics? LatestTelemetry => null;
    void RecordVisionTiming(long decoded, long decision, double readbackMs) { }
    StreamFrameTiming? TimingAt(long receipt) => null;
    IDisposable Subscribe(Action<DecodedBgraFrame> onFrame, Action onEnded);
    IDisposable SubscribeTextures(Action<DecodedBgraFrame> onFrame, Action onEnded, TryPublishTexture onTexture)
        => Subscribe(onFrame, onEnded);
}

/// <summary>Zero-copy decoded video track backed by Rust `AccessRelay.MediaEngine` D3D12 NV12 resources.</summary>
internal interface IRustDecodedVideoTrack : IDecodedVideoTrack
{
    bool TryReadRustFrame(nint token, out nint resource, out nint fence, out ulong fenceValue, out long ptsNs);
}
