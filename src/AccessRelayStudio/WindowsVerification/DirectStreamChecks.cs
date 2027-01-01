using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using AccessRelayStudio;
using AccessRelayStudio.Core;
using AccessRelayStudio.Input;
using AccessRelayStudio.Output;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;

internal static class DirectStreamChecks
{
    internal static void Run()
    {
        CheckStreamEvidence();
        CheckDecoderBuffering();
        CheckCapture();
        CheckVisionSession();
        CheckFailedEnvironmentCheck();
        CheckController();
        CheckRuntimeOutput(tap: false);
        CheckRuntimeOutput(tap: true);
        Console.WriteLine("PASS direct Xbox capture leases, vision preview, upstream gamepad reports and runtime output routing");
    }

    internal static void CheckStreamEvidence()
    {
        using var ring = new CompressedShotRing();
        const string caps = "video/x-h264,stream-format=byte-stream,alignment=au,width=320,height=180,framerate=60/1";
        var at = Stopwatch.GetTimestamp();
        var entry = new DiagnosticRecording.FrameEntry(1, at, null, 1, 320, 180, 1280, at, 0,
            null, null, null, default, null, true, false, false, null) { SourcePtsNs = 11 };
        byte[] original = [0, 0, 1, 0x65, 1, 2, 3];
        ring.OfferBytes(original, 11, at, true, caps);
        using var first = ring.Slice([entry]);
        using var overlapping = ring.Slice([entry]);
        first.Dispose();
        ring.OfferBytes([0, 0, 1, 0x65, 9, 8, 7], 12, at + Stopwatch.Frequency * 10, true, caps);
        ring.Dispose();
        var packet = overlapping.Samples.Single();
        Check(packet.Length == original.Length && packet.Packet.AsSpan(0, packet.Length).SequenceEqual(original),
            "An overlapping cut lost a rented packet or included unused bytes.");
        var arrivals = new VideoIngress();
        arrivals.Add(50, 55);
        arrivals.Add(120, 185);
        arrivals.Add(187, 190);
        arrivals.Add(400, 410);
        Check(arrivals.Window(100, 300) is { Packets: 2, FirstTicks: 120, PreviousTicks: 50,
            LastTicks: 187, SlowestNativeTicks: 120, SlowestManagedTicks: 185 }, "Incorrect jitter-buffer callback timings.");
        using var listener = new RuntimeSuspensions();
        listener.Record(true, 80); listener.Record(false, 123);
        listener.Record(true, 220); listener.Record(false, 240);
        Check(listener.Overlap(100, 220) is [{ StartTicks: 80, EndTicks: 123 }],
            "A suspension outside the video interruption was reported as overlapping.");
        CheckLocalGapEvidence();
        Console.WriteLine("PASS overlapping recording cuts, jitter-buffer arrivals, runtime pauses, decoder queue, thread and vision fence timing.");
    }

    private static void CheckLocalGapEvidence()
    {
        long ms = Stopwatch.Frequency / 1000;
        var waits = new VisionFenceHistory();
        int first = waits.Begin("classification", 3 * ms, 1);
        waits.End(first, 12 * ms);
        int second = waits.Begin("classification", 13 * ms, 1);
        waits.End(second, 14 * ms);
        int read = waits.Begin("readback", 15 * ms, 2);
        var window = waits.Overlap(10 * ms, 20 * ms);
        Check(window.Single(w => w.Operation == "classification") is { WaitCount: 2, TotalOverlapMs: 3, ThreadId: 1 } &&
            window.Single(w => w.Operation == "readback") is { TotalOverlapMs: 5, LongestEndTicks: null },
            "Fence timings did not clip to the interruption or missed an in-flight readback.");
        waits.End(read, 22 * ms);
        Check(waits.Overlap(22 * ms, 23 * ms).Length == 0, "A completed wait leaked into a subsequent gap.");
        var timer = new TimerDispatchHistory();
        timer.Tick(30); timer.Tick(50); timer.Tick(170); timer.Tick(190);
        Check(timer.Longest(50, 170, 195) is { PreviousTicks: 50, CallbackTicks: 170 } &&
            timer.Longest(190, 240, 240) is { PreviousTicks: 190, CallbackTicks: null },
            "Managed timer interval selection included a neighboring interval or missed a pending callback.");
        var worker = new OutputThreadSample(30, 3, 2, 50000);
        Check(worker.Since(new(10, 3, 2, 30000)) is { CpuMs: 2 } &&
            worker.Since(new(10, 3, 1, 30000)) is { CpuMs: null } &&
            worker.Since(new(10, 4, 2, 30000)) is { CpuMs: null },
            "CPU time from different output worker threads was combined.");
        var stats = new XboxStatsCollector();
        using var clock = stats.Clock;
        stats.FrameAt(1, false, ms);
        stats.FrameAt(1, true, 3 * ms);
        stats.FrameAt(2, false, 17 * ms);
        stats.FrameAt(3, false, 33 * ms);
        Check(stats.ReadGaps(120 * ms).VideoGap?.DecoderProbes is { InputsSinceOutput: 2, LaterInputsAtOutput: null },
            "A pending gap was paired with an unobserved output.");
        stats.FrameAt(2, true, 137 * ms);
        var recovered = stats.WithFreeze(new(ms, null, null, 0, 4, 60, 0, 0, 0, 0, 1920, 1080));
        var gap = stats.ReadGaps(140 * ms).VideoGap!;
        Check(recovered?.VideoGap == gap && gap.DecoderProbes is { InputsSinceOutput: 2, LaterInputsAtOutput: 1 } probes &&
            probes.MatchedInputTicks == 17 * ms && probes.LastInputTicks == 33 * ms &&
            gap.VisionFenceWaits != null && XboxStatsCollector.DescribeGap(gap).Contains("later inputs at output=1") &&
            JsonSerializer.Deserialize<VideoFrameGap>(JsonSerializer.Serialize(gap))?.DecoderProbes == probes,
            "A decoder backlog was lost at the poll boundary or missing from gap diagnostics.");
        stats.FrameAt(-1, true, 264 * ms);
        Check(stats.ReadGaps(266 * ms).VideoGap?.DecoderProbes is { InputsSinceOutput: 0,
            MatchedInputTicks: null, LaterInputsAtOutput: null }, "Unmatched output reported a known queue position.");
    }

