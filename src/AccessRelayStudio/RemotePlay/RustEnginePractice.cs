using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using AccessRelayStudio.Core;
using AccessRelayStudio.Vision;
using static AccessRelayStudio.RemotePlay.RustMediaEngineNative;

namespace AccessRelayStudio.RemotePlay;

internal static partial class RustMediaEngineNative
{
    [LibraryImport(Library)]
    internal static partial int ar_engine_take_v1(ulong id, ulong generation, in byte config, nuint length);
    [LibraryImport(Library)]
    internal static partial int ar_engine_take_read_v1(ulong id, ulong ticket, uint stop,
        ref byte first, nuint size, out nuint written);
}

internal sealed class EnginePhysicalTake(ulong engine, ulong ticket, RecordingChannels channels)
{
    private const int Capacity = 2 << 20;
    private readonly Guid _id = Guid.NewGuid();

    internal JsonElement Read(bool stop = false)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Capacity);
        try
        {
            ThrowIfFailed(ar_engine_take_read_v1(engine, ticket, stop ? 1u : 0u, ref buffer[0],
                Capacity, out var written), nameof(ar_engine_take_read_v1));
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, checked((int)written)));
            return doc.RootElement.Clone();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal MacroRecording? FinishInput()
    {
        var data = Read(true);
        if (data.TryGetProperty("failed", out var failure) && failure.GetBoolean())
            throw new InvalidOperationException(data.GetProperty("message").GetString());
        if (!data.GetProperty("hasInput").GetBoolean()) return null;
        if (data.GetProperty("channels").GetUInt32() != (uint)channels)
            throw new InvalidDataException("The capture channels changed.");
        var frames = data.GetProperty("frames").Deserialize<ImmutableArray<RecordedFrame>>(JsonSerializerOptions.Web);
        var take = new MacroRecording(_id, "Untitled recording", channels, frames, data.GetProperty("durationMs").GetInt32());
        take.Validate();
        return take;
    }

    internal StrokeCaptureStatus Strokes(bool stop = false)
    {
        var data = Read(stop);
        if (data.TryGetProperty("failed", out var failure) && failure.GetBoolean())
            throw new InvalidOperationException(data.GetProperty("message").GetString());
        var status = data.Deserialize<StrokeCaptureStatus>(JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("No stroke sample status.");
        foreach (var template in status.Templates ?? []) template.Validate();
        return status with { Templates = status.Templates ?? [] };
    }
}

internal sealed partial class RustEngineSession
{
    internal Task<EnginePhysicalTake> RecordInputAsync(RecordingChannels channels, ulong epoch, CancellationToken cancellation)
    {
        if (!RecordingFilter.IsValid(channels)) throw new ArgumentException("Select recording channels.", nameof(channels));
        return PhysicalTakeAsync(channels, false, 1, 0, 0, "", epoch, cancellation);
    }

    internal Task<EnginePhysicalTake> RecordStrokesAsync(bool verified, int target, int existing, int countdown,
        string profileId, ulong epoch, CancellationToken cancellation) =>
        PhysicalTakeAsync(RecordingChannels.None, verified, target, existing, countdown, profileId, epoch, cancellation);

