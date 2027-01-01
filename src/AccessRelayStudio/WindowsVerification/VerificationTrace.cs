using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;
using AccessRelayStudio.Core;

// Two boundary events keep trace coverage independent of the first and last GC.
// This belongs only to the offline verifier. Never infer process identity from a PID alone.
[EventSource(Name = "AccessRelay-Verification")]
internal sealed class VerificationTrace : EventSource
{
    private VerificationTrace() { }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void GetSystemTimePreciseAsFileTime(out long time);

    internal static IDisposable? Open()
    {
        if (Environment.GetEnvironmentVariable("ACCESSRELAY_GC_TRACE") != "1") return null;
        var events = new VerificationTrace();
        if (!events.IsEnabled()) throw new InvalidOperationException("Enable AccessRelay-Verification in the EventPipe session.");
        long birth = BenchmarkProcess.StartFileTimeUtc ?? throw new InvalidOperationException("No process creation time.");
        long left = Stopwatch.GetTimestamp();
        GetSystemTimePreciseAsFileTime(out long fileTime);
        long right = Stopwatch.GetTimestamp();
        long estimate = left + (right - left) / 2 -
            (long)Math.Round((fileTime - birth) * (double)Stopwatch.Frequency / TimeSpan.TicksPerSecond);
        events.CoverageBegin(birth, estimate, Stopwatch.Frequency, right - left, Environment.ProcessId);
        return new Close(events);
    }

    private sealed class Close(VerificationTrace events) : IDisposable
    {
        public void Dispose()
        {
            events.CoverageEnd(Environment.ProcessId);
            events.Dispose();
        }
    }

    [Event(1)]
    public void CoverageBegin(long fileTime, long processStart, long frequency, long clockReadTicks, int pid) =>
        WriteEvent(1, fileTime, processStart, frequency, clockReadTicks, pid);

    [Event(2)]
    public void CoverageEnd(int pid) => WriteEvent(2, pid);

    [NonEvent]
    internal static void Probe()
    {
        if (Environment.GetEnvironmentVariable("ACCESSRELAY_GC_TRACE") != "1")
            throw new InvalidOperationException("The GC probe requires verifier tracing.");
        for (int i = 0; i < 3; i++)
        {
            byte[] buffer = GC.AllocateUninitializedArray<byte>(128 * 1024);
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.KeepAlive(buffer);
        }
        Console.WriteLine("PASS three deliberate blocking collections in the verifier process.");
    }
}
