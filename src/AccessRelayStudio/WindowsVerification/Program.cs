using System.Diagnostics;
using System.Runtime.InteropServices;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;

using var verificationTrace = VerificationTrace.Open();
if (args is ["--gc-trace-probe"]) { VerificationTrace.Probe(); return; }

// Allow optional --xbox-backend gstreamer|rust anywhere on the command line.
var filteredArgs = new List<string>(args.Length);
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--xbox-backend" && i + 1 < args.Length)
    {
        string value = args[++i];
        XboxMediaBackendSelection.Override = value.ToLowerInvariant() switch
        {
            "rust" => XboxMediaBackend.Rust,
            "gstreamer" => XboxMediaBackend.GStreamer,
            _ => throw new ArgumentException($"Unknown --xbox-backend value '{value}'. Use 'gstreamer' or 'rust'.")
        };
    }
    else filteredArgs.Add(args[i]);
}
args = filteredArgs.ToArray();

// These opt-in checks must exercise the packaged candidate. Otherwise the
// development resolver can select an older DLL from a source checkout.
if (args is ["--rust-caption-document" or "--rust-control-replay" or "--xbox-rust-loopback" or "--xbox-rust-abi"]
    or ["--rust-recorded-control", _, _]
    or ["--recorded-decode", _, _, "rust", _, _, _]
    or ["--xbox-ab-benchmark", _])
{
    var engine = new FileInfo(Path.Combine(AppContext.BaseDirectory, "AccessRelay.MediaEngine.dll"));
    if (!engine.Exists || (engine.Attributes & FileAttributes.ReparsePoint) != 0)
        throw new InvalidDataException("Place the matching Experimental engine beside WindowsVerification.");
}

if (args is ["--caption-fusion"]) { CaptionFusionChecks.Run(); GameOverlayChecks.CheckCaptions(); return; }
if (args is ["--caption-audio"]) { CaptionAudioChecks.Run(); return; }
if (args is ["--rust-caption-document"])
{
    AppContext.SetSwitch("AccessRelayStudio.Experimental", true);
    CaptionModelChecks.VerifyNativeDocument();
    Console.WriteLine("PASS native caption document, speaker editing, revision and storage.");
    return;
}
if (args is ["--caption-models-check"]) { await CaptionModelChecks.RunAsync(); return; }
if (args is ["--caption-models-vulkan"]) { await CaptionModelChecks.RunAsync(vulkan: true); return; }
if (args is ["--caption-models-probe"]) { CaptionModelChecks.Probe(); return; }
if (args is ["--caption-visuals", .. var cropFiles]) { CaptionVisualChecks.Run(cropFiles); return; }
if (args is ["--rust-ocr-reference", var captureModelsDirectory, var ocrOutput])
{
    RecordedOcrChecks.Write(captureModelsDirectory, ocrOutput);
    return;
}
if (args is ["--rust-image-reference", var destination])
{
    RustImageReference.Write(destination);
    return;
}
if (args is ["--rust-audio-reference", var audioDestination])
{
    RustAudioReference.Write(audioDestination);
    return;
}
if (args is ["--rtmo-checks"])
{
    RtmoChecks.Verify();
    return;
}
if (args is ["--object-detector-checks", .. var checkedStudio] && checkedStudio.Length <= 1) { ObjectDetectorChecks.Run(checkedStudio.FirstOrDefault()); return; }
if (args is ["--object-detector-live", var detectorStudio]) { ObjectDetectorChecks.Live(detectorStudio); return; }
if (args is ["--catalog-benchmark", var catalogStudio, var pluginModels])
{
    RtmoChecks.CatalogBenchmark(catalogStudio, pluginModels);
    return;
}
if (args is ["--rtmo-live-checks", var rtmoStudio])
{
    RtmoChecks.Live(rtmoStudio);
    return;
}
if (args is ["--rtmo-benchmark", var installation, var archives, var framesFile, var backend])
{
    RtmoChecks.Benchmark(installation, archives, framesFile, backend);
    return;
}

if (args is ["--soundboard"]) { SoundboardChecks.Run(); return; }

