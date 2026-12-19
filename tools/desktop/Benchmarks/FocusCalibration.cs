using System.Diagnostics;
using System.IO;
using System.Windows.Automation;

internal sealed record ScopedObservation(int Attempt, long KeyTicks, long DomTicks, double ContentLookupMs,
    double FocusCheckMs, bool UiaFocused, double PipeMs);
internal sealed record FocusObservation(int Attempt, long KeyTicks, long AccessibleTicks, long OutlineTicks,
    double ContentLookupMs, double FocusCheckMs, double OutlineCheckMs);

internal static partial class WindowsObserver
{
    private static void Expect(Process driver, string command)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(command == "ready" ? 10 : 3));
        if (command != "ready") driver.StandardInput.WriteLine(command);
        if (driver.StandardOutput.ReadLineAsync(deadline.Token).AsTask().GetAwaiter().GetResult() != command)
            throw new InvalidDataException("Isolated focus driver stopped at " + command);
    }

    private static Process? BeginScoped(Run run)
    {
        if (run.ScopedPort == null) return null;
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        foreach (var arg in new[] { "tools/desktop/Benchmarks/FocusCalibration.cjs", run.ScopedPort.ToString()!,
            run.Browser.ToString(), run.ScopedRoot! }) start.ArgumentList.Add(arg);
        var driver = Process.Start(start) ?? throw new InvalidOperationException("No isolated focus driver.");
        try { Expect(driver, "ready"); return driver; }
        catch { driver.StandardInput.Close(); driver.Dispose(); throw; }
    }

    // Deliberately separate from scored launches. WGC needs time to initialize and
    // adds measurable GPU work. Never direct a click or key to a background HWND.
    private static void ObserveFocus(nint window, Stopwatch timer, Run run, AutomationElement root, string content,
        AutomationElement first, AutomationElement next)
    {
        using var driver = BeginScoped(run);
        var rect = next.Current.BoundingRectangle;
        int x = (int)Math.Floor(rect.Left - 4.5 * GetDpiForWindow(window) / 96);
        int y = (int)(rect.Top + rect.Height / 2);
        var command = new ProcessStartInfo(run.FrameHelper!)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var arg in new[] { "--focus-frames", window.ToString(), run.Host.ToString(), x.ToString(), y.ToString(), run.FrameCsv })
            command.ArgumentList.Add(arg);
        using var observer = Process.Start(command) ?? throw new InvalidOperationException("Frame observer unavailable.");
        try
        {
            var waiting = Stopwatch.StartNew();
            while (!File.Exists(run.FrameCsv + ".ready"))
            {
                if (observer.HasExited || waiting.Elapsed.TotalSeconds > 6) { run.Failure = "frame-observer-start"; return; }
                Thread.Sleep(10);
            }
            for (int i = 1; i <= 30; i++)
            {
                if (observer.HasExited) { run.Failure = "frame-observer-exit"; return; }
                long before = Stopwatch.GetTimestamp();
                if (Find(root, content) == null) { run.Failure = "lost-content"; return; }
                double lookup = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                if (driver != null)
                {
                    Expect(driver, "reset");
                    Thread.Sleep(90);
                    long ping = Stopwatch.GetTimestamp();
                    Expect(driver, "ping");
                    double pipe = Stopwatch.GetElapsedTime(ping).TotalMilliseconds;
                    long sent = Stopwatch.GetTimestamp();
                    Expect(driver, "tab");
                    long focus = Stopwatch.GetTimestamp();
                    bool uia = next.Current.HasKeyboardFocus && !next.Current.IsOffscreen;
                    double cost = Stopwatch.GetElapsedTime(focus).TotalMilliseconds;
                    run.KeyCount++;
                    run.ScopedCalibration.Add(new(i, sent, focus, lookup, cost, uia, pipe));
                    Thread.Sleep(110);
                    continue;
                }
                if (!SelectWorkspace(window, run.Host, first))
                {
                    run.Failure = GetForegroundWindow() != window ? "interrupted-foreground" :
                        GetAncestor(WindowFromPoint(new() { X = x, Y = y }), 2) != window ? "interrupted-covered" :
                        first.Current.Name != "Dashboard" ? "interrupted-label" : "interrupted-controls";
                    return;
                }
                for (int n = 0; n < 100 && (!first.Current.HasKeyboardFocus || Outline(window, next)); n++) Thread.Sleep(10);
                if (!first.Current.HasKeyboardFocus || Outline(window, next)) { run.Failure = "reset-focus"; return; }
                Thread.Sleep(60);
                run.KeyMs ??= timer.Elapsed.TotalMilliseconds;
                long key = Stopwatch.GetTimestamp();
                if (!Navigate(window, run)) { run.Failure = "key-rejected"; return; }
                run.KeyCount++;
                long accessible = 0, outline = 0;
                while (Stopwatch.GetElapsedTime(key).TotalSeconds < 2)
                {
                    if (GetForegroundWindow() != window || !BelongsTo(window, run.Host)) { run.Failure = "interrupted"; return; }
                    long check = Stopwatch.GetTimestamp();
                    bool focused = next.Current.HasKeyboardFocus && !next.Current.IsOffscreen;
                    long checkedAt = Stopwatch.GetTimestamp();
                    if (focused)
                    {
                        if (accessible == 0) accessible = checkedAt;
                        if (Outline(window, next))
                        {
                            outline = Stopwatch.GetTimestamp();
                            run.InteractiveMs ??= timer.Elapsed.TotalMilliseconds;
                            run.Calibration.Add(new(i, key, accessible, outline, lookup,
                                Stopwatch.GetElapsedTime(check, checkedAt).TotalMilliseconds,
                                Stopwatch.GetElapsedTime(checkedAt, outline).TotalMilliseconds));
                            break;
                        }
                    }
                    Thread.Sleep(10);
                }
                if (outline == 0) { run.Failure = "focus-unchanged"; return; }
                Thread.Sleep(80);
            }
        }
        finally
        {
            if (driver != null)
            {
                driver.StandardInput.Close();
                if (!driver.WaitForExit(3000) || driver.ExitCode != 0) run.Failure ??= "scoped-tab-exit";
            }
            File.WriteAllText(run.FrameCsv + ".end", "");
            if (!observer.WaitForExit(5000) || observer.ExitCode != 0) run.Failure ??= "frame-observer-close";
        }
    }
}
