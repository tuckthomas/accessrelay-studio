# Gameplay diagnostic recordings

Studio saves the original pixels, timestamps, input context, signal observations and controller decisions in one local recording. An installed add-on supplies interpretation of its own feedback. See [Marketplace](marketplace.md) for package documentation.

Choose **Record diagnostics** beside the gameplay
preview. Start the preview and record an attempt. A failed detection needs no completed action receipt. Stop recording
after the attempt, or let its 15-second limit finish it. Assistance keeps its
existing state; recording never arms or disarms it. Training clip recording and
diagnostic recording cannot run together.

**Open diagnostic folder** opens the saved evidence under
`Diagnostics/VisionRecordings/diagnostic-*` in the application installation.
Open `review.html`, then select that recording's folder. The local viewer shows
the fill graph, exact captured image and region outline, measured velocity,
uncertainty, forecast and output decisions, physical/requested right-stick axes,
and processing/recording times. No server, Python or internet connection is needed.

`diagnostic.json` binds each image to its capture sequence, generation, local
capture/compositor timestamps, dimensions/stride, signal observation, physical
input context, requested output, controller arbiter state, last action receipt,
prediction submission/acceptance and capture-pipeline counters. Its context records
the selected profile/source, effective settings, app version and predictor version.
Images are native BGRA8 with no resize or lossy encoding. Each `.bgra.gz` file
decompresses to exactly `stride * height` bytes. The viewer converts BGRA to RGBA
for display and overlays the recorded signal region.

The diagnostic writer copies images into a three-image queue and compresses them
off the capture thread. If storage falls behind, the frame's detection/input record
is retained with `imageStatus=writerQueueFull`. `copyMs`, `queueMs`, `writeMs`, saved
and skipped counts expose recording overhead. Other image states distinguish write
failure and the size limit. Capture-pipeline replacements are separate from
diagnostic image skips. Metadata and stop status are finalized on manual stop,
timeout, preview stop, capture failure and normal application shutdown.

Limits are 15 seconds, 4,096 observations and 1 GiB compressed images plus at most
one final image. The initial manifest is explicitly incomplete; the final report
records finalization, errors and the stop reason. Disk failures are surfaced in the
page. A process crash or power failure can leave the initial incomplete manifest.
No recording is started on page load, and older recordings are not overwritten.

These are observations, not training labels or gameplay acceptance. Controller
readings are sampled alongside processed video frames, not every output report.
Local receipt timestamps do not measure Xbox rendering or applied input time.
Recording itself adds work, so compare cadence with unrecorded operation before
attributing a stall to Remote Play or recommending capture hardware.

## Verification

```powershell
dotnet run --project src/AccessRelayStudio/WindowsVerification/WindowsVerification.csproj -c Release -- --diagnostic-recording artifacts/DiagnosticRecordingEvidence
node tools/vision/verify-diagnostic-review.cjs
```
