using AccessRelayStudio.RemotePlay;

internal static class XboxDecoderSelectionChecks
{
    internal static void Run()
    {
        const string hw = "Codec/Decoder/Video/Hardware", sw = "Codec/Decoder/Video", parser = "Codec/Parser/Video";
        string[] factories = [parser, sw, hw, parser, hw, sw];
        if (GStreamerPeer.DecoderFactoryOrder(factories, XboxVideoDecoder.Automatic) != null ||
            GStreamerPeer.DecoderFactoryOrder([parser, sw, sw], XboxVideoDecoder.Hardware) != null ||
            GStreamerPeer.DecoderFactoryOrder([hw, hw], XboxVideoDecoder.Software) != null ||
            GStreamerPeer.DecoderFactoryOrder([hw, sw], XboxVideoDecoder.Hardware) != null ||
            GStreamerPeer.DecoderFactoryOrder(factories, XboxVideoDecoder.Hardware) is not [0, 2, 4, 3, 1, 5] ||
            GStreamerPeer.DecoderFactoryOrder(factories, XboxVideoDecoder.Software) is not [0, 1, 5, 3, 2, 4])
            throw new InvalidOperationException("Xbox decoder preference broke candidate order or removed a fallback.");
        if (GStreamerPeer.IsDirectXDecoder("avdec_h264") || GStreamerPeer.IsDirectXDecoder("nvh264dec") ||
            !GStreamerPeer.IsDirectXDecoder("d3d12h264dec") || !GStreamerPeer.IsDirectXDecoder("d3d11h264dec"))
            throw new InvalidOperationException("Unexpected Xbox decoder workaround selection.");
        Console.WriteLine("PASS per-player decoder preferences, compatible fallbacks and DirectX workaround selection.");
    }
}
