using System.Diagnostics;
using System.Globalization;
using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Desktop;

// Only Value changes between samples. The other fields define a stable slot.
internal readonly record struct StreamReading(string Label, string Value, string Unit, string Template);

internal static class StreamStatistics
{
    internal static string DecoderName(string? decoder) => decoder switch
    {
        null or "" => "—",
        string name when name.StartsWith("d3d12h264", StringComparison.Ordinal) => "D3D12 hardware",
        string name when name.StartsWith("d3d11h264", StringComparison.Ordinal) => "D3D11 hardware",
        "avdec_h264" => "FFmpeg software",
        "openh264dec" => "OpenH264 software",
        "nvh264dec" or "nvh264sldec" => "NVIDIA hardware",
        "qsvh264dec" => "Intel hardware",
        string name => name
    };

    // The transport already samples once a second. Do not keep displaying the last
    // good reading if telemetry stalls or the connection is being replaced.
    internal static StreamReading[] Format(StreamOverlaySettings options, XboxTransportStats? stats, long now)
    {
        if (!options.Enabled || !options.HasSelection || stats is null || stats.Timestamp > now ||
            Stopwatch.GetElapsedTime(stats.Timestamp, now).TotalSeconds > 3) return [];

        static string Number(double? value, string format = "F1") =>
            value is double n && double.IsFinite(n) && n >= 0 ? n.ToString(format, CultureInfo.InvariantCulture) : "—";
        var fields = new List<StreamReading>(12);
        void Time(string label, double? ms) => fields.Add(new(label, Number(ms), "ms", "888.8"));
        if (options.RoundTrip) Time("RTT", stats.RttMs);
        if (options.Jitter) Time("Jitter", stats.JitterMs);
        if (options.PacketLoss) fields.Add(new("Loss", Number(stats.PacketLossPercent, "F2"), "%", "888.88"));
        if (options.PacketsLost) fields.Add(new("Lost", stats.PacketsLost?.ToString() ?? "—", "packets", "88888"));
        if (options.JitterBuffer) Time("Buffer", stats.JitterBufferMs);
        if (options.Resolution) fields.Add(new("", stats is { Width: > 0, Height: > 0 }
            ? $"{stats.Width}×{stats.Height}" : "Resolution —", "", "8888×8888"));
        if (options.Fps) fields.Add(new("", Number(stats.DecodedFps), "FPS", "888.8"));
        if (options.Bitrate) fields.Add(new("", Number(stats.VideoMbps), "Mbps", "888.8"));
        if (options.Decode) Time("Decode", stats.DecodeMs);
        if (options.FramesDropped) fields.Add(new("Dropped",
            stats.FramesDropped?.ToString() ?? stats.RenderDroppedFrames?.ToString() ?? "—", "frames", "88888"));
        if (options.Codec) fields.Add(new("", stats.VideoCodec ?? "Codec —", "", "H.264 High Profile 8.8"));
        if (options.Decoder) fields.Add(new("", stats.VideoDecoder is null or "" ? "Decoder —" :
            DecoderName(stats.VideoDecoder), "", "OpenH264 software"));
        return fields.ToArray();
    }
}
