using System.Runtime.InteropServices;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.RemotePlay;

// Processed speech for the console. It shares the audio transceiver that carries the console's sound.
internal sealed partial class GStreamerPeer
{
    private const int VoiceRate = 48_000;
    private const ulong Millisecond = 1_000_000;
    private const string OpusFormat = "application/x-rtp,media=audio,encoding-name=OPUS,clock-rate=48000,encoding-params=(string)2,payload=111";
    private const string OpusPreferences = OpusFormat + ",minptime=(string)10,useinbandfec=(string)1";
    // clocksync spaces the packets evenly when an AI voice returns its audio in bursts.
    private const string VoicePipeline =
        " appsrc name=voice is-live=true format=time block=false caps=\"audio/x-raw,format=S16LE,rate=48000,channels=1,layout=interleaved\" ! " +
        "clocksync ! opusenc audio-type=voice bitrate=32000 frame-size=20 inband-fec=true ! rtpopuspay name=voicePay pt=111 ! " + OpusFormat + " ! peer.sink_0";
    private nint _voice;
    private bool _voiceAccepted;
    private ulong _voiceNext;
    private short[] _voiceSamples = [];
    private string? _voiceSsrc;
    private string? _voiceMsid;

    private void PrepareVoice()
    {
        _voice = gst_bin_get_by_name(_pipeline, "voice");
        var pad = gst_element_get_static_pad(_peer, "sink_0");
        if (_voice == 0 || pad == 0) throw new InvalidOperationException("Could not prepare the Xbox audio track.");
        try
        {
            GetPointer(pad, "transceiver", out var transceiver, 0);
            if (transceiver == 0) throw new InvalidOperationException("Could not negotiate an Xbox media track.");
            // Keep the initial offer receive-only with no sender SSRC so the console sees a real
            // recvonly -> sendrecv activation when Voice renegotiates chat audio later.
            try
            {
                _voiceSsrc = Random.Shared.Next(1, int.MaxValue).ToString(System.Globalization.CultureInfo.InvariantCulture);
                _voiceMsid = Guid.NewGuid().ToString("D");
                var pay = gst_bin_get_by_name(_pipeline, "voicePay");
                if (pay == 0) throw new InvalidOperationException("Could not prepare the Xbox audio sender.");
                try { gst_util_set_object_arg(pay, "ssrc", _voiceSsrc); }
                finally { gst_object_unref(pay); }
                gst_util_set_object_arg(pad, "msid", _voiceMsid);
                gst_util_set_object_arg(transceiver, "direction", "3");
                gst_util_set_object_arg(transceiver, "codec-preferences", OpusPreferences);
            }
            finally { gst_object_unref(transceiver); }
        }
        finally { gst_object_unref(pad); }
    }

    private const uint DownstreamQueries = 1u << 9, CapsQuery = (170u << 8) | 3;
    private static readonly BufferProbe SkipCapsQuery = (_, info, _) =>
        gst_pad_probe_info_get_query(info) is var query and not 0 && QueryType(query) == CapsQuery ? 0 : 1; // Drop or OK

    /// <summary>Offers chat audio while the game plays.</summary>
    /// <remarks>
    /// On a bundled transport, the playing video pad can report the audio transceiver. webrtcbin then asks the H.264
    /// decoder whether it takes Opus and refuses to make the offer. With no answer, it uses each track's own formats.
    /// </remarks>
    public string CreateVoiceOffer(CancellationToken ct)
    {
        _trace?.Invoke($"Voice: chat data channel {ChatChannelStateDescription()}.");
        var pad = gst_element_get_static_pad(_peer, "sink_0");
        if (pad == 0) throw new InvalidOperationException("Could not prepare the Xbox audio track.");
        try
        {
            GetPointer(pad, "transceiver", out var transceiver, 0);
            if (transceiver == 0) throw new InvalidOperationException("Could not negotiate an Xbox media track.");
            try
            {
                gst_util_set_object_arg(transceiver, "direction", "4");
                gst_util_set_object_arg(transceiver, "codec-preferences", OpusPreferences + ",ssrc=(uint)" + _voiceSsrc);
            }
            finally { gst_object_unref(transceiver); }
        }
        finally { gst_object_unref(pad); }

        uint audio = gst_pad_add_probe(_audioPad, DownstreamQueries, SkipCapsQuery, 0, 0);
        uint video = gst_pad_add_probe(_videoPad, DownstreamQueries, SkipCapsQuery, 0, 0);
        try { return NormalizeVoiceOffer(CreateOffer(ct)); }
        finally
        {
            gst_pad_remove_probe(_audioPad, audio);
            gst_pad_remove_probe(_videoPad, video);
        }
    }

