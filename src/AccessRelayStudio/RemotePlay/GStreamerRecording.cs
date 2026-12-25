namespace AccessRelayStudio.RemotePlay;

/// <summary>Receives a copy of each compressed picture as it arrives. Calls come from the video thread, so they must return at once.</summary>
internal interface IStreamRecorder
{
    bool IsFinished { get; }
    void Offer(nint buffer, long ticks, nint element);
    /// <summary>Accepts compressed Annex B H.264 bytes from non-GStreamer backends (e.g. Rust MediaEngine).</summary>
    void OfferBytes(ReadOnlySpan<byte> annexB, long ptsNs, long arrivalTicks, bool isKeyFrame, string? caps) { }
    /// <summary>True when the recording needs a complete picture to begin or continue.</summary>
    bool TakeKeyframeRequest();
    void SourceEnded(string reason);
}
