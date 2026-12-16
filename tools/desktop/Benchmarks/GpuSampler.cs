using System.Diagnostics;
using System.Runtime.InteropServices;

// A separate diagnostic run. Wildcard PDH aggregation costs time, so these
// observations are never pooled with the default startup or CPU benchmarks.
internal sealed record AdapterSample(double Ms, string Phase, int Processes, long? PrivateWs, long? PrivateCommit,
    long? DedicatedBytes, long? SharedBytes, double QueryMs, double? BusiestEnginePercent, double? DecodePercent,
    double? EncodePercent, double? CopyPercent, double? ThreeDPercent);

internal sealed class GpuSampler : IDisposable
{
    [DllImport("pdh")] private static extern uint PdhOpenQueryW(nint source, nuint context, out nint query);
    [DllImport("pdh", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nuint context, out nint counter);
    [DllImport("pdh")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh")] private static extern uint PdhCloseQuery(nint query);
    [DllImport("pdh")] private static extern uint PdhGetFormattedCounterArrayW(
        nint counter, uint format, ref uint bytes, out uint items, nint buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct Item { public nint Name; public uint Status; public long Bytes; }

    private const uint NoData = 0x800007d5, InvalidData = 0xc0000bba;
    private readonly nint _query, _dedicated, _shared, _engine;
    private double _next;
    internal GpuSampler(bool engines = false)
    {
        Check(PdhOpenQueryW(0, 0, out _query));
        try
        {
            Check(PdhAddEnglishCounterW(_query, @"\GPU Process Memory(*)\Dedicated Usage", 0, out _dedicated));
            Check(PdhAddEnglishCounterW(_query, @"\GPU Process Memory(*)\Shared Usage", 0, out _shared));
            if (engines)
                Check(PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _engine));
            Check(PdhCollectQueryData(_query));
        }
        catch { Dispose(); throw; }
    }

    private static void Check(uint status)
    {
        if (status != 0) throw new InvalidOperationException($"Could not sample GPU memory (PDH 0x{status:x8}).");
    }

    private static long? Sum(nint counter, HashSet<int> live, Dictionary<string, double>? engines = null)
    {
        uint format = engines == null ? 0x400u : 0x8200u; // PDH_FMT_LARGE or uncapped double
        const uint moreData = 0x800007d2;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint bytes = 0;
            uint status = PdhGetFormattedCounterArrayW(counter, format, ref bytes, out _, 0);
            if (status is NoData or InvalidData || (status == 0 && bytes == 0)) return null;
            if (status != moreData) Check(status);
            var buffer = Marshal.AllocHGlobal(checked((int)bytes));
            try
            {
                status = PdhGetFormattedCounterArrayW(counter, format, ref bytes, out uint count, buffer);
                if (status == moreData) continue;
                if (status is NoData or InvalidData) return null;
                Check(status);
                long? total = null;
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<Item>(buffer + i * Marshal.SizeOf<Item>());
                    string name = Marshal.PtrToStringUni(item.Name) ?? "";
                    if (!name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) continue;
                    int end = name.IndexOf('_', 4);
                    if (end <= 4 || !int.TryParse(name.AsSpan(4, end - 4), out int id) || !live.Contains(id)) continue;
                    if (engines != null)
                    {
                        double value = BitConverter.Int64BitsToDouble(item.Bytes);
                        if (item.Status > 1 || value < 0 || !double.IsFinite(value)) continue;
                        string engine = name[(end + 1)..];
                        engines[engine] = engines.GetValueOrDefault(engine) + value;
                        continue;
                    }
                    if (item.Status > 1 || item.Bytes < 0) return null;
                    total = checked((total ?? 0) + item.Bytes);
                }
                return total;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return null;
    }

    internal void Observe(Run run, Sample sample)
    {
        if (sample.Phase == "close" || sample.Count == 0) return;
        if (sample.Ms < _next && sample.Phase is "launch" or "transition" or "settle-or-between") return;
        _next = sample.Ms + (sample.Phase == "launch" ? 75 : 850);
        long start = Stopwatch.GetTimestamp();
        var live = run.Processes.Where(p => p.ExitMs == null).Select(p => p.Pid).ToHashSet();
        var collected = PdhCollectQueryData(_query);
        if (collected is NoData or InvalidData)
        {
            // A wildcard instance may appear or exit between the two counter queries.
            // Preserve the RAM sample and flag the adapter values as unavailable.
            run.AdapterSamples.Add(new(sample.Ms, sample.Phase, sample.Count, sample.PrivateWs, sample.PrivateCommit,
                null, null, Stopwatch.GetElapsedTime(start).TotalMilliseconds, null, null, null, null, null));
            return;
        }
        Check(collected);
        long? dedicated = Sum(_dedicated, live), shared = Sum(_shared, live);
        var counters = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (_engine != 0) Sum(_engine, live, counters);
        double? Max(string kind) => counters.Where(p => p.Key.Contains("_engtype_" + kind, StringComparison.OrdinalIgnoreCase))
            .Select(p => (double?)p.Value).Max();
        run.AdapterSamples.Add(new(sample.Ms, sample.Phase, sample.Count, sample.PrivateWs, sample.PrivateCommit,
            dedicated, shared, Stopwatch.GetElapsedTime(start).TotalMilliseconds, Max(""), Max("VideoDecode"),
            Max("VideoEncode"), Max("Copy"), Max("3D")));
    }

    public void Dispose() => PdhCloseQuery(_query);
}