    private Task<EnginePhysicalTake> PhysicalTakeAsync(RecordingChannels channels, bool verified,
        int target, int existing, int countdown, string profile, ulong epoch, CancellationToken cancellation) => Task.Run(() =>
    {
        ulong id = Id;
        ulong ticket = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray()) | 1UL;
        var config = JsonSerializer.SerializeToUtf8Bytes(new
        {
            kind = channels == RecordingChannels.None ? 2 : 1, channels, verified, ticket, epoch, target, existing, countdown, profile
        });
        cancellation.ThrowIfCancellationRequested();
        var result = ar_engine_take_v1(id, _generation, in config[0], (nuint)config.Length);
        if (result != Ok) cancellation.ThrowIfCancellationRequested();
        ThrowIfFailed(result, nameof(ar_engine_take_v1));
        var take = new EnginePhysicalTake(id, ticket, channels);
        if (cancellation.IsCancellationRequested)
        {
            try { _ = take.Read(true); }
            catch (Exception error) { Trace.TraceWarning("Closing cancelled capture. {0}", error.GetType().Name); }
            cancellation.ThrowIfCancellationRequested();
        }
        return take;
    }, cancellation);

    private static readonly JsonSerializerOptions TakeJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal async Task<EngineRecording> RecordTrainingAsync(string folder, IVisionCaptureProfile profile, string source,
        nint window, uint pid, CancellationToken cancellation, VisionSettings? captureOverride = null)
    {
        await _visionTransaction.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!_visionActive) throw new InvalidOperationException("Start the selected live preview first.");
            var setup = await Task.Run(() =>
            {
                var live = ReadVision();
                var controller = Read(0, [], out _);
                var current = _settings.Vision;
                var settings = captureOverride ?? current;
                if (captureOverride is not null && ((live.Modes & 5) != 0 ||
                    settings.TrainingCapture.EvidenceMode != VisionEvidenceMode.SceneFirst))
                    throw new InvalidOperationException("Calibration requires capture-only scene evidence.");
                if (current.CameraView != profile.CameraView || current.AnimationProfile != profile.AnimationProfile
                    || current.AnimationProfile != settings.AnimationProfile || current.CameraView != settings.CameraView)
                    throw new InvalidOperationException("Restart the preview with the selected profile and camera.");
                var layout = settings.TrainingCapture;
                settings.Validate();
                profile.Validate();
                profile.ValidateCapture(layout);
                if (!layout.Configured || live.Width != layout.SourceWidth || live.Height != layout.SourceHeight || live.Failed != 0
                    || live.Capture <= 0 || Stopwatch.GetElapsedTime(live.Capture).TotalMilliseconds > settings.MaximumFrameAgeMs
                    || !VisionTrainingCaptureSettings.Contains(layout.GameplayRegion, settings.Crop))
                    throw new InvalidOperationException("Confirm the capture layout on a fresh preview.");
                int version = (int)layout.EvidenceMode + 1;
                if (version >= 3 && ((live.Modes & 2) == 0 || (live.Flags & 1) == 0))
                    throw new InvalidOperationException("Acquire the selected player and regions before training.");
                var streams = profile.EvidenceRegions(settings).Select(r => new
                {
                    r.Name, r.File, r.Width, r.Height, stride = checked(r.Width * 4), pixelFormat = "BGRA8", r.Crop
                }).ToArray();
                long limit = version == 1 ? VisionTrainingRecorder.EvidenceByteLimit : VisionTrainingRecorder.SceneEvidenceByteLimit;
                bool scene = version == 2;
                var composition = _settings.CoPilot.Enabled
                    ? new ControllerInputComposition(_settings.CoPilot, (controller.Connected & 1) != 0, (controller.Connected & 2) != 0) : null;
                var metadata = new
                {
                    schemaVersion = 1, shotProfileFingerprint = profile.ConfigurationFingerprint, settings.AnimationProfile,
                    profile.CameraView, captureWidth = live.Width, captureHeight = live.Height, stride = live.Width * 4, settings.Crop,
                    storedWidth = 256, storedHeight = 256, storedStride = 1024, pixelFormat = "BGRA8",
                    preprocessing = scene ? "scene-first-untracked-v1" : "bgra8-player-crop-nearest256-bilinear-rgb-unit-ntchw-v2",
                    sourceTitle = source, shotProfile = profile.ExportProfile(), stopwatchFrequency = Stopwatch.Frequency,
                    capturePipeline = new { atStart = new { sampleTicks = live.Completed, framesPublished = live.Sequence } },
                    labelsRequired = "Only reviewed practice experiments can supply target release labels.",
                    captureTimeBasis = window == 0 ? CapturePipelineSnapshot.DecoderReceipt : CapturePipelineSnapshot.WindowReceipt,
                    timingScope = "Capture ticks measure local receipt. Controller acceptance measures local submission.",
                    captureEvidence = new
                    {
                        version, layout.Purpose, layout, acquisitionOnly = scene && layout.FeedbackRegion is null,
                        tracking = version switch { 4 => "identity-pose-v1", 3 => "visual-anchors-v1", 2 => "unannotated-scene", _ => "fixed-region" },
                        streams, controllerTraceFile = "controller-trace.json", inputComposition = composition, maximumVisualBytes = limit,
                        labelStatus = "Raw synchronized evidence. Labels require extraction and review.",
                        shotTokenScope = "Automatic assistance is disabled during manual capture."
                    }
                };
                var context = JsonSerializer.SerializeToElement(new
                {
                    geometry = new { version, width = live.Width, height = live.Height, streams }, metadata
                }, TakeJson);
                return (Source: new GameRecordingSource(source, "BGRA8", profile.Id.ToString(), context), Limit: limit);
            }, cancellation).ConfigureAwait(false);
            return await RecordAsync(EngineRecordingMode.Training, folder, setup.Source, window, pid, cancellation,
                TimeSpan.FromSeconds(10), setup.Limit).ConfigureAwait(false);
        }
        finally { _visionTransaction.Release(); }
    }
}