if (args is ["--rust-lua-replay"]) { RustLuaParityChecks.RunIsolated(); return; }
if (args is ["--rust-control-replay"]) { RustControlChecks.Run(); return; }
if (args is ["--rust-recorded-control", var recordedGame, var recordedDiagnostics])
{
    RustRecordedControlChecks.Run(recordedGame, recordedDiagnostics);
    return;
}
if (args is ["--recorded-decode", var gameRoot, var packetTable, var decoderKind, var length, var ringMode, var resultsFile])
{
    XboxAbBenchmark.RecordedDecode(gameRoot, packetTable, decoderKind, length, ringMode, resultsFile);
    return;
}
if (args is ["--xbox-rust-loopback"]) { await XboxRustLoopbackChecks.RunAsync(); return; }
if (args is ["--xbox-rust-abi"]) { await XboxRustEngineChecks.RunAsync(); return; }
if (args is ["--xbox-ab-benchmark", var abOutput]) { XboxAbBenchmark.Run(abOutput); return; }
if (args is ["--xbox-recording-overhead", "--exact-gpu"]) { XboxDecoderBenchmark.RecordingOverhead(true); return; }
if (args is ["--xbox-recording-overhead"]) { XboxDecoderBenchmark.RecordingOverhead(); return; }
if (args is ["--xbox-loss-recovery", "--concealment"]) { XboxConcealmentChecks.Run(); return; }
if (args is ["--xbox-loss-recovery"])
{
    await GStreamerLoopbackChecks.Run(impair: true);
    return;
}
if (args is ["--narration-silent-output"])
{
    NarrationChecks.SilentPlayback().GetAwaiter().GetResult();
    return;
}

if (args is ["--narration-only"] or ["--narration-pack", _, _])
{
    NarrationChecks.RunAsync(args.ElementAtOrDefault(1), args.ElementAtOrDefault(2)).GetAwaiter().GetResult();
    return;
}

if (args is ["--voice-models" or "--voice-models-untimed", var convertedSpeech, .. var voiceModels])
{
    VoiceModelChecks.RunAsync(convertedSpeech, args[0] == "--voice-models", voiceModels).GetAwaiter().GetResult();
    return;
}

if (args is ["--transcription-models", .. var transcriptionModels]) { VoiceModelChecks.TranscribeAsync(transcriptionModels).GetAwaiter().GetResult(); return; }
if (args is ["--speech-models", var spokenOutput, .. var speechModels]) { VoiceModelChecks.SpeakAsync(spokenOutput, speechModels).GetAwaiter().GetResult(); return; }

if (args is ["--compare-speech", var spokenFile, .. var convertedFiles]) { VoiceModelChecks.Compare(spokenFile, convertedFiles); return; }

if (args is ["--rollback-calibration", var fixtureRoot, var operation])
{
    // Only the isolated recording round-trip driver may create this test archive.
    if (operation is not ("create" or "read") || !File.Exists(Path.Combine(fixtureRoot, "fixture-rollback")))
        throw new ArgumentException("Supply the isolated rollback fixture and either create or read.");
    using var scenario = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Environment.GetEnvironmentVariable("ACCESSRELAY_GAME_FIXTURE")
        ?? throw new ArgumentException("Set ACCESSRELAY_GAME_FIXTURE to the add-on test JSON.")));
    var gameId = scenario.RootElement.GetProperty("gameId").GetString()!;
    if (gameId.Length is < 1 or > 60 || gameId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
        throw new InvalidDataException("Invalid test add-on identifier.");
    var profileFile = Directory.GetFiles(Path.Combine(fixtureRoot, "Plugins", gameId, "Profiles"), "*.json").Single();
    var profileId = Guid.ParseExact(Path.GetFileNameWithoutExtension(profileFile), "N");
    var saved = new VisionSettingsStore(Path.Combine(fixtureRoot, "Vision")).Load(profileId);
    var path = Path.Combine(fixtureRoot, "Calibration", profileId.ToString("N") + ".json");
    var estimate = VisionCalibration.Estimate(Enumerable.Range(1, 5)
        .Select(i => new VisionCalibrationAttempt("synthetic-" + i, true, true, i + 4)), 0);
    // This digest identifies an artificial test vector. No model or output is enabled.
    string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("local rollback test"u8));
    if (saved.ModelManifestPath.Length != 0 || saved.CorrectionMs != estimate.RecommendedCorrectionMs ||
        saved.TempoCorrectionMs != 3 || saved.CameraView != scenario.RootElement.GetProperty("expected").GetProperty("cameraView").GetString()
        || !saved.AnimationProfile.StartsWith(scenario.RootElement.GetProperty("animationPrefix").GetString()!, StringComparison.Ordinal))
        throw new InvalidDataException("Synthetic timing or model state did not survive.");
    if (operation == "create")
    {
        if (File.Exists(path)) throw new IOException("Never overwrite an existing calibration.");
        VisionCalibration.Save(path, new()
        {
            ModelManifestHash = digest, AnimationProfile = saved.AnimationProfile, GameVersion = "Synthetic",
            CameraConfiguration = saved.CameraView, ExecutionProvider = saved.ExecutionProviderName,
            ProcedureVersion = "synthetic-rollback", CaptureWidth = 1920, CaptureHeight = 1080,
            Crop = saved.Crop, CreatedAtUtc = DateTimeOffset.UtcNow, Estimate = estimate
        });
    }
    var archive = VisionCalibration.Load(path);
    if (!archive.Matches(digest, saved, 1920, 1080) || archive.Estimate != estimate ||
        archive.Matches(digest, saved, 1280, 720))
        throw new InvalidDataException("Synthetic calibration identity or estimate changed.");
    Console.WriteLine("PASS synthetic calibration archive and timing, including mismatched dimensions.");
    return;
}