    internal static void CheckDecoderBuffering()
    {
        // Local constrained-baseline test cards, differing only in signalled DPB capacity.
        byte[] bytes = Convert.FromHexString("000000010910000000016742C033DA00A002D6C05A808080A0000003002000000F11E306540000000168CE3C80");
        var first = GStreamerH264Headers.Parse(bytes, false);
        if (first?.Contains("max_num_reorder_frames=0, max_dec_frame_buffering=1") != true)
            throw new Exception("Unexpected Annex B buffer limits.");
        byte[] avc = [1, 66, 192, 51, 255, 225, 0, 27, ..bytes[10..37]];
        if (GStreamerH264Headers.Parse(avc, true) != first) throw new Exception("AVC and Annex B disagree.");
        avc[^1] = 0x5c;
        if (GStreamerH264Headers.Parse(avc, true)?.EndsWith("max_dec_frame_buffering=2") != true)
            throw new Exception("A change in picture buffer capacity was missed.");
        for (int i = 0; i < avc.Length; i++)
            if (GStreamerH264Headers.Parse(avc.AsSpan(0, i), true) != null) throw new Exception("Truncated AVC accepted.");
        // Main@5.1, one reference, no reordering, access unit produced by the
        // offline RTP fixture. Only the last bit of the capacity may change.
        byte[] main = [..bytes, 0, 0, 1, 0x65, 0x88, 0x84];
        main[11] = 77; main[12] = 0x40;
        var source = GStreamerH264Headers.Parse(main, false, out var change);
        if (change is not { Offset: 36, Value: 0x5c } patch || main[36] != 0x54 ||
            source?.EndsWith("max_num_reorder_frames=0, max_dec_frame_buffering=1") != true)
            throw new Exception("Single-slot decoder configuration not identified.");
        static void Unchanged(byte[] packet, bool avc = false)
        {
            GStreamerH264Headers.Parse(packet, avc, out var edit);
            if (edit != null) throw new Exception("Unexpected decoder header edit.");
        }
        Unchanged([..bytes, 0, 0, 1, 0x65]);
        Unchanged([..main[..37], ..main]);
        Unchanged([..main[..^3], 0x41, 0x88, 0x84]);
        Unchanged([..avc[..^1], 0x54], true);
        for (int length = 0; length < main.Length - 2; length++) Unchanged(main[..length]);
        byte[] local = (byte[])main.Clone();
        local[patch.Offset] = patch.Value;
        if (GStreamerH264Headers.Parse(local, false)?.EndsWith("max_num_reorder_frames=0, max_dec_frame_buffering=2") != true)
            throw new Exception("Local decoder capacity was not increased.");
        Unchanged(local);
        var stats = new XboxStatsCollector();
        long t = Stopwatch.GetTimestamp() - Stopwatch.Frequency, ms = Stopwatch.Frequency / 1000;
        using (var clock = new XboxFrameClock())
        {
            clock.MarkerAt(2, 700, 1, t, null);
            clock.MarkerAt(3, 700, 1, t + ms, 89);
            clock.MarkerAt(2, 700, 1, t + 4 * ms, 90);
            clock.Decoded(90, t + 5 * ms, t + 8 * ms);
            clock.Sending(t + ms); clock.Drained(t + 3 * ms);
            var pair = clock.TimingAt(t + 8 * ms);
            var measured = clock.TakeSample();
            Check(pair?.MarkerArrivalTicks == t && pair?.BufferExitTicks == t + 4 * ms &&
                measured is { Frames: 1, MarkerToDecodeMs: 8, BufferResidenceMs: 4,
                    BeforeDecodeMs: 1, DecodeMs: 3, QueueSamples: 1, InputDrainMs: 2 },
                "Frame and queue intervals do not match the input/output observations.");
            clock.Decoded(89, t + 9 * ms, t + 11 * ms);
            Check(clock.TakeSample() is { MarkerToDecodeMs: null, DecodeMs: 2, InputDrainMs: null } &&
                clock.TimingAt(t + 10 * ms) is null, "A different stream or output inherited an arrival or drain.");
        }
        stats.FrameAt(0, false, t);
        stats.FrameAt(0, true, t + 3 * ms);
        stats.FrameAt(1, false, t + 16 * ms);
        stats.FrameAt(2, false, t + 32 * ms);
        stats.FrameAt(1, true, t + 33 * ms);
        stats.FrameAt(3, false, t + 48 * ms);
        stats.FrameAt(4, false, t + 64 * ms);
        stats.FrameAt(2, true, t + 65 * ms);
        stats.FrameAt(-1, true, t + 66 * ms);
        var v = stats.TakeVideoInterval();
        Check(v is { SameInput: 1, NextInput: 1, LaterInput: 1, Unmatched: 1,
            NextGapMs: >= 15.99 and <= 16.01, AfterNextMs: >= .99 and <= 1.01 },
            "Incorrect decoder input/output ordering counts.");
        stats.FrameAt(4, true, t + 67 * ms);
        Check(stats.TakeVideoInterval() is { SameInput: 1, NextInput: 0, LaterInput: 0, Unmatched: 0, NextGapMs: null, AfterNextMs: null },
            "Interval reset dropped an in-flight input or retained old counts.");
        stats.FrameAt(5, false, t + 68 * ms);
        stats.FrameAt(5, false, t + 69 * ms);
        stats.FrameAt(5, true, t + 70 * ms);
        Check(stats.TakeVideoInterval() is { Unmatched: 1, NextInput: 0, SameInput: 0 },
            "Duplicate presentation timestamps must not imply a buffered picture.");
        foreach (var (hz, reserved, wait) in new[] { (60, true, false), (60, true, true), (30, true, false), (60, false, false) })
        {
            var clock = new XboxStatsCollector();
            for (int i = 0; i <= 60; i++)
            {
                long now = t + i * Stopwatch.Frequency / hz;
                clock.FrameAt(i * 1_000_000_000L / hz, false, now);
                int index = wait ? i - 1 : i;
                if (index >= 0) clock.FrameAt(index * 1_000_000_000L / hz, true, now + 4 * ms, reserved);
            }
            Check(clock.RecoveredVideoDelayMs == (hz == 60 && reserved && !wait ? 12.7 : 0),
                "Only a confirmed reduction on a 60 Hz stream can change the delay estimate.");
            clock.FrameAt(-1, true, t + 3000 * ms);
            Check(clock.RecoveredVideoDelayMs == 0, "The original decoder path inherited the optimized delay.");
        }
        Console.WriteLine("PASS AVC / Annex B sequence limits and decoder output ordering.");
    }

