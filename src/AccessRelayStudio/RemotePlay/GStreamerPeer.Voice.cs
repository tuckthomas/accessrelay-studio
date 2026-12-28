using System.Runtime.InteropServices;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.RemotePlay;

// Processed speech for the console. It shares the audio transceiver that carries the console's sound.
internal sealed partial class GStreamerPeer
{
    private const int VoiceRate = 48_000;
    private const ulong Millisecond = 1_000_000;
    private const string OpusFormat = "application/x-rtp,media=audio,encoding-name=OPUS,clock-rate=48000,encoding-params=(string)2,payload=111";
    // clocksync spaces the packets evenly when an AI voice returns its audio in bursts.
    private const string VoicePipeline =
        " appsrc name=voice is-live=true format=time block=false caps=\"audio/x-raw,format=S16LE,rate=48000,channels=1,layout=interleaved\" ! " +
        "clocksync ! opusenc audio-type=voice bitrate=32000 frame-size=20 ! rtpopuspay name=voicePay pt=111 ! " + OpusFormat + " ! peer.sink_0";
    private nint _voice;
    private bool _voiceAccepted;
    private ulong _voiceNext;
    private short[] _voiceSamples = [];

    private void PrepareVoice()
    {
        _voice = gst_bin_get_by_name(_pipeline, "voice");
        var pad = gst_element_get_static_pad(_peer, "sink_0");
        if (_voice == 0 || pad == 0) throw new InvalidOperationException("Could not prepare the Xbox audio track.");
        try
        {
            GetPointer(pad, "transceiver", out var transceiver, 0);
            if (transceiver == 0) throw new InvalidOperationException("Could not negotiate an Xbox media track.");
            // Advertise the sender before the first microphone or clip buffer exists.
            // The payloader must use the same SSRC that the receiver learns from SDP.
            try
            {
                string ssrc = Random.Shared.Next(1, int.MaxValue).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var pay = gst_bin_get_by_name(_pipeline, "voicePay");
                if (pay == 0) throw new InvalidOperationException("Could not prepare the Xbox audio sender.");
                try { gst_util_set_object_arg(pay, "ssrc", ssrc); }
                finally { gst_object_unref(pay); }
                gst_util_set_object_arg(pad, "msid", Guid.NewGuid().ToString("D"));
                gst_util_set_object_arg(transceiver, "codec-preferences", OpusFormat + ",ssrc=(uint)" + ssrc);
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
        _trace?.Invoke($"Voice: chat data channel {(ChatChannelOpen ? "open" : "not open")}.");
        uint audio = gst_pad_add_probe(_audioPad, DownstreamQueries, SkipCapsQuery, 0, 0);
        uint video = gst_pad_add_probe(_videoPad, DownstreamQueries, SkipCapsQuery, 0, 0);
        try { return CreateOffer(ct); }
        finally
        {
            gst_pad_remove_probe(_audioPad, audio);
            gst_pad_remove_probe(_videoPad, video);
        }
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
            return gst_app_src_push_buffer(_voice, buffer) == 0; // Takes the buffer in every case.
        }
    }
}