if (args is ["--player-preview", var previewPid, var previewHandle, var previewPath])
{
    PlayerFrameObserver.Run(uint.Parse(previewPid), (nint)long.Parse(previewHandle), previewPath, preview: true);
    return;
}
if (args is ["--player-frames", var playerPid, var playerHandle, var responseRoot])
{
    PlayerFrameObserver.Run(uint.Parse(playerPid), (nint)long.Parse(playerHandle), responseRoot);
    return;
}

if (args is ["--focus-frames", var window, var processId, var x, var y, var csv])
{
    FocusFrameObserver.Run((nint)long.Parse(window), uint.Parse(processId), int.Parse(x), int.Parse(y), csv);
    return;
}

if (args is ["--game-recording", var gameRecordings]) { GameRecordingChecks.Run(gameRecordings); return; }
if (args is ["--catalog-roundtrip", var captureScratch, var archiveScratch])
{
    await RecordingMoveChecks.RoundTripAsync(captureScratch, archiveScratch);
    return;
}
if (args is ["--recording-moves", var movedRecordings, .. var otherDrive]) { await RecordingMoveChecks.RunAsync(movedRecordings, otherDrive.FirstOrDefault()); return; }
if (args is ["--game-recording-large", var largeRecordings, var gigabytes])
{ GameRecordingChecks.RunLarge(largeRecordings, double.Parse(gigabytes, System.Globalization.CultureInfo.InvariantCulture)); return; }
if (args is ["--game-recording-interrupted", var interrupted]) { GameRecordingChecks.RunUntilKilled(interrupted); return; }
if (args is ["--game-recording-window", var windowRecordings, var gameWindow, var windowSeconds])
{ GameRecordingChecks.RunWindow(windowRecordings, (nint)long.Parse(gameWindow), int.Parse(windowSeconds)); return; }
if (args is ["--xbox-webrtc-loopback", "--main-1440p", "--record", var streamRecordings])
{
    GStreamerLoopbackChecks.Run(main1440p: true, renderSeconds: 20, recordTo: streamRecordings).GetAwaiter().GetResult();
    return;
}
// Compare shot timing with and without a recording, on a picture as heavy as the real stream (1080p60, about 27 Mbps).
if (args is ["--recording-schedule", var recordedSchedule, .. var recordInto] && recordInto.Length <= 1)
{
    if (File.Exists(recordedSchedule)) throw new IOException("Use a new scheduling output file.");
    GStreamerLoopbackChecks.Run(schedule: recordedSchedule, recordTo: recordInto.FirstOrDefault(), heavy: true).GetAwaiter().GetResult();
    return;
}
if (args is ["--xbox-webrtc-schedule", "auto" or "cpu", var schedule])
{
    if (File.Exists(schedule)) throw new IOException("Use a new scheduling output file.");
    GStreamerLoopbackChecks.Run(forceCpu: args[1] == "cpu", schedule: schedule).GetAwaiter().GetResult();
    return;
}