    private static void CheckCapture()
    {
        var track = new TestTrack();
        using var capture = new DecodedStreamCapture(track);
        track.Frame(2, 2, 1);
        Check(capture.TryAcquireLatest(out var first), "No decoded frame.");
        using var held = first!;
        Check(held.Stride == 8 && held.Pixels.Length == 16 && held.Pixels.Span[8] == 2
            && held.CompositorTicks is null && held.CaptureTicks > 0
            && capture.Status.Pipeline?.CaptureTimeBasis == CapturePipelineSnapshot.DecoderReceipt, "Row pitch or clock provenance was lost.");
        track.Frame(2, 2, 2);
        track.Frame(3, 2, 3);
        track.Frame(3, 2, 4);
        Check(capture.TryAcquireLatest(out var next), "No replacement frame.");
        using var replacement = next!;
        Check(replacement.Width == 3 && replacement.SourceGeneration > held.SourceGeneration
            && replacement.Sequence == 4 && capture.Status.Pipeline?.PendingReplacements == 1,
            "Resize or latest-frame replacement failed.");
        long changed = capture.Status.ContentChangedTicks;
        track.Frame(3, 2, 4);
        Check(capture.Status.ContentChangedTicks == changed, "Duplicate content reset the freshness clock.");
        Check(capture.TryAcquireLatest(out var last), "Third frame slot unavailable.");
        using var third = last!;
        track.Frame(3, 2, 5);
        Check(capture.Status.Pipeline?.BufferUnavailable == 1, "Outstanding leases did not bound storage.");
        track.End();
        track.Frame(2, 2, 6);
        Check(!capture.Status.IsRunning && !capture.TryAcquireLatest(out _)
            && held.Pixels.Span[0] == 1, "Track end revived a source or invalidated an outstanding lease.");
        capture.Dispose();
        track.Frame(2, 2, 7); // Simulate an already dispatched callback after unsubscribe.
        Check(track.Unsubscribed && held.Pixels.Span[0] == 1, "Disposal corrupted a consumer-owned frame.");

        var invalid = new TestTrack();
        using var invalidCapture = new DecodedStreamCapture(invalid);
        invalid.Frame(2, 2, 8, availableBytes: 4);
        Check(!invalidCapture.Status.IsRunning && !invalidCapture.TryAcquireLatest(out _), "Truncated frame accepted.");
    }

