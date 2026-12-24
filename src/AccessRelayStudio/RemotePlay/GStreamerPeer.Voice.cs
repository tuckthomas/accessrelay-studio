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
        "clocksync ! opusenc audio-type=voice bitrate=32000 frame-size=20 ! rtpopuspay pt=111 ! " + OpusFormat + " ! peer.sink_0";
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
            // Without this, the offer would depend on what the idle encoder has produced.
            try { gst_util_set_object_arg(transceiver, "codec-preferences", OpusFormat); }
            finally { gst_object_unref(transceiver); }
        }
        finally { gst_object_unref(pad); }
    }

    internal void AllowVoice(bool accepted) { lock (_gate) _voiceAccepted = accepted; }

    /// <summary>Queues 48 kHz mono speech. The lead covers the time between two deliveries from the voice effects.</summary>
    internal bool SendVoice(ReadOnlySpan<float> samples, int leadMilliseconds)
    {
        lock (_gate)
        {
            if (_disposed || !_voiceAccepted || samples.IsEmpty) return false;
            ulong now = gst_element_get_current_running_time(_pipeline);
            if (now == ulong.MaxValue) return false;
            ulong lead = (ulong)leadMilliseconds * Millisecond;
            // Start again after silence. Drop speech that would only add delay.
            if (_voiceNext < now) _voiceNext = now + lead;
            else if (_voiceNext > now + lead + 500 * Millisecond) return true;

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
