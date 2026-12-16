using System.Diagnostics;
using System.IO;

internal sealed class PlaybackRun(int seconds, int port, bool cpu, bool outage)
{
    private string _root = "";

    internal void Configure(ProcessStartInfo host, string fixture)
    {
        _root = fixture;
        string path = host.WorkingDirectory;
        if (port is < 1024 or > 65535 || seconds is < 30 or > 900 ||
            !File.Exists(Path.Combine(path, "Fixtures", "bars-320x180.h264")) ||
            !File.Exists(Path.Combine(fixture, "fixture-hd")) ||
            !System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(path, "AccessRelayStudio.dll"))).Contains("PlaybackFixture"))
            throw new ArgumentException("Use the fixture-only player, a fresh HD verification root and a loopback debug port.");
        foreach (var value in new[] { "--ui-offline", "--verify-local-player", "--ui-debug-port", port.ToString() })
            host.ArgumentList.Add(value);
    }

    internal void Measure(Run run, Process host, string directory, Func<string, Sample> take)
    {
        string csv = Path.Combine(directory, run.Id + "-playback.jsonl");
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "tools/desktop/Benchmarks/PlaybackRun.cjs", port.ToString(), run.Browser.ToString(),
            _root, seconds.ToString(), cpu ? "cpu" : "auto", csv, outage ? "outage" : "normal" })
            start.ArgumentList.Add(arg);
        using var driver = Process.Start(start) ?? throw new InvalidOperationException("No isolated player driver.");
        driver.OutputDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine(e.Data); };
        driver.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.Error.WriteLine(e.Data); };
        driver.BeginOutputReadLine();
        driver.BeginErrorReadLine();
        var elapsed = Stopwatch.StartNew();
        long next = 0;
        while (!driver.HasExited && !host.HasExited && elapsed.Elapsed.TotalSeconds < seconds + 150)
        {
            take("workload");
            next += 1000;
            if (driver.WaitForExit(Math.Max(0, (int)(next - elapsed.ElapsedMilliseconds)))) break;
        }
        if (driver.HasExited) driver.WaitForExit();
        if (host.HasExited) run.Failure ??= "early-exit";
        if (!driver.HasExited) run.Failure ??= "workload-timeout";
        else if (driver.ExitCode != 0 || !File.Exists(csv)) run.Failure ??= "workload-failed";
    }
}