    private static void CheckVisionSession()
    {
        using var input = new FakeControllerInput();
        using var runtime = new StudioRuntime(input, StudioProfile.CreateDefault(), new(0, 0));
        using var vision = new VisionSession(runtime);
        var track = new TestTrack();
        vision.SetPreviewEnabled(true);
        vision.StartDirect(track, VisionSettings.Default, loadModel: false);
        Wait(() => track.Subscribed, "Vision did not subscribe to the decoder.");
        track.Frame(8, 4, 55);
        Wait(() => vision.Status.Frames > 0, "The vision worker did not consume the decoded frame.");
        // The frame count rises just before the preview is ready.
        VisionPreview? ready = null;
        Wait(() => (ready = vision.TakePreview()) is not null, "The decoded frame produced no preview.");
        using var preview = ready;
        Check(preview is { Width: 8, Height: 4 } && preview.Pixels[0] == 55 && !runtime.HasOutput,
            "Observation-only direct preview changed the image or enabled controller output.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var crop = vision.CaptureRegionOnceAsync(new(0, .5, 1, .5), timeout.Token);
        track.Frame(8, 4, 60);
        Check(crop.GetAwaiter().GetResult() is { Width: 8, Height: 2 } region && region.Pixels[0] == 62,
            "The existing crop consumer did not receive decoded pixels.");
        string recordings = Path.Combine(Path.GetTempPath(), "AccessRelay-direct-" + Guid.NewGuid().ToString("N"));
        try
        {
            vision.StartDiagnosticRecording(recordings, new { source = "Decoded test track" });
            track.Frame(8, 4, 70);
            Wait(() => vision.DiagnosticSnapshot?.ObservedFrames >= 1, "Direct diagnostic recorder missed a frame.");
            vision.StopDiagnosticRecording();
            vision.FinishDiagnosticRecordingAsync(timeout.Token).GetAwaiter().GetResult();
            var manifest = Directory.GetFiles(recordings, "diagnostic.json", SearchOption.AllDirectories).Single();
            using var json = JsonDocument.Parse(File.ReadAllText(manifest));
            Check(json.RootElement.GetProperty("context").GetProperty("captureTimeBasis").GetString() == CapturePipelineSnapshot.DecoderReceipt &&
                json.RootElement.GetProperty("storedFrames").GetInt32() == 1, "Direct recording lost its pixels or clock provenance.");
            // A still picture must not block recording, and a new recording waits for the last one to save.
            Wait(() => vision.Status.SourceStale, "The unchanged picture was not reported as stale.");
            var stale = vision.StartDiagnosticRecordingAsync(recordings, new { source = "Still picture" }, timeout.Token);
            stale.GetAwaiter().GetResult();
            string saved = vision.DiagnosticSnapshot!.DirectoryPath;
            track.Frame(8, 4, 80);
            Wait(() => vision.DiagnosticSnapshot?.ObservedFrames >= 1, "Recording did not continue after a still picture.");
            vision.StopDiagnosticRecording();
            vision.StartDiagnosticRecordingAsync(recordings, new { source = "Immediate next recording" }, timeout.Token).GetAwaiter().GetResult();
            Check(vision.DiagnosticSnapshot is { IsRecording: true } next && next.DirectoryPath != saved,
                "Recording again right after stopping was refused.");
            using (var first = JsonDocument.Parse(File.ReadAllText(Path.Combine(saved, "diagnostic.json"))))
                Check(first.RootElement.GetProperty("finalized").GetBoolean(), "Recording again cut the previous recording short.");
            vision.FinishDiagnosticRecordingAsync(timeout.Token).GetAwaiter().GetResult();
            CheckCalibratedArm(recordings);
        }
        finally { if (Directory.Exists(recordings)) Directory.Delete(recordings, true); }
        track.End();
        Wait(() => !vision.Status.Running && track.Unsubscribed, "Track loss did not stop observation.");
        Check(vision.Status.CaptureFailed && !vision.Status.CanArm, "Track loss was reported as ready.");
    }

    private static void CheckCalibratedArm(string recordings)
    {
        using var input = new FakeControllerInput();
        using var runtime = new StudioRuntime(input, StudioProfile.CreateDefault() with { ScriptsEnabled = false }, new(0, 0));
        runtime.Attach(new FakeControllerOutput());
        using var vision = new VisionSession(runtime);
        var track = new TestTrack();
        vision.StartDirect(track, VisionSettings.Default with { MaximumFrameAgeMs = 1000 }, predictor: new SizedPredictor());
        Wait(() => track.Subscribed, "Reconfigured predictor did not subscribe.");
        using var pause = new CancellationTokenSource();
        var pending = vision.WaitForArmReadinessAsync(pause.Token);
        pause.Cancel();
        try { pending.GetAwaiter().GetResult(); throw new Exception("Pausing allowed an outstanding arm to proceed."); }
        catch (OperationCanceledException) when (pause.IsCancellationRequested) { }

        var ready = vision.WaitForArmReadinessAsync(CancellationToken.None);
        Check(!ready.IsCompleted, "A newly started predictor reported readiness without a frame.");
        track.Frame(8, 4, 1);
        Wait(() => vision.Status.Frames > 0, "Predictor did not receive the initial dimensions.");
        track.Frame(8, 4, 2);
        ready.GetAwaiter().GetResult();
        Check(!runtime.VisionStatus.Armed && runtime.SetVisionArmed(true), "A ready predictor could not be explicitly armed.");
        vision.StartDiagnosticRecording(recordings, new { source = "Armed decoded test track" });
        track.Frame(8, 4, 3);
        Wait(() => vision.DiagnosticSnapshot?.ObservedFrames >= 1, "Armed diagnostic lost the frame.");
        Check(runtime.VisionStatus.Armed, "Starting diagnostics disarmed a calibrated predictor.");
        track.End();
        Wait(() => !vision.Status.Running, "Ended capture did not stop.");
        var unavailable = vision.WaitForArmReadinessAsync(CancellationToken.None);
        Check(unavailable.IsFaulted && unavailable.Exception.GetBaseException().Message == vision.Status.Message
            && !runtime.VisionStatus.Armed, "Capture loss did not retain its reason or disarm output.");
        vision.FinishDiagnosticRecordingAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void WaitForNeutralPoll(FakeControllerInput input, StudioRuntime runtime)
    {
        // A resumed source requires a completed neutral poll before the next edge.
        int polls = input.Polls;
        Wait(() => input.Polls > polls + 1 && runtime.VisionStatus is { Armed: true, SourceReady: true, ShootHeld: false },
            "The fixture did not see a neutral poll on fresh video.");
    }

    // Exercise the real session/arbiter wiring exclusively with the in-memory track
    // and fake devices. Neither action has a meter or produces a forecast.
    internal static void CheckDiagnosticTriggers(string parent)
    {
        foreach (bool paddle in new[] { true, false })
        {
            using var input = new FakeControllerInput();
            using var runtime = new StudioRuntime(input, StudioProfile.CreateDefault() with { ScriptsEnabled = false }, new(0, 0));
            runtime.Attach(new FakeControllerOutput());
            int encoderStarts = 0;
            DiagnosticVideoPipeline? encoder = null;
            using var vision = new VisionSession(runtime, (width, height) =>
            {
                encoderStarts++;
                return encoder = DiagnosticVideoPipeline.Encoder(width, height);
            });
            using var track = new TestTrack();
            var action = paddle
                ? new VisionControllerAction { Kind = VisionActionKind.RightStickStroke, TriggerPaddle = PaddleButtons.LargeRight }
                : new VisionControllerAction { Kind = VisionActionKind.ButtonRelease, ConfigurationKey = "fixture" };
            var settings = VisionSettings.Default with { MaximumFrameAgeMs = 1000 };
            var predictor = new SizedPredictor { Action = action };
            vision.StartDirect(track, settings, predictor: predictor);
            Wait(() => track.Subscribed, "No synthetic video subscription.");
            track.Frame(320, 180, 1);
            Wait(() => vision.Status.Frames > 0, "Missing synthetic preview.");
            track.Frame(320, 180, 11);
            Wait(() => vision.Status.CanArm && runtime.SetVisionArmed(true), "Fixture could not arm.");
            void PressAndRelease()
            {
                WaitForNeutralPoll(input, runtime);
                long prior = runtime.LastVisionAttempt?.Id ?? 0;
                input.SetState(paddle ? default : new ControllerState { Buttons = (ushort)settings.ShootButton },
                    paddle ? PaddleButtons.LargeRight : PaddleButtons.None);
                Wait(() => runtime.VisionStatus.ShotToken != 0, "Synthetic press was not qualified. " + runtime.VisionStatus);
                input.SetState(default);
                Wait(() => runtime.LastVisionAttempt is { Outcome: VisionActionOutcome.Cancelled } attempt &&
                    attempt.Id > prior, "Missing release receipt.");
            }
            PressAndRelease();
            track.Frame(320, 180, 12);
            Wait(() => predictor.FirstByte == 12, "Live predictor did not receive the original frame.");
            Check(encoderStarts == 0 && vision.DiagnosticSnapshot is null && runtime.VisionStatus.Armed,
                "Live assistance alone opened an encoder or recorder.");
            vision.StartDiagnosticRecording(parent, new { fixture = "configured control", paddle });
            Check(encoderStarts == 1 && encoder is { IsOpen: true } &&
                vision.DiagnosticSnapshot is { SavedClips: 0 } && runtime.VisionStatus.Armed, "Unexpected diagnostic mode or arm.");
            track.Frame(320, 180, 2);
            Wait(() => vision.DiagnosticSnapshot?.ObservedFrames >= 1, "Missing pre-roll.");
            track.Frame(320, 180, 3);
            Wait(() => predictor.FirstByte == 3 && vision.DiagnosticSnapshot?.ObservedFrames >= 2,
                "Recording replaced live inference or lost the original pixels.");
            PressAndRelease();
            track.Frame(320, 180, 4);
            Wait(() => vision.DiagnosticSnapshot?.ObservedFrames >= 3, "Missing post-press frames.");
            vision.FinishDiagnosticRecordingAsync(CancellationToken.None).GetAwaiter().GetResult();
            var status = vision.DiagnosticSnapshot!;
            Check(status is { SavedClips: 1, Failed: false } && runtime.VisionStatus.Armed, "Diagnostic changed arm state or missed a trigger.");
            using var report = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(status.DirectoryPath, "shot-00001.json")));
            var root = report.RootElement;
            var attempt = root.GetProperty("attempt");
            var movement = root.GetProperty("trigger").GetProperty("movementHistory");
            Check(movement.GetArrayLength() > 0 &&
                movement[movement.GetArrayLength() - 1].GetProperty("timestamp").GetInt64() == root.GetProperty("shot").GetProperty("pressTicks").GetInt64() &&
                !attempt.GetProperty("triggerSample").TryGetProperty("movementHistory", out _),
                "The clip should save composed movement once, through the triggering poll.");
            Check(attempt.GetProperty("id").GetInt64() == runtime.LastVisionAttempt!.Id
                && root.GetProperty("shot").GetProperty("pressTicks").GetInt64() == attempt.GetProperty("triggerSample").GetProperty("timestamp").GetInt64(),
                "Trigger and actual cancellation were not paired.");
            // Closing the encoder and reading the report can outlast the 500 ms
            // content watchdog. Re-establish frame size, then verify the same
            // armed session has resumed before pressing between frames again.
            track.Frame(320, 180, 15);
            Wait(() => predictor.FirstByte == 15, "Missing live frame after closing the encoder.");
            track.Frame(320, 180, 16);
            Wait(() => predictor.FirstByte == 16 && runtime.VisionStatus is { Armed: true, SourceReady: true },
                "Fresh video did not resume armed inference after recording.");
            PressAndRelease();
            track.Frame(320, 180, 17);
            Wait(() => predictor.FirstByte == 17, "Live inference stopped with recording.");
            Check(encoderStarts == 1 && encoder is { IsOpen: false } && vision.DiagnosticSnapshot == status &&
                runtime.VisionStatus.Armed, "Assistance restarted the encoder or kept recording after Stop.");
        }
        Console.WriteLine("SUCCESS Live inference used original pixels before, during and after diagnostics. Encoder was open only during recording.");
        Console.WriteLine("SUCCESS Configured button and paddle taps paired with the correct cancellation between synthetic video frames.");
    }

