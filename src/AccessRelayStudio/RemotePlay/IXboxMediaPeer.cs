using AccessRelayStudio.Output;
using AccessRelayStudio.Vision;

namespace AccessRelayStudio.RemotePlay;

internal enum XboxMediaBackend { GStreamer, Rust }

/// <summary>Backend-agnostic native Xbox Remote Play media peer shared by GStreamer and Rust engines.</summary>
internal interface IXboxMediaPeer : IDecodedVideoTrack, IXboxInputChannel, ICompressedVideoSource, IDisposable
{
    XboxMediaBackend Backend { get; }
    nint SwapChain { get; }
    bool IsConnected { get; }
    bool HasControllerOutput { get; }
    XboxTitleInfo? Title { get; }
    string DecoderSequence { get; }
    event Action<XboxTitleInfo>? TitleChanged;

    (int Width, int Height) CompositionSize(bool waitForFrame = false);
    string CreateOffer(CancellationToken ct);
    void AcceptAnswer(string answer, CancellationToken ct);
    Task<XboxIce[]> LocalIceAsync(CancellationToken ct);
    void AddRemoteIce(IEnumerable<XboxIce> candidates);
    bool AdvanceHandshake();
    bool CheckTransport();
    void UseLoopbackOnly();
    bool WaitForObservation(CancellationToken ct);
    void PullFrame(ulong timeoutNs = 10_000_000);
    XboxTransportStats ReadStats(CancellationToken ct);
    XboxStatsCollector.VideoInterval TakeVideoInterval();
    long TakeDisplayOverruns();
    (ulong? Rendered, ulong? Dropped) Presentation();
    string TransportDescription();
    string ChannelStatesDescription();
    bool SetPlaybackVolume(int percent, bool muted);
    Task<bool> PressGuideAsync();
    IControllerOutput AttachController();
    string CreateVoiceOffer(CancellationToken ct);
    void AllowVoice(bool accepted);
    bool SendVoice(ReadOnlySpan<float> samples, int leadMilliseconds);
    void Record(IStreamRecorder recorder);
    void StopRecording(IStreamRecorder recorder);
}

internal interface IXboxMediaBackendFactory
{
    XboxMediaBackend Backend { get; }
    void CheckInstallation();
    bool SupportsComposition();
    IXboxMediaPeer Create(bool present, Action<string>? trace, nint playbackWindow, bool forceCpu,
        GStreamerTiming? timing, bool compose, XboxVideoPreferences video);
}

internal sealed class GStreamerMediaBackendFactory : IXboxMediaBackendFactory
{
    public XboxMediaBackend Backend => XboxMediaBackend.GStreamer;
    public void CheckInstallation() => GStreamerNative.CheckInstallation();
    public bool SupportsComposition() => GStreamerPeer.SupportsComposition();
    public IXboxMediaPeer Create(bool present, Action<string>? trace, nint playbackWindow, bool forceCpu,
        GStreamerTiming? timing, bool compose, XboxVideoPreferences video) =>
        new GStreamerPeer(present, trace, playbackWindow, forceCpu, timing, compose, video);
}
