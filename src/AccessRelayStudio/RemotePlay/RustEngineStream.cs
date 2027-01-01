using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct StreamSummary
    {
        public long At;
        public uint Flags, Samples;
        public double Uncertainty, Adjustment, Rtt, Jitter, Decode, Fps, Loss;
        public uint Failure, Reserved;

        internal readonly StreamTelemetryAssessment Display(bool enabled, DirectStreamMetrics? direct)
        {
            if (!enabled) return new("disabled", "Stream statistics monitoring is off.", true, 0, null, 0);
            bool window = (Flags & 8) != 0;
            if (At <= 0 || Stopwatch.GetElapsedTime(At).TotalSeconds is < 0 or > 3)
                return new("unavailable", Failure switch
                {
                    1 => "Windows OCR language support is unavailable.",
                    2 => "No complete statistics found. Enable the Xbox overlay or adjust its region.",
                    3 => "Windows OCR could not read the statistics overlay.",
                    _ => "Waiting for fresh stream statistics. Automatic tuning is paused."
                }, false, 0, null, 0);
            if (window || direct is not null && Math.Abs((double)direct.CaptureTimestamp - At) > 2 * Stopwatch.Frequency)
                direct = null;
            var overlay = (Flags & 16) == 0 ? null : new StreamTelemetryReading(At, Rtt, Jitter, Decode, Fps,
                (Flags & 32) != 0 ? Loss : null, "Xbox overlay / Windows OCR", "");
            bool adapt = (Flags & 1) != 0, blocked = (Flags & 2) != 0;
            string message = blocked ? "Stream timing is unstable. Automatic timing is paused." :
                adapt ? "Stream timing is stable." : (Flags & 4) != 0 ? "Stream timing is changing." :
                "Waiting for a stable measurement window before automatic tuning.";
            return new(blocked ? "unstable" : adapt ? "stable" : "degraded", message, adapt, Uncertainty, overlay, (int)Samples)
            {
                Direct = direct, VideoGap = direct?.VideoGap, ExecutionBlockReason = blocked ? message : null
            };
        }
    }
}