    // An add-on's optional check between shots must never stop shots from being graded.
    internal static void CheckFailedEnvironmentCheck()
    {
        using var input = new FakeControllerInput();
        using var runtime = new StudioRuntime(input, StudioProfile.CreateDefault() with { ScriptsEnabled = false }, new(0, 0));
        runtime.Attach(new FakeControllerOutput());
        using var vision = new VisionSession(runtime);
        using var track = new TestTrack();
        var settings = VisionSettings.Default with { MaximumFrameAgeMs = 1000 };
        var action = new VisionControllerAction { Kind = VisionActionKind.ButtonRelease, ConfigurationKey = "fixture" };
        vision.StartDirect(track, settings, predictor: new SizedPredictor { Action = action });
        Wait(() => track.Subscribed, "No synthetic video subscription.");
        track.Frame(320, 180, 1);
        Wait(() => vision.Status.Frames > 0, "Missing synthetic preview.");
        track.Frame(320, 180, 2);
        Wait(() => vision.Status.CanArm && runtime.SetVisionArmed(true), "Fixture could not arm.");
        var monitor = new FailingMonitor();
        int reported = 0;
        byte picture = 2;
        using var reader = new LiveFeedbackOcr(new IdleFeedback(), (_, _, _, _, _, _) => Interlocked.Increment(ref reported), environmentMonitor: monitor);
        reader.Start(vision, runtime, () => throw new InvalidOperationException("This fixture has no text models."));
        Wait(() => monitor.Checks > 0, "The add-on's check never ran.");
        Thread.Sleep(400);
        Check(monitor.Checks == 1, "A failed check was repeated without a pause.");
        Check(reader.Status.Contains(FailingMonitor.Reason, StringComparison.Ordinal), "A failed check was not reported. " + reader.Status);
        for (int shot = 1; shot <= 2; shot++)
        {
            // Input is accepted again only after a steady run of new frames.
            Wait(() => { track.Frame(320, 180, ++picture); Thread.Sleep(15); return runtime.VisionStatus.SourceReady; }, "The video did not recover.");
            WaitForNeutralPoll(input, runtime);
            input.SetState(new ControllerState { Buttons = (ushort)settings.ShootButton });
            Wait(() => runtime.VisionStatus.ShotToken != 0, "Synthetic press was not qualified.");
            input.SetState(default);
            Wait(() => Volatile.Read(ref reported) == shot, "Shots were no longer graded after an add-on's check failed.");
        }
    }

    private sealed class FailingMonitor : IVisionEnvironmentMonitor
    {
        internal const string Reason = "The add-on asked for an area outside the picture.";
        internal volatile int Checks;
        public VisionCrop SearchRegion { get { Checks++; throw new InvalidDataException(Reason); } }
        public TimeSpan CheckInterval => TimeSpan.FromSeconds(1);
        public bool UsesTextRecognition => false;
        public VisionEnvironmentUpdate? Observe(VisionCrop crop, ReadOnlySpan<byte> pixels, int width, int height,
            int stride, VisionTextRegion[]? text, StreamTelemetryAssessment? telemetry) => null;
    }

    private sealed class IdleFeedback : IVisionFeedbackSession
    {
        public bool Enabled => false;
        public TimeSpan ReadWindow => TimeSpan.FromSeconds(3);
        public VisionCrop SearchRegion(TimeSpan? elapsed) => new(0, 0, 1, 1);
        public FeedbackObservation Observe(VisionCrop crop, VisionTextRegion[] regions, long captureTicks, long lastClearTicks) => new(0, null);
        public FeedbackDecision Evaluate(FeedbackContext context) => throw new NotSupportedException();
    }

    private sealed class SizedPredictor : IVisionLivePredictor
    {
        internal volatile byte FirstByte;
        public string Name => "Sized predictor";
        public VisionControllerAction Action { get; init; } = new();
        public bool CanArm { get; private set; }
        public string Status => CanArm ? "Calibrated." : "Waiting for the calibrated size.";
        public VisionSignalObservation Observe(ReadOnlySpan<byte> pixels, int width, int height, int stride,
            long sequence, long generation, long captureTicks, VisionSignalContext context)
        {
            FirstByte = pixels[0];
            CanArm = (width, height) is (8, 4) or (320, 180);
            return new(sequence, captureTicks, false, null, 0, 1, 0, null, 0, 0, Status);
        }
        public void Reset() => CanArm = false;
        public void Dispose() { }
    }

    internal static void CheckController()
    {
        CheckWriter();
        CheckOverlay();
        CheckWirelessAutopilot();
    }

