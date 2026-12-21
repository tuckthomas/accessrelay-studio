using System.Diagnostics;
using AccessRelayStudio.Audio;
using NAudio.Wave;

internal static class NarrationChecks
{
    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }

    private static async Task Until(Func<bool> condition, string reason, int seconds = 4)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start).TotalSeconds > seconds) throw new TimeoutException(reason);
            await Task.Delay(5);
        }
    }

    private sealed class Output(Action<byte[]> capture) : INarrationOutput
    {
        public void Write(byte[] samples) => capture(samples);
        public Task DrainAsync(CancellationToken cancellation) => Task.CompletedTask;
        public void Dispose() { }
    }

    internal static async Task SilentPlayback()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var output = new NarrationSpeaker(0, stop.Token);
        output.Write(new byte[4800]);
        output.Write(new byte[4800]);
        await output.DrainAsync(stop.Token);
        Console.WriteLine("PASS shared Windows playback and drain using only zero samples at zero stream gain.");
    }

    private static void CheckPlaybackQueue()
    {
        using var stop = new CancellationTokenSource();
        var pcm = new NarrationPcm(stop.Token);
        var buffer = new byte[12];
        Array.Fill(buffer, (byte)99);
        pcm.Add([1, 2, 3, 4]);
        pcm.Add([5, 6]);
        Check(pcm.Read(buffer, 1, 8) == 8 && buffer.AsSpan(0, 10).SequenceEqual(new byte[] { 99, 1, 2, 3, 4, 5, 6, 0, 0, 99 }),
            "Streaming playback did not handle a temporary gap.");
        pcm.Add([7, 8, 9, 10]);
        pcm.Complete();
        Check(pcm.Read(buffer, 0, 2) == 2 && buffer[0] == 7 && pcm.Read(buffer, 0, 6) == 2 && buffer[0] == 9 &&
            pcm.Read(buffer, 0, 6) == 0, "The final chunk was lost or playback did not end.");
        var cancelled = new NarrationPcm(stop.Token);
        cancelled.Add([1, 2]);
        stop.Cancel();
        Check(cancelled.Read(buffer, 0, 2) == 0, "Canceled speech returned stale audio.");
        Console.WriteLine("PASS bounded PCM queue, streaming gaps, partial reads, interruption and drain.");
    }

    private sealed class FakeVoice(Action<string> render, Action close) : INarrationVoice
    {
        public async Task RenderAsync(string text, int rate, Action<byte[]> write, CancellationToken cancellation)
        {
            render(text);
            if (text == "slow") await Task.Delay(Timeout.Infinite, cancellation);
            if (text == "fault") throw new Exception("details must stay private");
            write([1, 0, 2, 0]);
        }
        public void Dispose() => close();
    }

    private static async Task VerifyWorker(NarrationVoices voices, NarrationSettings settings)
    {
        int opened = 0, played = 0;
        Process? worker = null;
        var timer = Stopwatch.StartNew();
        async Task<INarrationVoice> Open(NarrationSettings options, CancellationToken token)
        {
            var voice = (NeuralNarrationVoice)await voices.OpenAsync(options, token);
            worker?.Dispose();
            worker = Process.GetProcessById(voice.WorkerId);
            Interlocked.Increment(ref opened);
            return voice;
        }
        try
        {
            await using var session = new NarrationSession(Open, (_, _) => new Output(_ => Interlocked.Increment(ref played)), () => false);
            session.Configure(settings);
            Check(opened == 0 && played == 0, "On demand preloaded a worker.");
            session.Say(NarrationCue.Focus, "Settings");
            await Until(() => session.Status.State == "ready" && played > 0, "Cold start did not finish.", 30);
            long first = timer.ElapsedMilliseconds;
            int before = played;
            timer.Restart();
            session.Configure(settings with { Volume = 50 });
            session.Say(NarrationCue.Focus, "Settings");
            await Until(() => played > before && session.Status.State == "ready", "Cached focus did not play.");
            Check(opened == 1 && worker != null && !worker.HasExited, "Volume change restarted the worker.");
            Console.WriteLine($"PASS real voice cold {first} ms, cached replay within {timer.ElapsedMilliseconds} ms, worker {worker!.WorkingSet64 / 1048576} MiB.");
            before = played;
            session.Say(NarrationCue.Focus, "This long label should be interrupted while the decoder is busy speaking.");
            await Until(() => session.Status.State == "speaking", "Did not enter generation.");
            await Task.Delay(20);
            session.Say(NarrationCue.Focus, "Start scanning");
            await Until(() => played > before && session.Status.State == "ready", "The latest phrase did not finish.", 12);
            Check(opened == 1, "Interrupting restarted the active model.");
            timer.Restart();
            await Until(() => worker.HasExited && session.Status.State == "idle", "The 30-second idle limit failed.", 36);
            Check(timer.Elapsed.TotalSeconds >= 29, "On demand released too early.");
            Console.WriteLine($"PASS real interrupt, then worker exit after {timer.Elapsed.TotalSeconds:F1} seconds idle.");
            before = played;
            session.Configure(settings with { Mode = NarrationMode.Ready });
            await Until(() => opened == 2 && session.Status.State == "ready", "Keep ready did not load.", 25);
            Check(played == before, "Keep ready opened playback.");
            session.Interrupt(pause: true);
            await Until(() => worker.HasExited, "Pause left the worker running.");
            session.Configure(settings with { Mode = NarrationMode.Ready }, resume: true);
            await Until(() => opened == 3 && session.Status.State == "ready", "Resume did not load.", 25);
            await session.DisposeAsync();
            await Until(() => worker.HasExited, "Disabling narration left a process running.");
            Console.WriteLine("PASS real warm-up without playback, Pause, Resume and shutdown.");
        }
        finally { worker?.Dispose(); }
    }

    public static async Task RunAsync(string? pack, string? samples)
    {
        var root = Directory.CreateTempSubdirectory("studio-narration-").FullName;
        try
        {
            CheckPlaybackQueue();
            var store = new NarrationStore(root);
            var enabled = new NarrationSettings(NarrationMode.OnDemand, ReadStatus: false);
            Check(store.Load().Mode == NarrationMode.Off, "First run must stay off.");
            store.Save(enabled);
            Check(store.Load() == enabled, "On-demand preferences did not round trip.");
            var original = Path.Combine(root, "narration.json");
            foreach (var invalid in new[] { "{}", "not-json", "{\"mode\":\"ready\",\"voice\":null}", "{\"mode\":1}",
                "{\"mode\":\"ready\",\"voice\":\"../../worker.exe\"}", "{\"mode\":\"ready\",\"volume\":222}", new string('x', 5000) })
            {
                File.WriteAllText(original, invalid);
                Check(store.Load().Mode == NarrationMode.Off, "Bad settings must fail closed.");
            }
            var id = Guid.NewGuid();
            var personal = enabled with { Voice = $"pocket:profile:{id:N}" };
            store.Save(personal);
            Check(store.Load().ProfileId == id, "Voice reference ID did not round trip.");
            Console.WriteLine("PASS disabled defaults, validation, corrupt files and saved reference IDs.");

            int loads = 0, releases = 0, outputs = 0, readerChecks = 0;
            bool reader = false;
            var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<INarrationVoice> Open(NarrationSettings settings, CancellationToken stop)
            {
                Interlocked.Increment(ref loads);
                await loading.Task.WaitAsync(stop);
                return new FakeVoice(messages.Enqueue, () => Interlocked.Increment(ref releases));
            }
            await using (var session = new NarrationSession(Open, (_, _) => new Output(_ => Interlocked.Increment(ref outputs)),
                () => { Interlocked.Increment(ref readerChecks); return Volatile.Read(ref reader); }, TimeSpan.FromMilliseconds(350)))
            {
                session.Configure(new());
                session.Say(NarrationCue.Preview, "disabled");
                session.Say(NarrationCue.Focus, "disabled");
                session.Configure(enabled);
                session.Say(NarrationCue.Status, "excluded");
                Check(loads == 0 && readerChecks == 0 && outputs == 0, "An unused voice touched runtime resources.");
                session.Say(NarrationCue.Focus, "obsolete");
                await Until(() => loads == 1, "No cold launch.");
                for (int i = 0; i < 40; i++) session.Say(NarrationCue.Focus, "old " + i);
                session.Say(NarrationCue.Focus, "Settings");
                loading.SetResult();
                await Until(() => outputs == 1, "Latest selection was lost.");
                Check(messages.SequenceEqual(["Settings"]) && loads == 1, "Cold load restarted or read stale focus.");
                session.Say(NarrationCue.Focus, "Settings");
                await Until(() => outputs == 2, "Replay failed.");
                Check(messages.Count == 1, "Repeated controls must reuse generated audio.");
                session.Say(NarrationCue.Focus, "slow");
                await Until(() => messages.Contains("slow"), "Missing in-flight phrase.");
                session.Say(NarrationCue.Focus, "next");
                await Until(() => outputs == 3, "In-flight speech did not cancel.");
                await Until(() => releases == 1 && session.Status.State == "idle", "Idle voice never released.");
                Check(messages.Last() == "next" && loads == 1, "Speech cancellation restarted synthesis.");
                Console.WriteLine("PASS opt-in resource isolation, one cold load, rapid focus, cache, interruption and idle release.");

                session.Configure(enabled with { Mode = NarrationMode.Ready });
                await Until(() => loads == 2 && session.Status.State == "ready", "Ready did not warm up.");
                await Task.Delay(430);
                Check(releases == 1 && outputs == 3, "Ready spoke without a cue or released too early.");
                session.Interrupt(pause: true);
                await Until(() => releases == 2, "Stop All did not release the model.");
                session.Say(NarrationCue.Focus, "paused");
                session.Configure(enabled with { Volume = 50 });
                Check(session.Status.State == "paused" && outputs == 3, "Paused voice restarted itself.");
                Volatile.Write(ref reader, true);
                session.Configure(enabled, resume: true);
                session.Say(NarrationCue.Focus, "duplicate");
                await Until(() => session.Status.State == "screenReader", "Narrator guard did not activate.");
                Check(outputs == 3 && loads == 2, "Automatic speech competed with Narrator.");
                Volatile.Write(ref reader, false);
                session.Say(NarrationCue.Focus, "fault");
                await Until(() => session.Status.State == "error", "A failed voice was not reported.");
                Check(session.Status.Error?.Contains("private") == false, "Provider diagnostics leaked.");
                session.Say(NarrationCue.Focus, "recovered");
                await Until(() => outputs == 4, "Recovery failed.");
                session.Configure(new());
                await Until(() => loads == releases, "Off left loaded voice resources.");
                Check(session.Status.State == "off", "Off status was overwritten.");
            }
            Console.WriteLine("PASS Ready, pause, screen reader coexistence, failure isolation, recovery and Off.");

            var voices = new NarrationVoices(new VoiceProfiles(root), pack ?? root);
            var catalog = voices.Choices();
            Check(catalog.PackInstalled == (pack != null), "Unexpected optional pack detection.");
            if (samples != null) Directory.CreateDirectory(samples);
            async Task Render(NarrationSettings settings, string label, string text = "Controller connected. You can start playing.")
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                var timer = Stopwatch.StartNew();
                using var engine = await voices.OpenAsync(settings, deadline.Token);
                var open = timer.ElapsedMilliseconds;
                using var buffer = new MemoryStream();
                long first = -1;
                timer.Restart();
                await engine.RenderAsync(text, settings.Rate, block =>
                {
                    if (first < 0) first = timer.ElapsedMilliseconds;
                    buffer.Write(block);
                }, deadline.Token);
                long elapsed = timer.ElapsedMilliseconds;
                var bytes = buffer.ToArray();
                Check(bytes.Length > 12000 && bytes.Any(b => b != 0), "No usable speech from " + label);
                if (samples != null)
                {
                    using var file = new FileStream(Path.Combine(samples, label + ".wav"), FileMode.CreateNew, FileAccess.Write);
                    using var wave = new WaveFileWriter(file, new WaveFormat(24000, 16, 1));
                    wave.Write(bytes, 0, bytes.Length);
                }
                Console.WriteLine($"PASS {label} generation to memory. Open {open} ms, first PCM {first} ms, total {elapsed} ms, {bytes.Length / 48} ms of audio.");
            }
            await Render(enabled, "Windows");
            if (pack != null)
            {
                var jasper = enabled with { Voice = "kitten:jasper" };
                var luna = enabled with { Voice = "kitten:luna" };
                await Render(jasper, "Jasper");
                await Render(luna, "Luna");
                await Render(luna, "Controls", "Connect to Xbox Remote Play. Game volume 70%. Press F9 to stop.");
                if (catalog.ProfilesInstalled)
                {
                    var profiles = new VoiceProfiles(root);
                    var saved = await profiles.ImportAsync("Fixture", Path.Combine(samples!, "Luna.wav"));
                    var fixture = enabled with { Voice = $"pocket:profile:{saved.Id:N}" };
                    Check(voices.Choices().Voices.Any(v => v.Id == fixture.Voice), "A saved voice was missing.");
                    await Render(fixture, "Saved-profile", "Welcome to Access Relay Studio. This is your narration voice.");
                    profiles.Delete(saved.Id);
                    Check(!voices.Choices().Voices.Any(v => v.Id == fixture.Voice), "A deleted voice remained available.");
                    try
                    {
                        using var invalid = await voices.OpenAsync(fixture, CancellationToken.None);
                        throw new InvalidOperationException("Deleted voice loaded.");
                    }
                    catch (InvalidDataException) { }
                }
                await VerifyWorker(voices, luna);
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
