using System.Diagnostics;

namespace AccessRelayStudio.Diagnostics;

// Accessed on the desktop dispatcher. Sample only for a preview or an opted-in report.
internal sealed class DiagnosticSession(Func<int[]> webViewProcesses)
{
    private long _start = Stopwatch.GetTimestamp();
    private long? _frameMs;
    private string? _webViewVersion, _lastFailure;
    private int _failures;
    private PlaybackSummary? _playback;

    // Opening the editor later from Player Home (or choosing Retry) must
    // exclude time the user spent on another screen. Keep a delivered result.
    internal void BeginEditorAttempt()
    {
        if (_frameMs == null) _start = Stopwatch.GetTimestamp();
    }

    internal long FirstFrame(string? version)
    {
        _frameMs ??= (long)Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        _webViewVersion = version?.Split(' ')[0];
        return _frameMs.Value;
    }

    internal void Failure(string category)
    {
        _lastFailure = category;
        _failures++;
    }

    internal void PlaybackInterrupted(string category)
    {
        var next = new PlaybackSummary((_playback?.Interruptions ?? 0) + 1, category);
        if (next.Valid()) _playback = next;
    }

    internal async Task<DiagnosticReport> CollectAsync(string kind, CancellationToken cancellation)
    {
        Reading? first = null;
        if (kind != "failure")
        {
            first = Read();
            await Task.Delay(kind == "manual" ? 1500 : 10000, cancellation);
        }
        cancellation.ThrowIfCancellationRequested();
        var last = Read();
        return new(DiagnosticReport.CurrentSchema, kind,
            DiagnosticReport.VersionNumber(BuildInfo.Version, true) ?? "local", Environment.OSVersion.Version.Build,
            DiagnosticReport.VersionNumber(_webViewVersion), Environment.ProcessorCount,
            _frameMs is <= 86400000 ? _frameMs : null, _failures, _lastFailure, last?.Sample(first), _playback);
    }

    private Reading? Read()
    {
        try { return Reading.Take(webViewProcesses()); }
        catch (Exception)
        {
            // A WebView process may already have exited. Clearly label a host-only reading.
            try { return Reading.Take([]); }
            catch (Exception) { return null; }
        }
    }

    // PIDs and process start times are used only in memory to reject mismatched CPU samples.
    private sealed record Reading(long Tick, (int Id, long Start)[] Processes, double CpuMs, long Bytes, long Handles, int Threads)
    {
        internal static Reading Take(int[] children)
        {
            var ids = children.Append(Environment.ProcessId).Distinct().Order().ToArray();
            var keys = new (int, long)[ids.Length];
            long bytes = 0, handles = 0;
            int threads = 0;
            double cpu = 0;
            for (int i = 0; i < ids.Length; i++)
            {
                using var process = Process.GetProcessById(ids[i]);
                keys[i] = (ids[i], process.StartTime.Ticks);
                cpu += process.TotalProcessorTime.TotalMilliseconds;
                bytes += process.PrivateMemorySize64;
                handles += process.HandleCount;
                threads += process.Threads.Count;
            }
            return new(Stopwatch.GetTimestamp(), keys, cpu, bytes, handles, threads);
        }

        internal ResourceSample Sample(Reading? first)
        {
            double ms = first == null ? 0 : Stopwatch.GetElapsedTime(first.Tick, Tick).TotalMilliseconds;
            double? percent = first != null && ms is >= 500 and <= 60000 && Processes.SequenceEqual(first.Processes)
                ? Math.Round(Math.Clamp((CpuMs - first.CpuMs) * 100 / (ms * Environment.ProcessorCount), 0, 100), 3) : null;
            return new(Processes.Length > 1 ? "studioAndWebView" : "studio", Processes.Length,
                ms > 60000 ? 0 : (long)ms, percent, Bytes / 1048576, Handles, Threads);
        }
    }
}