    private sealed class HandsFreeSession : IVisionAutopilotSession, IVisionAutopilotPlugin
    {
        public VisionCaptureModelSet AutopilotModels => new("test", "", "", "");
        public IVisionAutopilotSession CreateAutopilotSession(JsonElement settings) => this;
        public JsonElement ExportAutopilotState() => ExportStatus();
        public JsonElement UpdateAutopilotSettings(JsonElement settings) => settings;
        public JsonElement ResetAutopilotProgress(JsonElement request) => request;
        public IReadOnlyList<VisionAutopilotHudCrop> HudCrops => [];
        public void ObserveHud(in VisionAutopilotHudSample hud) { }
        public VisionAutopilotDecision Analyze(in VisionSceneInput scene, ReadOnlySpan<byte> frame, int stride) => new("test");
        public JsonElement ExportStatus() => JsonSerializer.SerializeToElement(new { });
    }

    private static void CheckWirelessAutopilot()
    {
        foreach (var test in new[] { "USB", "local", "wake", "stop", "capture", "output" })
        {
            using var input = new FakeControllerInput
            {
                Device = new("test", "test", 0x045e, 0x0b00, test == "USB" ? "USB" : "Wireless adapter", true, false)
            };
            using var runtime = new StudioRuntime(input, StudioProfile.CreateDefault() with { ScriptsEnabled = false }, new(0, 0));
            var channel = new TestChannel();
            runtime.Attach(test == "local" ? new FakeControllerOutput() : new XboxStreamControllerOutput(channel));
            Wait(() => runtime.Latest?.Input.IsConnected == true, "Missing simulated controller.");
            runtime.ConfigureVision(VisionSettings.Default);
            runtime.BeginVisionSession();
            var session = new HandsFreeSession();
            runtime.StartAutopilotAsync(new("test", session, session.ExportStatus(), "", session.AutopilotModels),
                session, CancellationToken.None).GetAwaiter().GetResult();
            var run = runtime.Autopilot.Active!;
            input.SetConnection(false, 2);
            Wait(() => runtime.Latest?.Input.ConnectionVersion == 2, "Disconnect missed.");
            if (test is "USB" or "local")
            {
                Check(runtime.Autopilot.Active == null, "Non-wireless or local run survived input loss.");
                continue;
            }
            Check(run == runtime.Autopilot.Active && run.ControllerDisconnected && runtime.VisionStatus.Armed,
                "Wireless input loss cancelled Remote Play Autopilot.");
            run.Latest = new(Stopwatch.GetTimestamp(), new("moving", X: .5, Active: true));
            Wait(() => runtime.Latest is { Input.IsConnected: false, Output.LeftX: > 0 }, "Fresh offline decision did not reach output.");
            if (test == "wake")
            {
                input.SetConnection(true, 3);
                Wait(() => runtime.Latest?.Input.ConnectionVersion == 3, "Wake missed.");
                Check(run == runtime.Autopilot.Active && !run.ControllerDisconnected, "Neutral wake cancelled Autopilot.");
                input.SetState(default, PaddleButtons.SmallRight);
            }
            else if (test == "stop") runtime.StopAutopilot();
            else if (test == "capture") runtime.InvalidateVisionSession("Capture lost");
            else channel.Reject = true;
            Wait(() => runtime.Autopilot.Active == null, "Autopilot did not stop on " + test);
            Wait(() => runtime.Latest?.Output.LeftX == 0, "Autopilot left steering applied after " + test);
        }
        Console.WriteLine("PASS wireless sleep, neutral wake, manual takeover, capture/output loss, explicit stop and wired/local disconnects.");
    }

    private static void CheckWriter()
    {
        var channel = new TestChannel();
        using var writer = new XboxStreamControllerOutput(channel);
        Check(writer.TryWrite(default), "Neutral send failed.");
        Check(writer.TryWrite(new((ushort)(ControlId.A | ControlId.View | ControlId.RightBumper
            | ControlId.DPadLeft | ControlId.RightStick), 128, 255, short.MinValue, short.MinValue, 32767, 16383)),
            "Mixed control send failed.");
        Check(writer.TryWrite(new(0xF7FF, 0, 0, 0, 0, 0, 0)), "Combined button send failed.");

        // Generated by the pinned player's InputPacket.toBuffer() with performance.now() = 12.5.
        // Only the clock bytes vary between the two implementations.
        string[] expected =
        [
            "080000000000000000000000294001",
            "0200010000000000000000002940010000000000000000000000000000000100000000000001",
            "0200020000000000000000002940010018a401800180ff7fff3f8080ffff0100000000000001",
            "02000300000000000000000029400100feff0000000000000000000000000100000000000001"
        ];
        var reports = channel.Snapshot();
        Check(reports.Length == expected.Length, "Unexpected input report count.");
        double previous = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            var actual = reports[i].ToArray();
            double time = BinaryPrimitives.ReadDoubleLittleEndian(actual.AsSpan(6));
            Check(double.IsFinite(time) && time >= previous, "Input channel clock moved backwards.");
            previous = time;
            BinaryPrimitives.WriteDoubleLittleEndian(actual.AsSpan(6), 12.5);
            Check(actual.SequenceEqual(Convert.FromHexString(expected[i])), $"Upstream report {i} differs.");
        }
        channel.Reject = true;
        Check(!writer.TryWrite(default) && !writer.IsAvailable, "Backpressure was counted as a successful write.");
        Check(!writer.PrepareAttachment(), "Reattachment succeeded while the channel still rejected input.");
        channel.Reject = false;
        int beforeReattach = channel.Snapshot().Length;
        Check(!writer.TryWrite(default) && writer.PrepareAttachment() && writer.IsAvailable, "Explicit reattachment failed to recover the controller channel.");
        var resumed = channel.Snapshot();
        Check(resumed.Length == beforeReattach + 1 && IsNeutral(resumed[^1]) &&
            BinaryPrimitives.ReadUInt32LittleEndian(resumed[^1].AsSpan(2)) > BinaryPrimitives.ReadUInt32LittleEndian(resumed[^2].AsSpan(2)),
            "Reattachment must send a fresh neutral report with a forward sequence number.");
        writer.Dispose();
        Check(!channel.IsOpen && IsNeutral(channel.Snapshot()[^1]), "Output teardown did not neutralize and close the channel.");