    /// <summary>
    /// Normalizes a GStreamer renegotiation offer for Unified Plan / RFC 8843 compatibility:
    /// adds media-level <c>a=msid:</c> on audio when only <c>a=ssrc:... msid:</c> was emitted,
    /// and replaces <c>port 0</c> + <c>a=bundle-only</c> on already-bundled sections with the primary bundle port.
    /// </summary>
    internal static string NormalizeVoiceOffer(string sdp)
    {
        var rawLines = sdp.Split(["\r\n", "\n"], StringSplitOptions.None);
        bool trailingNewline = sdp.EndsWith('\n');
        var lines = trailingNewline ? rawLines[..^1] : rawLines;

        var sections = new List<(int Start, int End)>();
        int firstMedia = lines.Length;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("m=", StringComparison.Ordinal))
            {
                if (firstMedia == lines.Length) firstMedia = i;
                sections.Add((i, i));
            }
        }
        for (int s = 0; s < sections.Count; s++)
            sections[s] = (sections[s].Start, s + 1 < sections.Count ? sections[s + 1].Start : lines.Length);

        var bundleMids = new HashSet<string>(StringComparer.Ordinal);
        string bundlePort = "9";
        for (int i = 0; i < firstMedia; i++)
        {
            if (!lines[i].StartsWith("a=group:BUNDLE ", StringComparison.Ordinal)) continue;
            foreach (string mid in lines[i]["a=group:BUNDLE ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                bundleMids.Add(mid);
        }

        foreach (var (start, end) in sections)
        {
            var mParts = lines[start].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (mParts.Length < 2 || mParts[1] == "0") continue;
            string? mid = null;
            for (int i = start + 1; i < end; i++)
                if (lines[i].StartsWith("a=mid:", StringComparison.Ordinal)) { mid = lines[i][6..]; break; }
            if (mid is not null && bundleMids.Contains(mid))
            {
                bundlePort = mParts[1];
                break;
            }
        }

        var output = new List<string>(lines.Length + 1);
        for (int i = 0; i < firstMedia; i++) output.Add(lines[i]);

        foreach (var (start, end) in sections)
        {
            string mLine = lines[start];
            string? mid = null;
            bool hasBundleOnly = false;
            bool hasMediaMsid = false;
            string? ssrcMsid = null;

            for (int i = start + 1; i < end; i++)
            {
                string line = lines[i];
                if (line.StartsWith("a=mid:", StringComparison.Ordinal)) mid = line[6..];
                else if (line == "a=bundle-only") hasBundleOnly = true;
                else if (line.StartsWith("a=msid:", StringComparison.Ordinal)) hasMediaMsid = true;
                else if (ssrcMsid is null && line.StartsWith("a=ssrc:", StringComparison.Ordinal))
                {
                    int idx = line.IndexOf(" msid:", StringComparison.Ordinal);
                    if (idx >= 0) ssrcMsid = line[(idx + 6)..];
                }
            }

            bool fixBundleOnly = hasBundleOnly && mid is not null && bundleMids.Contains(mid);
            if (fixBundleOnly)
            {
                var parts = mLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[1] == "0")
                {
                    parts[1] = bundlePort;
                    mLine = string.Join(' ', parts);
                }
            }

            output.Add(mLine);

            bool isAudio = mLine.StartsWith("m=audio ", StringComparison.Ordinal);
            bool needMsidInsert = isAudio && !hasMediaMsid && !string.IsNullOrWhiteSpace(ssrcMsid);
            bool insertedMsid = false;
            int sendrecvIndex = -1, midIndex = -1;
            for (int i = start + 1; i < end; i++)
            {
                if (lines[i] == "a=sendrecv" && sendrecvIndex < 0) sendrecvIndex = i;
                else if (lines[i].StartsWith("a=mid:", StringComparison.Ordinal) && midIndex < 0) midIndex = i;
            }
            int insertAfter = sendrecvIndex >= 0 ? sendrecvIndex : midIndex;

            for (int i = start + 1; i < end; i++)
            {
                if (fixBundleOnly && lines[i] == "a=bundle-only") continue;
                output.Add(lines[i]);
                if (needMsidInsert && !insertedMsid && i == insertAfter)
                {
                    output.Add("a=msid:" + ssrcMsid);
                    insertedMsid = true;
                }
            }
            if (needMsidInsert && !insertedMsid)
                output.Add("a=msid:" + ssrcMsid);
        }

        string joined = string.Join("\r\n", output);
        return trailingNewline ? joined + "\r\n" : joined;
    }

    public void AllowVoice(bool accepted) { lock (_voiceGate) _voiceAccepted = accepted; }

    /// <summary>Queues 48 kHz mono speech. The lead covers the time between two deliveries from the voice effects.</summary>
    public bool SendVoice(ReadOnlySpan<float> samples, int leadMilliseconds)
    {
        lock (_voiceGate)
        {
            if (_disposed || !_voiceAccepted || samples.IsEmpty) return false;
            ulong now = gst_element_get_current_running_time(_pipeline);
            if (now == ulong.MaxValue) return false;
            ulong lead = (ulong)leadMilliseconds * Millisecond;
            // Start again after silence. Drop speech that would only add delay.
            if (_voiceNext < now) _voiceNext = now + lead;
            else if (_voiceNext > now + lead + 500 * Millisecond) return false;

            if (_voiceSamples.Length < samples.Length) _voiceSamples = new short[samples.Length];
            for (int i = 0; i < samples.Length; i++)
                _voiceSamples[i] = (short)(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
            var bytes = MemoryMarshal.AsBytes(_voiceSamples.AsSpan(0, samples.Length));
            var buffer = gst_buffer_new_allocate(0, (nuint)bytes.Length, 0);
            if (buffer == 0) return false;
            gst_buffer_fill(buffer, 0, in MemoryMarshal.GetReference(bytes), (nuint)bytes.Length);
            XboxStatsCollector.StampBuffer(buffer, (long)_voiceNext);
            _voiceNext += (ulong)samples.Length * 1_000_000_000 / VoiceRate;
            bool sent = gst_app_src_push_buffer(_voice, buffer) == 0; // Takes the buffer in every case.
            if (sent) Audio.CaptionAudioSession.OfferOutbound(samples);
            return sent;
        }
    }
}
