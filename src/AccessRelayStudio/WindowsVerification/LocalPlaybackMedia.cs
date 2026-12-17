namespace EliteScriptStudio.RemotePlay;

// Shared by the verification-only host, scheduling checks and both minimal players.
// Keep geometry, encoder and packetization identical across conversion routes.
internal static class LocalPlaybackMedia
{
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

    internal static string Pipeline(bool highDefinition, bool response = false)
    {
        var bars = Path.Combine(AppContext.BaseDirectory, "Fixtures", "bars-320x180.h264").Replace('\\', '/');
        if (!File.Exists(bars)) throw new FileNotFoundException("Missing local playback fixture.");
        string audio = response ?
            "audiotestsrc name=tone is-live=true wave=sine volume=0 freq=480 samplesperbuffer=480 ! audio/x-raw,format=S16LE,rate=48000,channels=1" :
            "audiotestsrc is-live=true wave=silence";
        string source = response ? "videotestsrc name=choice pattern=solid-color foreground-color=0xff17294d" :
            "videotestsrc pattern=ball";
        // The smaller fixture is a repeated IDR frame. It needs no optional encoder.
        string video = highDefinition || response
            ? source + " is-live=true ! video/x-raw,format=NV12,width=1920,height=1080,framerate=60/1 ! " +
              "nvh264enc bitrate=10000 gop-size=60 bframes=0 zerolatency=true ! "
            : $"multifilesrc location=\"{bars}\" start-index=0 stop-index=0 loop=true do-timestamp=true ! identity sleep-time=33333 ! video/x-h264,stream-format=byte-stream,alignment=au,framerate=30/1 ! ";
        return "webrtcbin name=remote bundle-policy=max-bundle " +
            audio + " ! opusenc ! rtpopuspay pt=111 ! application/x-rtp,media=audio,encoding-name=OPUS,payload=111 ! remote. " +
            video + "h264parse ! rtph264pay config-interval=-1 pt=96 ! application/x-rtp,media=video,encoding-name=H264,payload=96 ! remote.";
    }
}
