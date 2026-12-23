using System.Diagnostics;
using System.Globalization;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;

internal static class GameRecordingChecks
{
    // One self-contained 320x180 picture. Enough to test files, limits and recovery without a console or an encoder.
    private static readonly byte[] Bars = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "bars-320x180.h264"));
    private const string Caps = "video/x-h264, stream-format=(string)byte-stream, alignment=(string)au, width=(int)320, height=(int)180";

    internal static void Run(string directory)
    {
        directory = Path.GetFullPath(directory);
        if (Directory.Exists(directory)) throw new IOException("Use a new directory for the recording check.");
        CheckInputLog();
        CheckTimingAndSizeChange(directory);
        CheckNoPicture(directory);
        CheckLowDisk(directory);
        CheckCopyCost(directory);
        Console.WriteLine("PASS game recording checks.");
    }

    private static GameRecorder Start(string directory, GameInputLog? input = null) =>
        new(directory, new("Synthetic", "copy", "test-plugin", new { profile = new { id = "p1", name = "Test shot" } }), input, 0);
    private static void Finish(GameRecorder recorder)
    {
        recorder.Stop();
        if (!recorder.Completion.Wait(TimeSpan.FromSeconds(60))) throw new Exception("The recording did not finish.");
    }

    private static void CheckInputLog()
    {
        var log = new GameInputLog();
        var idle = new GameInputEntry(1, 1, default, default, PaddleButtons.None, true, true);
        for (int i = 0; i < 100; i++) log.Record(idle with { SampleTicks = i });
        log.Record(idle with { Physical = new() { Buttons = 1 } });
        int read = 0;
        while (log.TryRead(out _)) read++;
        if (read != 2) throw new Exception($"Expected only controller changes, got {read}.");
        for (int i = 0; i < 40000; i++) log.Record(idle with { Physical = new() { LeftX = (short)(i % 30000) } });
        for (read = 0; log.TryRead(out _);) read++;
        if (read != 16384 || log.Missed != 40000 - 16384) throw new Exception("A full controller log must drop and count.");
        Console.WriteLine("PASS controller log keeps changes only and never grows.");
    }

    private static void CheckTimingAndSizeChange(string directory)
    {
        var input = new GameInputLog();
        var recorder = Start(directory, input);
        if (!recorder.TakeKeyframeRequest() || recorder.TakeKeyframeRequest()) throw new Exception("Expected one request for a complete picture.");
        input.Record(new(1, 1, default, default, PaddleButtons.None, true, true));
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 60;
        recorder.Offer(Bars, start - step, 0, null);
        for (int i = 0; i < 300; i++)
        {
            // A half-second gap must stay a half-second gap in the finished file.
            long at = start + i * step + (i >= 100 ? Stopwatch.Frequency / 2 : 0);
            recorder.Offer(Bars, at, i, i < 200 ? Caps : Caps + ", profile=(string)main");
            if (i == 10) input.Record(new(at, at + 5, new() { Buttons = 0x1000 }, new() { Buttons = 0x1000 }, PaddleButtons.LargeRight, true, true));
        }
        if (recorder.TakeKeyframeRequest()) throw new Exception("A running recording must not keep asking for complete pictures.");
        Finish(recorder);
        var status = recorder.Status;
        var manifest = GameRecorder.ReadManifest(status.Folder) ?? throw new Exception("Missing recording details.");
        var frames = File.ReadAllLines(Path.Combine(status.Folder, GameRecorder.FramesName));
        var controls = File.ReadAllLines(Path.Combine(status.Folder, GameRecorder.InputName));
        if (status is not { Failed: false, IsFinished: true, Frames: 300, MissedFrames: 0, Width: 320, Height: 180 } ||
            !manifest.Finished || manifest.Segments is not [{ Frames: 200, Complete: true, File: "game.mp4" }, { Frames: 100, Complete: true, File: "game-2.mp4" }] ||
            manifest.StartTicks != start || manifest.Context is not { } context || context.GetProperty("profile").GetProperty("name").GetString() != "Test shot" ||
            frames.Length != 301 || controls.Length != 3)
            throw new Exception($"Unexpected recording: {status} {frames.Length} {controls.Length}");
        double gap = double.Parse(frames[101].Split(',')[1], CultureInfo.InvariantCulture) - double.Parse(frames[100].Split(',')[1], CultureInfo.InvariantCulture);
        if (Math.Abs(gap - 516.667) > .01) throw new Exception($"A gap moved: {gap} ms.");
        Console.WriteLine("PASS frame times, controller changes, details and a changed picture format. " + status.Folder);
    }

    private static void CheckNoPicture(string directory)
    {
        var recorder = Start(directory);
        recorder.SourceEnded("The Xbox connection ended.");
        Finish(recorder);
        if (recorder.Status is not { Failed: true, Frames: 0, IsFinished: true } || Directory.Exists(recorder.Status.Folder)) throw new Exception("An empty recording must say so.");
        Console.WriteLine("PASS a recording without video reports it.");
    }

    private static void CheckLowDisk(string directory)
    {
        try { _ = new GameRecorder(directory, new("Synthetic", "copy"), null, long.MaxValue); }
        catch (InvalidOperationException) { Console.WriteLine("PASS a nearly full drive is refused."); return; }
        throw new Exception("A nearly full drive was accepted.");
    }

    // The stream thread pays only for this copy. A 1440p60 picture averages 53 KB and a complete one can pass 500 KB.
    private static void CheckCopyCost(string directory)
    {
        var recorder = Start(directory);
        var picture = new byte[53_000];
        Bars.CopyTo(picture, 0);
        var times = new double[400];
        for (int i = 0; i < times.Length; i++)
        {
            long before = Stopwatch.GetTimestamp();
            recorder.Offer(picture, before, i, i == 0 ? Caps : null);
            times[i] = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
            Thread.Sleep(2);
        }
        Finish(recorder);
        Array.Sort(times);
        Console.WriteLine(FormattableString.Invariant($"Copy cost per 53 KB picture: median {times[200]:0.0000} ms, p99 {times[396]:0.0000} ms, max {times[^1]:0.0000} ms."));
    }

    // Past 4 GB the MP4 needs 64-bit positions. A game reaches that in about 20 minutes.
    internal static void RunLarge(string directory, double gigabytes)
    {
        var recorder = Start(directory);
        var picture = new byte[2_000_000];
        // Filler after the picture is valid H.264 (NAL type 12) and costs nothing to make.
        picture.AsSpan().Fill(0xff);
        Bars.CopyTo(picture, 0);
        new byte[] { 0, 0, 0, 1, 12 }.CopyTo(picture, Bars.Length);
        picture[^1] = 0x80;
        long start = Stopwatch.GetTimestamp(), step = Stopwatch.Frequency / 60;
        int count = (int)(gigabytes * 1e9 / picture.Length);
        for (int i = 0; i < count; i++)
        {
            while (recorder.Status.Frames < i - 30) Thread.Sleep(5);
            recorder.Offer(picture, start + i * step, i, Caps);
        }
        Finish(recorder);
        Console.WriteLine($"{recorder.Status}\n{Stopwatch.GetElapsedTime(start).TotalSeconds:0.0} s for {count} pictures.");
    }

    // Leaves the process running so a test can end it abruptly.
    internal static void RunUntilKilled(string directory)
    {
        var recorder = Start(directory);
        for (int i = 0; ; i++) { recorder.Offer(Bars, Stopwatch.GetTimestamp(), i, Caps); Thread.Sleep(16); if (i == 0) Console.WriteLine(recorder.Status.Folder); }
    }

    internal static void RunWindow(string directory, nint window, int seconds)
    {
        using var video = WindowGameVideo.Open(window);
        var recorder = new GameRecorder(directory, new("Window", video.Encoding), null, 0);
        video.Record(recorder);
        long start = Stopwatch.GetTimestamp();
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < seconds && !recorder.Status.IsFinished) Thread.Sleep(50);
        Console.WriteLine(FormattableString.Invariant($"{video.Encoding}: {(Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalSeconds / seconds * 100:0.0}% of one core, Windows delivered {video.Presented} pictures"));
        Finish(recorder);
        Console.WriteLine(recorder.Status);
    }
}
