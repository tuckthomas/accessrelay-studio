using System.Diagnostics;
using System.Text.Json;

namespace AccessRelayStudio.Core;

/// <summary>Opt-in local phase timings. Only fixed stage names, counts and versions belong here.</summary>
internal static class BenchmarkTrace
{
    private static readonly StreamWriter? Output = Open();
    internal static bool Enabled => Output is not null;

    private static StreamWriter? Open()
    {
        var path = Environment.GetEnvironmentVariable("ACCESSRELAY_BENCHMARK_TRACE");
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return new(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true }; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }

    internal static IDisposable? Measure(string stage) => Enabled ? new Timing(stage) : null;

    private sealed class Timing(string stage) : IDisposable
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;
        private readonly long _start = Stopwatch.GetTimestamp();
        public void Dispose() => Record(stage, new { elapsedMs = Stopwatch.GetElapsedTime(_start).TotalMilliseconds, startThread = _thread });
    }

    internal static void Record(string stage, object? details = null)
    {
        if (Output is null) return;
        try
        {
            lock (Output) Output.WriteLine(JsonSerializer.Serialize(new
            {
                utc = DateTime.UtcNow, ticks = Stopwatch.GetTimestamp(), thread = Environment.CurrentManagedThreadId, stage, details
            }));
        }
        catch (IOException) { /* Diagnostics must never block cleanup on a full disk. */ }
    }
}

internal static class BenchmarkProcess
{
    // This value identifies the process lifetime across PID reuse. It is never
    // used as a clock for frame durations or subtracted from QPC timestamps.
    internal static readonly long? StartFileTimeUtc = ReadDiagnosticProcessStart();
    private static long? ReadDiagnosticProcessStart()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.StartTime.ToFileTimeUtc();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