if (args is ["--xbox-webrtc-loopback"] or ["--xbox-webrtc-loopback", "--cpu-color" or "--watch-only" or "--main-1440p" or "--software"])
{
    try
    {
        GStreamerLoopbackChecks.Run(forceCpu: args.Contains("--cpu-color"),
            watchOnlySeconds: args.Contains("--watch-only") ? 75 : 0, main1440p: args.Contains("--main-1440p"),
            preferSoftware: args.Contains("--software")).GetAwaiter().GetResult();
    }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--xbox-voice-loopback"])
{
    try
    {
        // A console can listen from the start or only after the second offer.
        XboxVoiceLoopbackChecks.Run(answersBothWaysFirst: false).GetAwaiter().GetResult();
        XboxVoiceLoopbackChecks.Run(answersBothWaysFirst: true).GetAwaiter().GetResult();
    }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--xbox-player-reconnect"] or ["--xbox-player-reconnect", "--rapid"])
{
    try { GStreamerLoopbackChecks.CheckPlayerReconnect(rapid: args.Length == 2); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}
if (args is ["--xbox-color-benchmark"]) { XboxColorConversionBenchmark.Run(); return; }
if (args is ["--xbox-decoder-benchmark"]) { XboxDecoderBenchmark.Run(); return; }
if (args is ["--xbox-decoder-buffering"]) { XboxDecoderBenchmark.Run(buffering: true); return; }
if (args is ["--decoder-checks"]) { DirectStreamChecks.CheckDecoderBuffering(); return; }
if (args is ["--xbox-controller-checks"]) { DirectStreamChecks.CheckController(); return; }
if (args is ["--xbox-gpu-regions"]) { XboxTextureChecks.Run(); return; }
if (args is ["--xbox-d3d12-nv12"]) { XboxD3D12Nv12Checks.Run(benchmarkOnly: false); return; }
if (args is ["--xbox-d3d12-nv12", "--bench"]) { XboxD3D12Nv12Checks.Run(benchmarkOnly: true); return; }

if (args is ["--game-overlay"]) { GameOverlayChecks.Run(); return; }

if (args is ["--stream-evidence"]) { DirectStreamChecks.CheckStreamEvidence(); return; }
if (args is ["--direct-stream"])
{
    XboxDecoderSelectionChecks.Run();
    XboxStreamReadingChecks.Run();
    DirectStreamChecks.Run();
    XboxHomeServiceChecks.Run().GetAwaiter().GetResult();
    XboxLibraryChecks.Run().GetAwaiter().GetResult();
    PcGameScannerChecks.Run();
    return;
}

if (args is ["--input-lifetime"]) { InputLifetimeChecks.Run(); SdlGamepadChecks.Run(); await OutputRouteChecks.RunAsync(); return; }
if (args is ["--game-switches"]) { RuntimeAccessibilityChecks.GameSwitches(); return; }
if (args is ["--idle-wake"]) { RuntimeAccessibilityChecks.CheckIdleWake(); return; }
if (args is ["--shot-trainer"]) { RuntimeShotTrainerChecks.Run(); return; }
if (args is ["--profile-save-checks"]) { ProfileSaveChecks.Run(); return; }

if (args is ["--signal-context"])
{
    RuntimeSignalContextChecks.Run();
    return;
}

if (args is ["--diagnostic-recording", var diagnosticDirectory])
{
    DiagnosticRecordingChecks.Run(diagnosticDirectory);
    return;
}
if (args is ["--diagnostic-clips", var clipDirectory, ..] && args.Length <= 3)
{
    ShotClipChecks.Run(clipDirectory, args.ElementAtOrDefault(2));
    return;
}
if (args is ["--diagnostic-session"])
{
    PreviewSessionChecks.Run(diagnosticOnly: true);
    return;
}

if (args is ["--capture-cadence", var cadenceEvidence, var savedTake])
{
    CaptureCadenceChecks.Run(cadenceEvidence, savedTake);
    return;
}








if (args.Contains("--cuda-preprocessing-probe", StringComparer.Ordinal))
{
    Environment.ExitCode = CudaPreprocessingProbe.Run(args);
    return;
}

if (args.Contains("--gpu-preprocessing-only", StringComparer.Ordinal))
{
    GpuPreprocessingChecks.Run();
    return;
}

if (args is ["--fragmented-audio"]) { FragmentedAudioChecks.RunAsync().GetAwaiter().GetResult(); return; }
if (args is ["--audio-source", var sourceManifest, var sourceData, var sourceInput]) { FragmentedAudioChecks.RunSourceAsync(sourceManifest, sourceData, sourceInput).GetAwaiter().GetResult(); return; }
if (args is ["--voice-dataset"]) { VoiceDatasetChecks.RunAsync().GetAwaiter().GetResult(); VoiceTrainingChecks.Run(); return; }
if (args is ["--voice-training", var trainingRoot, var trainingScripts, .. var trainingSpeech]) { VoiceTrainingChecks.RunRealAsync(trainingRoot, trainingScripts, trainingSpeech.ElementAtOrDefault(0), trainingSpeech.ElementAtOrDefault(1)).GetAwaiter().GetResult(); return; }
if (args is ["--voice-dataset-worker", var speakerHost, var speakerModels, var speakerOutput, .. var speakerFiles])
{
    VoiceDatasetChecks.RunWorkerAsync(speakerHost, speakerModels, speakerOutput, speakerFiles).GetAwaiter().GetResult();
    return;
}
if (args.Contains("--voice-effects-only", StringComparer.Ordinal))
{
    VoiceEffectsChecks.Run();
    return;
}

if (args.Contains("--preview-source", StringComparer.Ordinal))
{
    PreviewSessionChecks.RunSource();
    return;
}
if (args is ["--preview-diagnostics", var diagnosticsPath])
{
    PreviewSessionChecks.Run(diagnosticsPath);
    return;
}
if (args.Contains("--preview-only", StringComparer.Ordinal))
{
    PreviewSessionChecks.Run();
    return;
}

BufferCheck();
if (args.Contains("--capture-only", StringComparer.Ordinal))
{
    CaptureCheck();
    return;
}
if (args.Contains("--gpu-capture-only", StringComparer.Ordinal))
{
    CaptureCheck(gpu: true);
    return;
}
if (!args.Contains("--buffer-only", StringComparer.Ordinal))
{
    RuntimeTrainingChecks.Run();
    RuntimeAccessibilityChecks.Run();
    if (!args.Contains("--no-capture", StringComparer.Ordinal))
    {
        CaptureCheck();
        PreviewSessionChecks.Run();
    }
}

static void Check(bool value, string reason)
{
    if (!value) throw new InvalidOperationException(reason);
}

static void BufferCheck()
{
    using var buffer = new LatestFrameBuffer();
    nint mapped = Marshal.AllocHGlobal(72);
    try
    {
        var data = new byte[72];
        Array.Fill(data, (byte)17);
        Marshal.Copy(data, 0, mapped, data.Length);
        Check(buffer.PublishMapped(mapped, 24, 4, 3, 101, 1, 1, compositorTicks: 201), "Publish A failed.");
        Check(buffer.TryAcquireLatest(out var first), "Acquire A failed.");
        Check(first!.CaptureTicks == 101 && first.CompositorTicks == 201, "Receipt and leading compositor timestamps were conflated.");
        Check(first!.Buffer.Length == 48 && first.Stride == 16 && first.Pixels.Span[^1] == 17, "Row pitch was not removed.");
        Check(buffer.PublishMapped(mapped, 24, 4, 3, 102, 2, 1), "Publish B failed.");
        Check(buffer.TryAcquireLatest(out var second), "Acquire B failed.");
        Check(buffer.PublishMapped(mapped, 24, 4, 3, 103, 3, 1), "Publish C failed.");
        Check(buffer.TryAcquireLatest(out var third), "Acquire C failed.");
        Array.Fill(data, (byte)42);
        Marshal.Copy(data, 0, mapped, data.Length);
        Check(!buffer.PublishMapped(mapped, 24, 4, 3, 104, 4, 1), "All leased slots should drop new frames.");
        Check(first.Pixels.Span[0] == 17 && second!.Pixels.Span[0] == 17 && third!.Pixels.Span[0] == 17, "In-flight buffers were overwritten.");
        first.Dispose(); first.Dispose();
        Check(buffer.PublishMapped(mapped, 24, 4, 3, 104, 4, 1), "Released slot was not reused.");
        Check(buffer.PublishMapped(mapped, 24, 4, 3, 105, 5, 1), "Pending newest frame was not replaced.");
        Check(buffer.TryAcquireLatest(out var latest) && latest!.Sequence == 5, "Consumer did not receive newest frame.");
        Check(latest!.CompositorTicks is null, "A reused slot retained stale compositor metadata.");
        Check(buffer.BufferUnavailable == 1 && buffer.PendingReplacements == 1,
            "Buffer exhaustion and pending replacement were conflated.");
        buffer.Dispose();
        Check(latest!.Pixels.Span[0] == 42 && second!.Pixels.Span[0] == 17, "Dispose invalidated outstanding leases.");
        second!.Dispose(); third!.Dispose(); latest.Dispose();
        Check(!buffer.TryAcquireLatest(out _), "Disposed buffer still returned data.");
        for (int i = 0; i < data.Length; i++) data[i] = (byte)i;
        Marshal.Copy(data, 0, mapped, data.Length);
        using var contiguous = new LatestFrameBuffer();
        Check(contiguous.PublishMapped(mapped, 16, 4, 3, 106, 1, 1), "Contiguous copy failed.");
        Check(contiguous.TryAcquireLatest(out var packed), "Contiguous copy was unavailable.");
        using (packed) Check(packed!.Pixels.Span.SequenceEqual(data.AsSpan(0, 48)), "Contiguous fast copy changed pixels or row alignment.");
        Console.WriteLine("SUCCESS: bounded buffer, row pitch, latest-frame replacement, lease ownership and disposal verified.");
    }
    finally { Marshal.FreeHGlobal(mapped); }
}

static void CaptureCheck(bool gpu = false)
{
    int apartment = Native.RoInitialize(1);
    Marshal.ThrowExceptionForHR(apartment);
    string className = "AccessRelayCaptureCheck_" + Environment.ProcessId;
    Native.WindowProc callback = (hwnd, message, wparam, lparam) =>
    {
        if (message == 0x113)
        {
            Native.InvalidateRect(hwnd, 0, false);
            return 0;
        }
        if (message == 0xF)
        {
            nint dc = Native.BeginPaint(hwnd, out var paint);
            nint brush = Native.CreateSolidBrush((uint)(Environment.TickCount & 0x00FFFFFF));
            Native.FillRect(dc, ref paint.Rectangle, brush);
            Native.DeleteObject(brush);
            Native.EndPaint(hwnd, ref paint);
            return 0;
        }
        return Native.DefWindowProc(hwnd, message, wparam, lparam);
    };
    nint instance = Native.GetModuleHandle(null);
    var windowClass = new Native.WindowClass { Callback = callback, Instance = instance, ClassName = className };
    Check(Native.RegisterClass(ref windowClass) != 0, "RegisterClass failed.");
    nint window = Native.CreateWindowEx(0, className, "AccessRelay capture verification", 0x10CF0000,
        40, 40, 320, 240, 0, 0, instance, 0);
    Check(window != 0, "CreateWindowEx failed.");
    try
    {
        Native.UpdateWindow(window);
        Native.SetTimer(window, 1, 16, 0);
        using var capture = RemotePlayCapture.Open(window, gpu);
        using var first = WaitFrame(capture);
        long age = Stopwatch.GetTimestamp() - first.CaptureTicks;
        Check(age >= 0 && age < 5 * Stopwatch.Frequency, "Capture timestamp is not on the QPC timeline.");
        Check(first.CompositorTicks > 0 && (gpu ? first.CaptureReadbackMs is null : first.CaptureReadbackMs >= 0), "Capture lost original compositor metadata or readback timing.");
        Check(first.Width > 100 && first.Height > 100 && first.Pixels.Span.AnyNonzero(), "Captured pixels were empty.");
        int initialWidth = first.Width;
        long initialGeneration = first.SourceGeneration;
        Native.SetWindowPos(window, 0, 0, 0, 380, 280, 0x6);
        CapturedVisionFrame? resized = null;
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(5))
        {
            var candidate = WaitFrame(capture);
            Console.WriteLine($"Resize sample: {candidate.Width}x{candidate.Height}, generation {candidate.SourceGeneration}.");
            if (candidate.Width != initialWidth) { resized = candidate; break; }
            candidate.Dispose();
        }
        using (resized)
            Check(resized is not null && resized.SourceGeneration > initialGeneration, "Resize did not invalidate the generation.");
        Native.ShowWindow(window, 6);
        Pump();
        Check(!capture.Status.IsRunning && !capture.TryAcquireLatest(out _), "Minimized source remained eligible.");
        Native.ShowWindow(window, 9);
        using var restored = WaitFrame(capture);
        Native.DestroyWindow(window);
        window = 0;
        Pump();
        Check(!capture.Status.IsRunning, "Closed window remained running.");
        Console.WriteLine($"SUCCESS: WGC {(gpu ? "NVIDIA GPU" : "CPU")} synthetic-window BGRA capture, QPC timestamps, resize, minimize/restore, close. Initial frame {initialWidth}x{first.Height}.");
        GC.KeepAlive(callback);
    }
    finally
    {
        if (window != 0) Native.DestroyWindow(window);
        Native.UnregisterClass(className, instance);
        Native.RoUninitialize();
        GC.KeepAlive(callback);
    }
}

static CapturedVisionFrame WaitFrame(RemotePlayCapture capture)
{
    var timeout = Stopwatch.StartNew();
    while (timeout.Elapsed < TimeSpan.FromSeconds(5))
    {
        Pump();
        if (capture.TryAcquireLatest(out var frame)) return frame!;
        if (!capture.Status.IsRunning) throw new InvalidOperationException(capture.Status.Message);
        capture.FrameReady.WaitOne(5);
    }
    throw new TimeoutException("No captured frame: " + capture.Status.Message);
}

static void Pump()
{
    while (Native.PeekMessage(out var message, 0, 0, 0, 1))
    {
        Native.TranslateMessage(ref message);
        Native.DispatchMessage(ref message);
    }
}

static class PixelChecks
{
    internal static bool AnyNonzero(this ReadOnlySpan<byte> pixels)
    {
        for (int i = 0; i < pixels.Length; i += 4)
            if ((pixels[i] | pixels[i + 1] | pixels[i + 2]) != 0) return true;
        return false;
    }
}

static class Native
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate nint WindowProc(nint hwnd, uint message, nint wparam, nint lparam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WindowClass { internal uint Style; internal WindowProc Callback; internal int ClassExtra, WindowExtra; internal nint Instance, Icon, Cursor, Background; internal string? MenuName; internal string ClassName; }
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] internal struct Paint { internal nint Dc; internal int Erase; internal Rect Rectangle; internal int Restore, Update; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] internal byte[] Reserved; }
    [StructLayout(LayoutKind.Sequential)] internal struct Message { internal nint Hwnd; internal uint Id; internal nint Wparam, Lparam; internal uint Time; internal int X, Y; internal uint Private; }
    [DllImport("combase.dll")] internal static extern int RoInitialize(uint type);
    [DllImport("combase.dll")] internal static extern void RoUninitialize();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern nint GetModuleHandle(string? module);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern ushort RegisterClass(ref WindowClass value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern bool UnregisterClass(string name, nint instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern nint CreateWindowEx(uint exStyle, string name, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern nint DefWindowProc(nint hwnd, uint message, nint wparam, nint lparam);
    [DllImport("user32.dll")] internal static extern bool PeekMessage(out Message message, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] internal static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] internal static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll")] internal static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] internal static extern bool UpdateWindow(nint hwnd);
    [DllImport("user32.dll")] internal static extern nint SetTimer(nint hwnd, nint id, uint interval, nint callback);
    [DllImport("user32.dll")] internal static extern bool InvalidateRect(nint hwnd, nint rect, bool erase);
    [DllImport("user32.dll")] internal static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] internal static extern nint BeginPaint(nint hwnd, out Paint paint);
    [DllImport("user32.dll")] internal static extern bool EndPaint(nint hwnd, ref Paint paint);
    [DllImport("gdi32.dll")] internal static extern nint CreateSolidBrush(uint color);
    [DllImport("user32.dll")] internal static extern int FillRect(nint dc, ref Rect rect, nint brush);
    [DllImport("gdi32.dll")] internal static extern bool DeleteObject(nint value);
}
