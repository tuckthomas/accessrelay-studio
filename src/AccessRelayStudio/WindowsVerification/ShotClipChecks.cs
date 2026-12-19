using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using EliteScriptStudio.Core;
using EliteScriptStudio.Vision;

// No capture session, device, window or network. Only synthetic samples or saved BGRA input.
internal static class ShotClipChecks
{
    private static long At(int ms) => Stopwatch.Frequency * (10_000L + ms) / 1000;
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    private static void Capture(ShotClipRecording recording, byte[] pixels, int width, int height, long ticks, int sequence)
    {
        using var frame = new CapturedVisionFrame(pixels, width, height, ticks, sequence, 9, () => { });
        var signal = new VisionSignalObservation(sequence, ticks, false, null, 0, 0, 0, null, 0, 0, "No meter.");
        recording.Capture(frame, ticks + 1, 1, signal, null, null, default, null, true, false, false, null);
    }

    private static JsonElement Load(string directory, string file) =>
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(directory, file)));

    private static void Finish(ShotClipRecording recording)
    {
        recording.Stop();
        Check(recording.Completion.Wait(30000), "Clip writer timed out.");
        Check(recording.Snapshot is { IsFinalized: true, Failed: false }, recording.Snapshot.Message);
    }

    internal static void Run(string parent, string? source)
    {
        if (source is not null) { Replay(parent, source); return; }
        DirectStreamChecks.CheckDiagnosticTriggers(parent);
        var arbiter = new ControllerOutputArbiter(Stopwatch.Frequency);
        arbiter.Configure(VisionSettings.Default, new() { Kind = VisionActionKind.RightStickStroke, TriggerPaddle = PaddleButtons.LargeRight });
        var pixels = new byte[320 * 180 * 4];
        using (var idle = new ShotClipRecording(parent, new { fixture = "idle" }, arbiter.Diagnostics, DiagnosticVideoPipeline.Encoder(320, 180)))
        {
            Capture(idle, pixels, 320, 180, At(0), 1);
            Finish(idle);
            Check(!Directory.EnumerateFiles(idle.DirectoryPath, "shot-*").Any()
                && idle.Snapshot is { SavedClips: 0, StoredFrames: 0 }, "Idle video reached disk.");
        }

        foreach (bool software in new[] { false, true })
        {
            using var r = new ShotClipRecording(parent, new { fixture = "overlap" }, arbiter.Diagnostics, DiagnosticVideoPipeline.Encoder(320, 180, software));
            string folder = r.DirectoryPath;
            long generation = arbiter.Status.SessionGeneration;
            var trigger = new VisionTriggerSample(At(500), 0, 0, 0, 0);
            var receipt = new VisionActionReceipt(1, generation, 7, At(540), At(610), At(690), 80, .85, "test")
            {
                TriggerSample = trigger, Outcome = VisionActionOutcome.Cancelled, CancellationReason = "Lost meter."
            };
            for (int i = 0; i <= 53; i++)
            {
                if (i == 5 || i == 9 || i == 52)
                {
                    // Tap begins and ends between frames, even with output unavailable.
                    arbiter.Sample(default, default, true, false, false, At(i * 100), null, PaddleButtons.LargeRight);
                    arbiter.Sample(default, default, true, false, false, At(i * 100 + 1), null, PaddleButtons.LargeRight);
                    arbiter.Sample(default, default, true, false, false, At(i * 100 + 2));
                }
                if (i == 7) arbiter.Diagnostics.Attempt(receipt);
                if (i == 13)
                {
                    r.Feedback(receipt with { SessionGeneration = generation + 1 }, At(1100), new { timing = "wrong" });
                    r.Feedback(receipt, At(1200), new { timing = "early", correction = 2 });
                }
                Array.Fill(pixels, (byte)(i * 4));
                Capture(r, pixels, 320, 180, At(i * 100), i);
                Check(SpinWait.SpinUntil(() => r.Snapshot.ObservedFrames >= i + 1 || r.Snapshot.Failed, 5000), "Encoder stalled.");
                Check(!r.Snapshot.Failed, r.Snapshot.Message);
            }
            Finish(r);
            var index = Load(folder, "diagnostic.json");
            Check(index.GetProperty("clips").GetArrayLength() == 3 && r.Snapshot is { SavedClips: 3, DroppedFrames: 0 },
                "Held trigger duplicated a cut or a between-frame press was lost.");
            Check(!Directory.EnumerateFiles(folder, "*.gz").Any() && !Directory.EnumerateFiles(folder, "*.tmp").Any(),
                "Clip capture left still images or unfinished video.");
            int[] first = [2, 6, 49], last = [17, 49, 53];
            string[] reasons = ["feedback", "timeout", "stopped"];
            for (int i = 0; i < 3; i++)
            {
                var clip = index.GetProperty("clips")[i];
                var report = Load(folder, clip.GetProperty("report").GetString()!);
                var frames = report.GetProperty("frames");
                Check(frames[0].GetProperty("sequence").GetInt32() == first[i]
                    && frames[frames.GetArrayLength() - 1].GetProperty("sequence").GetInt32() == last[i]
                    && frames.GetArrayLength() == last[i] - first[i] + 1 && clip.GetProperty("endReason").GetString() == reasons[i],
                    $"Wrong window for clip {i + 1}.");
                Check(frames[0].GetProperty("signal").GetProperty("message").GetString() == "No meter."
                    && new FileInfo(Path.Combine(folder, clip.GetProperty("video").GetString()!)).Length > 128, "Missing decision or video.");
                if (i == 0) Check(report.GetProperty("feedback").GetProperty("timing").GetString() == "early"
                    && report.GetProperty("attempt").GetProperty("cancellationReason").GetString() == "Lost meter.", "Lost feedback or receipt.");
                else Check(report.GetProperty("feedback").ValueKind == JsonValueKind.Null, "Feedback crossed between attempts.");
            }
            Console.WriteLine($"SUCCESS {index.GetProperty("encoder")} {folder}");
        }
    }

    // Optional real-time load check using a small, reusable subset of an existing recording.
    private static void Replay(string parent, string source)
    {
        var originals = Directory.EnumerateFiles(source, "*.bgra.gz").Order().Take(12).Select(path =>
        {
            using var gzip = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            using var bytes = new MemoryStream();
            gzip.CopyTo(bytes);
            return bytes.ToArray();
        }).ToArray();
        Check(originals.Length > 0 && originals.All(p => p.Length == 2560 * 1440 * 4), "Expected 1440p BGRA8 samples.");
        var events = new VisionDiagnosticEvents();
        using var r = new ShotClipRecording(parent, new { fixture = "1440p60" }, events, DiagnosticVideoPipeline.Encoder(2560, 1440));
        var clock = Stopwatch.StartNew();
        const int count = 360;
        for (int i = 0; i < count; ++i)
        {
            int sleep = (int)(i * 1000.0 / 60 - clock.Elapsed.TotalMilliseconds);
            if (sleep > 0) Thread.Sleep(sleep);
            long ticks = At(0) + i * Stopwatch.Frequency / 60;
            if (i == 60) events.Press(1, new(ticks, 0, 0, 0, 0));
            Capture(r, originals[i % originals.Length], 2560, 1440, ticks, i);
        }
        Finish(r);
        Console.WriteLine(JsonSerializer.Serialize(r.Snapshot));
        Check(r.Snapshot is { SavedClips: 1, StoredFrames: 259, DroppedFrames: 0 }, "Unexpected video loss at 1440p60.");
    }
}
