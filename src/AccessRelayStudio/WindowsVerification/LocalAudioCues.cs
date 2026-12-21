using System.Diagnostics;
using System.Runtime.InteropServices;
using static AccessRelayStudio.RemotePlay.GStreamerNative;

namespace AccessRelayStudio.RemotePlay;

// Included only in isolated verification builds. There is a single controlled
// sender and receiver in one fresh process. A cue never uses an audio device.
internal sealed partial class GStreamerPeer
{
    private static readonly List<long> AudioCues = new(30);
    private static bool _armed, _muted, _above;

    internal static void ArmLocalCues() => _armed = true;
    internal static bool LocalCuesMuted => _muted;

    static partial void ConfigureTestIce(nint peer) => BindLoopback(peer);

    static partial void ConfigureTestAudio(ref string decoder, ref string sink)
    {
        if (!_armed) return;
        decoder = "opusdec ! audio/x-raw,format=S16LE";
        sink = "fakesink";
        _muted = true;
    }

    static partial void CheckTestAudio(nint buffer)
    {
        if (!_muted) return;
        long time = Stopwatch.GetTimestamp();
        try
        {
            if (gst_buffer_map(buffer, out var map, 1) == 0) return;
            try
            {
                if (map.Data == 0 || map.Size > 65536) return;
                bool above = false;
                for (int offset = 0; offset + 1 < (int)map.Size; offset += 2)
                {
                    if (Math.Abs((int)Marshal.ReadInt16(map.Data, offset)) > 200)
                    { above = true; break; }
                }
                lock (AudioCues)
                {
                    if (above && !_above && AudioCues.Count < 31) AudioCues.Add(time);
                    _above = above;
                }
            }
            finally { gst_buffer_unmap(buffer, ref map); }
        }
        catch (Exception) { } // Failed or duplicate cue reads invalidate the run on export.
    }

    internal static long[] ReadLocalCues()
    {
        lock (AudioCues) return AudioCues.ToArray();
    }
}
