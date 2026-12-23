using System.Text.Json;

namespace AccessRelayStudio.RemotePlay;

// Shared by the verification-only host, scheduling checks and both minimal players.
// Keep geometry, encoder and packetization identical across conversion routes.
internal static class LocalPlaybackMedia
{
    internal const int ExpectedHandshake = 511;
    internal static int HandshakeFor(XboxVideoPreferences expected) => ExpectedHandshake |
        (expected.FrameRate != XboxVideoFrameRate.Automatic || expected.Resolution != XboxVideoResolution.Automatic ? 512 : 0) |
        (expected.Resolution != XboxVideoResolution.Automatic ? 1024 : 0);

    // Check the actual wire data on the receiving peer, without recording payloads.
    internal static int ValidateMessage(string payload, XboxVideoPreferences? expected = null)
    {
        expected ??= new();
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (root.TryGetProperty("message", out var control))
            return control.GetString() switch
            {
                "authorizationRequest" when Guid.TryParse(root.GetProperty("accessKey").GetString(), out _) => 2,
                "gamepadChanged" when root.GetProperty("gamepadIndex").GetInt32() == 0 && !root.GetProperty("wasAdded").GetBoolean() => 4,
                "videoKeyframeRequested" when root.GetProperty("ifrRequested").GetBoolean() => 8,
                "VideoPreference" => root.GetProperty("type").GetString() == "VideoPreference" &&
                    (expected.FrameRate == XboxVideoFrameRate.Automatic ? !root.TryGetProperty("maxFPS", out _) :
                     root.GetProperty("maxFPS").GetInt32() == 60) &&
                    IsPreferredSize(root, "resolution", expected) && IsPreferredSize(root, "dimensions", expected) ? 512 : 2048,
                "userRequestedResolutionUpdate" => root.GetProperty("resolutionAlias").GetString() ==
                    ((int)expected.Resolution).ToString(System.Globalization.CultureInfo.InvariantCulture) ? 1024 : 2048,
                _ => 0
            };
        if (!Guid.TryParse(root.GetProperty("id").GetString(), out _)) return 0;
        string? type = root.GetProperty("type").GetString(), cv = root.GetProperty("cv").GetString();
        if (type == "Handshake" && cv == "0" && root.GetProperty("version").GetString() == "messageV1") return 1;
        if (type != "Message" || cv != "") return 0;
        var text = root.GetProperty("content").GetString();
        return root.GetProperty("target").GetString() switch
        {
            "/streaming/systemUi/configuration" when text == """{"version":[0,2,0],"systemUis":[]}""" => 16,
            "/streaming/characteristics/orientationchanged" when text == """{"orientation":0}""" => 32,
            "/streaming/characteristics/touchinputenabledchanged" when text == """{"touchInputEnabled":false}""" => 64,
            "/streaming/characteristics/clientdevicecapabilities" when text == "{}" => 128,
            "/streaming/characteristics/dimensionschanged" when text ==
                JsonSerializer.Serialize(expected.Display, GStreamerMessages.Default.DimensionsConfig) => 256,
            _ => 0
        };
    }

    private static bool IsPreferredSize(JsonElement root, string property, XboxVideoPreferences expected)
    {
        if (!root.TryGetProperty(property, out var size)) return expected.Resolution == XboxVideoResolution.Automatic;
        return size.GetProperty("width").GetInt32() == expected.DisplaySize.Width &&
            size.GetProperty("height").GetInt32() == (int)expected.Resolution;
    }

    internal static XboxIce[] RequireLoopback(XboxIce[] candidates)
    {
        if (candidates.Length == 0) throw new InvalidDataException("No test ICE candidates.");
        foreach (var item in candidates)
        {
            var parts = item.Candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 8 || parts[4] != "127.0.0.1" || parts[6] != "typ" || parts[7] != "host")
                throw new InvalidDataException("Refusing a non-loopback test candidate.");
        }
        return candidates;
    }

    internal static string Pipeline(bool highDefinition, bool response = false, bool main1440p = false, bool heavy = false)
    {
        var bars = Path.Combine(AppContext.BaseDirectory, "Fixtures", "bars-320x180.h264").Replace('\\', '/');
        if (!File.Exists(bars)) throw new FileNotFoundException("Missing local playback fixture.");
        string audio = response ?
            "audiotestsrc name=tone is-live=true wave=sine volume=0 freq=480 samplesperbuffer=480 ! audio/x-raw,format=S16LE,rate=48000,channels=1" :
            "audiotestsrc is-live=true wave=silence";
        string source = response ? "videotestsrc name=choice pattern=solid-color foreground-color=0xff17294d" :
            heavy ? "videotestsrc pattern=snow" : "videotestsrc pattern=ball";
        // The smaller fixture is a repeated IDR frame. It needs no optional encoder.
        string video = main1440p
            ? source + " is-live=true ! video/x-raw,format=NV12,width=2560,height=1440,framerate=60/1 ! " +
              "nvh264enc bitrate=27000 gop-size=60 bframes=0 zerolatency=true ! video/x-h264,profile=main,level=(string)5.1 ! "
            : highDefinition || response
                ? source + " is-live=true ! video/x-raw,format=NV12,width=1920,height=1080,framerate=60/1 ! " +
                  (heavy ? "nvh264enc preset=p1 rc-mode=cbr bitrate=27000" : "nvh264enc bitrate=10000") + " gop-size=60 bframes=0 zerolatency=true ! "
                : $"multifilesrc location=\"{bars}\" start-index=0 stop-index=0 loop=true do-timestamp=true ! identity sleep-time=33333 ! video/x-h264,stream-format=byte-stream,alignment=au,framerate=30/1 ! ";
        int payload = main1440p ? 98 : 96;
        return "webrtcbin name=remote bundle-policy=max-bundle " +
            audio + " ! opusenc ! rtpopuspay pt=111 ! application/x-rtp,media=audio,encoding-name=OPUS,payload=111 ! remote. " +
            video + $"h264parse ! rtph264pay config-interval=-1 pt={payload} ! application/x-rtp,media=video,encoding-name=H264,payload={payload} ! remote.";
    }
}
