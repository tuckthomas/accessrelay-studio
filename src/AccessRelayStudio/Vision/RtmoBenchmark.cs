using System.Diagnostics;
using Microsoft.Win32;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

internal sealed record RtmoSelection(RtmoLibrary Library, RtmoModel Model);
internal sealed record RtmoTiming(string Id, string Hash, int Count, double MedianMs, double P95Ms, double MeanMs, int People)
{
    public double? P99Ms { get; init; }
    public double? CpuMs { get; init; }
    public long? PeakWorkingSet { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? Runtime { get; init; }
}
internal sealed record RtmoReport(VisionExecutionProvider Provider, string Device, DateTimeOffset MeasuredAt,
    string Source, RtmoTiming[] Samples)
{
    internal static string DeviceKey(VisionExecutionProvider provider)
    {
        string key = $"{Environment.MachineName}/{Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")}/{Environment.ProcessorCount}";
        if (provider == VisionExecutionProvider.Cpu) return key;
        try
        {
            using var adapters = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            foreach (string id in adapters?.GetSubKeyNames().Where(s => int.TryParse(s, out _)).Order() ?? Enumerable.Empty<string>())
            {
                using var adapter = adapters!.OpenSubKey(id);
                if (adapter?.GetValue("DriverDesc") is string name)
                    key += $"/{name}/{adapter.GetValue("DriverVersion")}";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { Trace.TraceInformation("Display adapter metadata unavailable."); }
        return key;
    }
}

internal static class RtmoBenchmark
{
    // Preload the frames. Time the same crop, input transform, inference, decoding
    // and coordinate mapping as the live worker, excluding model startup and file IO.
    internal static RtmoTiming Measure(RtmoLibrary library, RtmoModel model, VisionExecutionProvider provider,
        IReadOnlyList<CapturedCropFrame> frames, int count, CancellationToken stop)
    {
        if (frames.Count == 0 || count < 20) throw new ArgumentException("Supply frames and at least 20 measurements.");
        using var analysis = new VisionAnalysisModels(VisionSharedModels.BodyPose, provider,
            poseOnly: true, rtmo: new(library, model));
        byte[] pixels = new byte[model.Size * model.Size * 4];
        var crop = new VisionCrop(0, 0, 1, 1);
        var times = new double[count];
        using var process = Process.GetCurrentProcess();
        TimeSpan startCpu = default;
        int people = 0;
        for (int i = -10; i < count; i++)
        {
            stop.ThrowIfCancellationRequested();
            var f = frames[Math.Abs(i) % frames.Count];
            if (f.Stride != f.Width * 4 || f.Pixels.Length < checked(f.Stride * f.Height))
                throw new InvalidDataException("Expected a tightly packed BGRA frame.");
            using var frame = new CapturedVisionFrame(f.Pixels, f.Width, f.Height, 0, i, 0, static () => { });
            if (i == 0) startCpu = process.TotalProcessorTime;
            long start = Stopwatch.GetTimestamp();
            var (w, h) = VisionPoseWorker.Prepare(frame, crop, pixels, model.Size);
            var poses = VisionPoseWorker.Analyze(analysis, pixels, w, h, crop, stop);
            if (i < 0) continue;
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            people += poses.Length;
        }
        process.Refresh();
        var cpu = (process.TotalProcessorTime - startCpu).TotalMilliseconds;
        Array.Sort(times);
        return new(model.Id, model.Hash, count, (times[(count - 1) / 2] + times[count / 2]) / 2,
            times[(int)Math.Ceiling(.95 * count) - 1], times.Average(), people)
        {
            P99Ms = times[(int)Math.Ceiling(.99 * count) - 1], CpuMs = cpu,
            PeakWorkingSet = process.PeakWorkingSet64, Width = frames[0].Width, Height = frames[0].Height,
            Runtime = typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly.GetName().Version?.ToString()
        };
    }
}
