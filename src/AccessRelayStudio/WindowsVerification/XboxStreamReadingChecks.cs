using System.Diagnostics;
using EliteScriptStudio.RemotePlay;

internal static class XboxStreamReadingChecks
{
    internal static void Run()
    {
        var stats = new XboxStatsCollector();
        long second = Stopwatch.Frequency;
        if (stats.SampleVideoBytes(false, 100, 0) != null ||
            stats.SampleVideoBytes(true, 3_000_100, second) != 24 ||
            stats.SampleVideoBytes(true, 10_000_100, 3 * second) != 28 ||
            stats.SampleVideoBytes(true, 10_000_100, 4 * second) != 0 ||
            stats.TakeVideoInterval().Mbps != 20)
            throw new Exception("The live bitrate must preserve the time-weighted log interval including idle samples.");

        if (stats.SampleVideoBytes(true, 13_000_100, 5 * second) != 24 ||
            stats.SampleVideoBytes(true, 0, 6 * second) != null ||
            stats.SampleVideoBytes(false, 9_000_000, 7 * second) != null ||
            stats.SampleVideoBytes(true, null, 8 * second) != null ||
            stats.SampleVideoBytes(true, 11_000_000, 9 * second) != null ||
            stats.TakeVideoInterval().Mbps != 24)
            throw new Exception("Invalid byte deltas leaked into the next bitrate reading.");

        byte[] bytes = Convert.FromHexString("000000010910000000016742C033DA00A002D6C05A808080A0000003002000000F11E306540000000168CE3C80");
        byte[] avc = [1, 66, 192, 51, 255, 225, 0, 27, ..bytes[10..37]];
        var baseline = GStreamerH264Headers.ParseSequence(bytes, false, out _);
        if (baseline?.VideoCodec != "H.264 Constrained Baseline Profile 5.1" ||
            GStreamerH264Headers.ParseSequence(avc, true, out _) != baseline ||
            GStreamerH264Headers.ParseSequence(bytes[..17], false, out _) != null)
            throw new Exception("The codec label requires a complete AVC or Annex B sequence header.");
        bytes[11] = 77;
        bytes[12] = 0x40;
        if (GStreamerH264Headers.ParseSequence(bytes, false, out _)?.VideoCodec != "H.264 Main Profile 5.1")
            throw new Exception("The received Main profile was not identified.");
        bytes[12] = 0x80;
        if (GStreamerH264Headers.ParseSequence(bytes, false, out _)?.VideoCodec != baseline.VideoCodec)
            throw new Exception("The profile constraint flags were ignored.");
        Console.WriteLine("PASS live Xbox bitrate, interval accounting and received H.264 profile.");
    }
}
