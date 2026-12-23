# Gameplay diagnostic recordings

Start a preview and choose **Record diagnostics**. Recording keeps the current
assistance state. Use **Stop diagnostic recording** to finish. Training clips and
diagnostics cannot run together. An installed add-on interprets its own feedback.

Diagnostics save a short clip of each shot. An add-on can also save the [whole game](game-recordings.md)
at the same time.

**Open diagnostic folder** opens the saved evidence under
`Diagnostics/VisionRecordings/diagnostic-*` in the application installation, or in the
folder chosen in **Settings**, **Diagnostics**.
Open `review.html`, then select the recording folder. The offline viewer shows
the fill graph, region outline, forecast and output decisions, controller axes
and frame timing.

## Local stream timing

Direct streaming reports local Stopwatch ticks in
`capturePipeline.frameTiming` when a decoded frame can be matched. The
four timestamps follow the frame marker entering and exiting the jitter
buffer, decoder input and decoder output. An unmatched stage stays empty.
The video timestamp used by the predictor remains decoder output.

`streamTelemetry.direct.path` summarizes each sampling interval. The median
marker-to-decode duration already includes buffer residence, work before
decode and decoding. Input drain measures the local channel returning to
an empty queue. It cannot show when a console processed the input.

For actions opting into adaptation, three stable intervals establish a
reference. Three intervals agreeing on a change of at least 1 ms allow a
step of up to 1 ms per component per sample, with a combined limit of
8 ms either way. Decoder-only measurements provide a fallback when marker
matching is unavailable. The reference accounts for the existing decoder
saving. Missing data expires after three seconds. The adjustment is fixed
at the press, applies to live forecasts and never modifies a saved delay.
The diagnostics report the controller forecast and the adjustments used on
each attempt. A plugin can request a session-only change with runtime
contract 13. Saving requires a separate accepted request.

## Optional pose samples and stroke anchors

Runtime contract 14 lets a live predictor request a cropped pose sample
with a deadline. Studio verifies the installed pose model and runs inference
on a separate worker. It holds at most one thumbnail and never queues a
second frame. A missing model or stale result leaves frame analysis running.
Cancelling a request terminates outstanding inference. Results belong to
one source, capture size, session and press. Raw keypoints are excluded
from the diagnostic input context. A plugin can attach derived measurements
to its own feedback entry without starting a video recording.

Stick output schedules the configured travel anchor even between 2 ms
motion reports. The deadline worker can wake up to 0.8 ms before the anchor
and recheck the monotonic clock without holding the runtime lock. A changed
deadline interrupts that wait. The receipt records the actual local handoff
separately from the scheduled time. It cannot measure console receipt.

## Triggered video (version 2)

For a configured live predictor, each physical press saves a separate silent
H.264 MP4 and JSON report. The configured input can be a button, stick direction
or paddle. Recording listens before action qualification, so a brief press,
missing detection or cancelled action still generates a report. Holding a
control generates one recording until it is released and pressed again.

The recorder keeps up to 300 ms of preceding video in memory. After the press
it retains footage through the recognized feedback frame plus 500 ms. With no
recognized feedback it stops the cut four seconds after the press. The next
press can begin a new clip during the preceding clip's feedback window. They
share encoded frames in memory and each file plays independently. Stopping
recording early finishes the available portions. Idle gameplay stays off disk.

`diagnostic.json` indexes the clips, recording context and totals. Choose a
shot in the viewer or open `shot-00001.mp4` directly. Its matching JSON records
the press, actual output receipt when available, feedback and detector decisions.
For every frame with `imageStatus=encoded`, subtract `videoStartTicks` from
`captureTicks` and divide by `stopwatchFrequency` to locate it in the MP4.
Skips leave gaps in the timestamps and keep the detector data. Totals count
shared source frames once. A report can exist without video if no usable
frames arrived.

The video comes from the analyzed gameplay feed at its original dimensions.
H.264 compression can change colors and fine edges. Use the recorded signal
values for the original detector measurements. Studio warms up its encoder
before accepting presses and falls back to software encoding if hardware
initialization fails. Disk and encoder work run on separate background workers.

## Preview and model diagnostics (version 1)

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

## Recording lifetime

Interactive diagnostics run until stopped, capture ends or storage runs low.
Studio reserves 512 MiB of free disk space. The final report records the stop
reason and errors. A crash can leave an incomplete manifest. Each completed
video clip updates the index before the session ends.

Each shot clip stores up to 500 ms of composed left-stick and trigger polls in
`trigger.movementHistory` once per press. The last sample matches the press
timestamp. Use `stopwatchFrequency` to convert tick differences to seconds.
Older recordings and presses without eligible input can lack this list.

A frame entry can include `scene` when the plugin follows people. It lists each
person's ID, role, bounds, distance from the player and closing speed, plus the
plugin's own assessment. Each scene appears once, on the first frame after its
analysis finished, and `captureTicks` names the frame it describes. Shot timing
does not use it.
Frame-level controller readings remain tied to processed video frames.
Treat these readings as observations. They cannot verify gameplay results or supply training labels.
Local receipt timestamps do not measure Xbox rendering or applied input time.
Recording itself adds work, so compare cadence with unrecorded operation before
attributing a stall to Remote Play or recommending capture hardware.

## Verification

```powershell
dotnet run --project src/AccessRelayStudio/WindowsVerification/WindowsVerification.csproj -c Release -- --diagnostic-recording artifacts/DiagnosticRecordingEvidence
dotnet run --project src/AccessRelayStudio/WindowsVerification/WindowsVerification.csproj -c Release -- --diagnostic-clips artifacts/DiagnosticClips
node tools/vision/verify-diagnostic-review.cjs artifacts/DiagnosticRecordingEvidence artifacts/DiagnosticClips
```