        var unavailable = new TestChannel { Reject = true };
        using var failed = new XboxStreamControllerOutput(unavailable);
        Check(!failed.IsAvailable && !failed.TryWrite(default), "A rejected handshake enabled controller output.");
    }

    private sealed class OverlayMovement : IVisionMovementPlugin
    {
        public VisionCaptureModelSet MovementModels => new("test", "", "", "");
        public IVisionMovementTracker CreateMovementTracker(JsonElement settings) => throw new NotSupportedException();
    }

    private static void CheckOverlay()
    {
        Check(new XboxPlayerControllerState(false, true, false) is { ShowPrompt: false, CanConnect: false },
            "The controller prompt appeared before the stream was ready.");
        Check(new XboxPlayerControllerState(true, false, false) is { ShowPrompt: true, CanConnect: false },
            "A missing physical controller must show a notice without a connection action.");
        Check(new XboxPlayerControllerState(true, true, false) is { ShowPrompt: true, CanConnect: true },
            "A detected controller without Xbox output must offer Connect controller.");
        Check(new XboxPlayerControllerState(true, true, true) is { ShowPrompt: false, CanConnect: false },
            "The controller prompt remained after Xbox output connected.");
        Check(new XboxPlayerControllerState(true, false, true) is { ShowPrompt: true, CanConnect: false },
            "An output lease must not hide an unplugged controller.");
        using var input = new FakeControllerInput();
        var commands = new System.Collections.Concurrent.ConcurrentQueue<PlayerCommand>();
        using var title = System.Text.Json.JsonDocument.Parse("""{"target":"/streaming/titleinfo","content":"{\"titleid\":\"FF003ABC\",\"focused\":true}"}""");
        Check(XboxTitleInfo.IsTitleMessage(title.RootElement)
            && XboxTitleInfo.Read(title.RootElement) == new XboxTitleInfo(0xFF003ABC, true), "Nested Xbox title ID lost.");
        using var blur = System.Text.Json.JsonDocument.Parse("""{"content":{"titleid":123,"focused":false}}""");
        Check(XboxTitleInfo.Read(blur.RootElement) == new XboxTitleInfo(123, false), "Xbox title blur lost.");
        using var malformed = System.Text.Json.JsonDocument.Parse("""{"content":"invalid"}""");
        Check(XboxTitleInfo.Read(malformed.RootElement) is null, "Invalid title message accepted.");
        var menu = new XboxOverlayNavigation(commands.Enqueue);
        ControllerState Sample(ControlId key, long now, short x = 0)
        {
            input.SetState(new ControllerState { Buttons = (ushort)key, LeftX = x });
            var sample = input.Poll();
            return menu.Sample(ref sample, now) ? default : sample.State;
        }
        const ControlId chord = ControlId.View | ControlId.Menu;
        Check(Sample(chord, 0).Buttons == (ushort)chord && commands.IsEmpty, "Inactive player intercepted input.");
        menu.SetView(true, false);
        const ControlId guide = (ControlId)0x0400;
        Sample(guide, 1); Sample(guide, 2); Sample(0, 3); Sample(guide, 4);
        Check(commands.SequenceEqual(new[] { PlayerCommand.ToggleGuide, PlayerCommand.ToggleGuide }),
            "Guide should open and dismiss once per press.");
        menu.SetView(true, false);
        Sample(0, 5);
        commands.Clear();
        Check(Sample(ControlId.View, 10) == default && Sample(0, 55).Buttons == (ushort)ControlId.View
            && Sample(0, 56) == default, "Single View tap lost.");
        Check(Sample(ControlId.Menu, 100) == default && Sample(ControlId.Menu, 201).Buttons == (ushort)ControlId.Menu
            && Sample(0, 220) == default, "Single Menu hold lost.");
        Check(Sample(ControlId.View, 300) == default && Sample(chord, 340) == default, "Staggered chord leaked.");
        Sample(0, 400); Sample(ControlId.DPadRight, 410); Sample(ControlId.DPadRight, 420); Sample(0, 435);
        Sample(0, 500, -21000); Sample(0, 510); Sample(ControlId.A, 600); Sample(ControlId.A, 620); Sample(ControlId.B, 680);
        Check(commands.SequenceEqual(new[] { PlayerCommand.Open, PlayerCommand.Next, PlayerCommand.Previous, PlayerCommand.Select, PlayerCommand.Back }),
            "D-pad, stick, activation or back did not yield one command per press.");
        menu.SetView(false, false);
        Check(Sample(ControlId.B, 700) == default && Sample(0, 705) == default, "Dismissal reached the game.");
        commands.Clear();
        using var runtime = new StudioRuntime(input, StudioProfile.CreateDefault() with { ScriptsEnabled = false }, new(0, 0));
        var channel = new TestChannel();
        runtime.Attach(new XboxStreamControllerOutput(channel));
        menu.SetView(true, false);
        runtime.SetPlayerNavigation(menu);
        Wait(() => runtime.Latest?.OutputActive == true, "No output to exercise.");
        void Hold(ControlId key)
        {
            input.SetState(new ControllerState { Buttons = (ushort)key });
            int initial = input.Polls;
            Wait(() => input.Polls > initial + 5, "No controller samples.");
        }
        Hold(chord); Hold(0); Hold(ControlId.DPadDown); Hold(0); Hold(ControlId.A);
        menu.SetView(true, false);
        Hold(ControlId.A); Hold(0);
        Check(commands.SequenceEqual(new[] { PlayerCommand.Open, PlayerCommand.Next, PlayerCommand.Select }) &&
            channel.Snapshot().Where(p => p.Length == 38).All(IsNeutral), "Overlay navigation leaked into the stream.");
        Hold(ControlId.X);
        Check(channel.Snapshot().Any(p => p.Length == 38 && p[16] == 64), "Gamepad did not resume after neutral.");
        menu.SetView(true, true);
        Hold(0);
        int first = channel.Snapshot().Length;
        Hold(ControlId.B);
        Check(channel.Snapshot().Skip(first).All(IsNeutral), "Mouse-opened controls sent B to the game.");
        runtime.ConfigureVision(VisionSettings.Default with { MaximumFrameAgeMs = 1000, MaximumLatenessMs = 100 });
        runtime.BeginVisionSession();
        Wait(() => runtime.VisionStatus.SourceReady, "Vision source did not become ready.");
        Hold(0);
        Check(runtime.SetVisionArmed(true) && runtime.VisionStatus.Armed,
            "Arming assistance from the open player add-on menu failed: " + runtime.VisionStatus.Message);
        Hold(ControlId.A);
        runtime.ConfigureMovement(new("guard", ControlId.A, new OverlayMovement(), default, ""));
        Hold(ControlId.A);
        Check(runtime.EnabledMovementId == "guard" && runtime.VisionStatus.Armed && runtime.Movement.Active is null,
            "The overlay should enable movement alongside shot assistance without starting a hold.");
        menu.SetView(false, false);
        Hold(ControlId.A);
        Check(runtime.Movement.Active is null && channel.Snapshot().Skip(first).All(IsNeutral),
            "The overlay selection escaped into gameplay before release.");
        Hold(0);
        Hold(ControlId.A);
        Check(runtime.Movement.Active is not null && runtime.VisionStatus.Armed,
            "A fresh hold should activate movement and keep shot assistance armed.");
        Hold(0);
        runtime.ConfigureMovement(null);
        Check(runtime.VisionStatus.Armed, "Disabling movement disarmed shot assistance.");
        runtime.SetVisionArmed(false);
        runtime.SetPlayerNavigation(null);
        Console.WriteLine("PASS isolated player chord, tap/hold, menu actions, neutral gate and resumed gameplay");
    }

    private static void CheckRuntimeOutput(bool tap)
    {
        using var input = new FakeControllerInput();
        using var runtime = new StudioRuntime(input, StudioProfile.CreateDefault() with { ScriptsEnabled = false }, new(0, 0));
        var channel = new TestChannel();
        runtime.Attach(new XboxStreamControllerOutput(channel));
        input.SetState(new((ushort)ControlId.A, 0, 0, 0, 0, 0, 0));
        Wait(() => channel.Snapshot().Any(p => p.Length == 38 && p[16] == 16 &&
            BinaryPrimitives.ReadInt16LittleEndian(p.AsSpan(24)) == 0), "Physical input missed the direct channel.");
        Check(!input.VirtualOutputActive, "Direct output reserved the virtual USB identity.");
        // Both physical stick axes stay centered during each P2 shot.
        input.SetState(default);
        long resetAt = Stopwatch.GetTimestamp();
        Wait(() => runtime.ReadVisionSignalContext() is { Physical: { } physical, InputTimestamp: var timestamp }
            && timestamp > resetAt && physical == default, "Controller did not return to neutral.");
        runtime.ConfigureVision(VisionSettings.Default with { MaximumFrameAgeMs = 1000, MaximumLatenessMs = 100 },
            new() { Kind = VisionActionKind.RightStickStroke, TriggerPaddle = PaddleButtons.LargeRight,
                ContinueAfterTriggerRelease = tap, HoldQualificationMs = tap ? 0 : 70, StrokeDurationMs = 56, AnchorFraction = .85 });
        runtime.BeginVisionSession();
        Check(runtime.SetVisionArmed(true), "Could not arm the direct output fixture.");
        int firstReport = channel.Snapshot().Length;
        if (tap) input.TapPaddle(PaddleButtons.LargeRight);
        else input.SetState(default, PaddleButtons.LargeRight);
        Wait(() => runtime.VisionStatus.ShotToken != 0, "P2 input did not qualify a stroke.");
        Check(channel.Snapshot().Skip(firstReport).Any(p => p.Length == 38 && BinaryPrimitives.ReadInt16LittleEndian(p.AsSpan(24)) == -32767),
            "P2 did not generate full-down before forecasting.");
        var shot = runtime.VisionStatus;
        long now = Stopwatch.GetTimestamp();
        Check(runtime.SubmitVisionPrediction(new(shot.SessionGeneration, shot.ShotToken, 1, now, now, 100, 1, 0, true)),
            "Direct output rejected a qualified forecast.");
        Wait(() => runtime.LastVisionAction?.ActualAnchorTimestamp > 0, "Scheduled stroke missed its output receipt.");
        var stroke = channel.Snapshot().Skip(firstReport).Where(report => report.Length == 38)
            .Select(report => BinaryPrimitives.ReadInt16LittleEndian(report.AsSpan(24))).ToList();
        int downIndex = stroke.IndexOf(-32767);
        int upIndex = stroke.IndexOf(short.MaxValue);
        var context = runtime.ReadVisionSignalContext();
        Check(downIndex >= 0 && upIndex > downIndex && stroke.Skip(upIndex + 1).Contains((short)0)
            && context.Physical is { RightX: 0, RightY: 0 } && context.HeldPaddles == (tap ? PaddleButtons.None : PaddleButtons.LargeRight),
            "P2 did not deliver down, up and neutral with the physical stick centered.");
        input.SetState(default);

        runtime.StopOutput(false);
        Check(!channel.IsOpen && IsNeutral(channel.Snapshot()[^1]), "Stopping runtime output did not release the gamepad.");
        runtime.Attach(new FakeControllerOutput());
        Check(input.VirtualOutputActive, "Switching back did not reserve the virtual USB identity.");
    }

    private static bool IsNeutral(byte[] report) => report.Length == 38 && report.AsSpan(16, 14).IndexOfAnyExcept((byte)0) < 0;
    private static void Wait(Func<bool> condition, string message) =>
        Check(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(5)), message);
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class TestChannel : IXboxInputChannel
    {
        private readonly List<byte[]> _reports = [];
        public bool IsOpen { get; private set; } = true;
        internal bool Reject { get; set; }
        public bool TrySend(ReadOnlySpan<byte> report)
        {
            if (!IsOpen || Reject) return false;
            lock (_reports) _reports.Add(report.ToArray());
            return true;
        }
        internal byte[][] Snapshot() { lock (_reports) return _reports.ToArray(); }
        public void Dispose() => IsOpen = false;
    }

    private sealed class TestTrack : IDecodedVideoTrack, IDisposable
    {
        private Action<DecodedBgraFrame>? _frame;
        private Action? _end;
        private int _unsubscribed;
        internal bool Subscribed => Volatile.Read(ref _frame) is not null;
        internal bool Unsubscribed => Volatile.Read(ref _unsubscribed) != 0;
        public IDisposable Subscribe(Action<DecodedBgraFrame> onFrame, Action onEnded)
        {
            _end = onEnded;
            Volatile.Write(ref _frame, onFrame);
            return this;
        }
        internal void Frame(int width, int height, byte value, int? availableBytes = null)
        {
            int pitch = width * 4 + 8;
            byte[] bytes = new byte[pitch * height];
            for (int y = 0; y < height; y++) bytes.AsSpan(y * pitch, width * 4).Fill((byte)(value + y));
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try { _frame!(new(pin.AddrOfPinnedObject(), availableBytes ?? bytes.Length, pitch, width, height)); }
            finally { pin.Free(); }
        }
        internal void End() => _end!();
        public void Dispose() => Volatile.Write(ref _unsubscribed, 1);
    }
}
