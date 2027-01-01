# Real-time engine migration inventory

[Plan](../../.agents/plans/in-progress/rust-cpu-and-gc-optimization-checklist.md) · [Baseline and replay](rust-replay.md) · [Regression guide](rust-verification.md) · [Publishing the two builds](experimental.md) · [Live provider contract](../extensions/live-vision-v3.md)

This is an implementation map for the two `feature/rust-realtime-engine` branches. A source change alone cannot establish behavior, CPU savings or a safe production cutover. Measurements and execution are deferred. Stable stays on the enrolled installation. The Experimental publisher keeps one replaceable App and persistent Data in its own checkout.

## Reference path and replacement ownership

| Work | Current reference | Experimental source and remaining checks |
| --- | --- | --- |
| Transport and video | GStreamerPeer, GStreamerNative, GStreamerMessages, GStreamerRecovery and GStreamerRecording manage the pipeline, samples, bus, data channel and recording. RustMediaPeer bridges the native session. | Rust session owns the transport thread, channel writer, packet delivery and wakeups. The video worker owns decoder scheduling, backlog recovery and presentation. The compressed export worker has separate byte, item and age limits. Exercise both decoders, stalls, voice renegotiation and reconnects. |
| Textures and frame observation | XboxRemoteConnection starts an observation worker plus telemetry. The peer exposes CPU or D3D frames and subscriber callbacks. D3D12ClassifiedSurface reads back analysis regions. | The presenter publishes independent NV12 resources protected by GPU fences and reader tickets. A pull retains its lease until the consumer finishes. Keep direct observation separate from presentation. Verify slow readers, resize, device removal and GPU fallback. |
| Timing | XboxFrameClock, GStreamerTiming, XboxStreamTelemetryReader, StreamDelayTracker and StreamTelemetryWindow correlate the stream with controller activity. | Native clock, stream and video modules retain packet, decoder and presentation timestamps. Compare missing, delayed and zero samples on the same QPC timeline. |
| Physical devices | StudioRuntime.Poll acquires the managed runtime lock. EliteInputMonitor and CoPilotInputMonitor merge readers and process managed window input. | Native device workers monitor container identity, exclude virtual inputs and combine GameInput, HID, SDL, driver and configured key events. Exercise mixed controllers, sleep, brief taps and hot-plug. |
| Output | ControllerOutputRouter, ControllerOutputArbiter, ReleaseScheduler and XboxStreamControllerOutput own routing and timing. | Native control modules implement pad composition, deterministic schedules and ordered Remote Play delivery under a revocable writer lease. Compare controller-only replay before enabling live replacement. |
| Live providers | InstalledGamePlugins discovers managed integrations. NativeVisionPlugin and NativeVisionRuntime validate signed native packs and own the reference sessions. | The versioned interface borrows bounded regions and typed slices. Marketplace owns prediction, tracking, scene, search, planning and gap decisions. The verified configuration creates an isolated native provider. Compare both interfaces before retiring reference calls. |
| Cost attribution | A process-wide pause total or a busy system alone cannot locate a bottleneck. | The A/B counters separate system and process work. Opt-in NativeCallWindow counters account for reference call and payload costs. Include helper processes, native memory, queue drops and idle windows in paired runs. |

## Installed plugins

`Core/InstalledGamePlugins.cs` scans and activates checked packs, caches factories by manifest hash, validates identity, links declared prerequisites and binds history. It separates game adapters from audio sources, workspace pages and AI providers. These non-game factories are independent of the vision worker. `PoseGames`, `ObjectConsumers`, `ObjectManifests` and `FeedbackModels` supply configuration. An installed pack alone does not grant access to live control.

| Capability | Stable or configuration entry | Experimental owner |
| --- | --- | --- |
| Prediction, acquisition, gaps and region tracking | `NativePredictor` and `NativeTracker` in `Core/NativeVisionSessions.cs` invoke JSON operations on the checked root. | `RustEngineVision.cs` selects the mode. `vision/provider.rs` checks the [live vision table](../extensions/live-vision-v3.md) and lends observations to the Marketplace Auto Green worker. The direct model uses its own checked temporal network. |
| Scene, poses and objects | `NativeScene`, shared pose hashes, title detector declarations and per-add-on preferences | `RustEngineModels.cs` and `RustEngineSelection.cs` stage models. `vision/model` owns scene results, pose workers and the title detector. Requests retain their own evidence windows. |
| Environment, grade and timing | `NativeEnvironment`, `NativeFeedback` and the installed profile | Native OCR and the live provider report environment changes and grading decisions. The controller checks ownership before applying a correction. The desktop consumer persists a validated result. |
| Movement, signals, actions and offline Autopilot | `ControllerAdapters`, `PrerequisitesFor`, movement settings, action declarations and `INativePolicySession` | `OpenPolicy` selects only the active instance and checked runtime image. `RustEngineMotion.cs` binds the [motion table](../extensions/native-policies.md). The worker proposes actions and the controller enforces ownership, eligibility and manual overrides. |
| Guides and overlays | Installed guide definitions and UI preferences | `RustEngineGuides.cs`, `vision/guides.rs` and `vision/overlay.rs` produce [display geometry](rust-guides.md). Display consumers have no live output authority. |
| History and progress | `IHistoryPlugin`, `PluginHistoryChannel` and the initiating profile | `journal.rs`, `RustEngineHistory.cs` and the desktop readers deliver bounded results outside frame processing. A stale binding cannot update an unrelated profile. |

The rollout unit consists of Studio and six matching Marketplace packages. Studio and Marketplace both enforce the manifest's 16 MiB limit on each runtime DLL, including each native companion. Model sizes have separate limits. Auto Green supplies live vision 3.3. Deadeye, Legwork, Dribble Moves, Lockdown Defender and Autopilot supply the five motion companions at `0x00010003`. Validate the installed identity, asset digest, layout, declared roles and settings before granting the requested capability. Missing required packages or unsupported contracts must leave the affected operation unavailable. Rebuild and verify the paired packages in the Experimental catalog before attempting offline replay. Leave the managed reference entry points in place until the comparison is complete.

### Experimental package versions

The migration branches reserve the following source versions for the first isolated rehearsal. They have not been built, cataloged, signed or installed. Keep the published packages unchanged. The manifest contract describes the Studio entry point. The accompanying native tables have independent versions.

| Package | Source version | Manifest contract |
| --- | --- | ---: |
| `nba2k27-auto-green` | `3.1.2-experimental.1` | 38 |
| `nba2k27-autopilot` | `0.3.31-experimental.1` | 40 |
| `nba2k27-dribble-moves` | `2.1.2-experimental.1` | 36 |
| `nba2k27-lockdown-defender` | `0.3.13-experimental.1` | 36 |
| `gta-vi-deadeye` | `0.1.3-experimental.1` | 32 |
| `gta-vi-legwork` | `0.1.3-experimental.1` | 32 |

`AccessRelayNativeV2` requires contract 38 at both validation and load time. Contract 40 adds profile persistence to the managed Autopilot entry point. The other four managed factories keep their existing interface contracts. Verify the native companion and its table separately for every selected capability.

## Rollout

Keep the recorded baseline pair available. Run offline parity with live destinations disabled first. Use an independently configured Experimental profile for hardware exercises. Require a current provider, proven controller exclusivity, neutralization on stop or failure, matching output order and documented performance results before changing Stable. Preserve the reference path until those checks are complete. Treat a disabled feature or a missing model as missing coverage.

## Additional implementation maps

- [Media and graphics ownership](rust-media-ownership.md) covers both reference backends, transport, decoder, presentation and GPU resource lifetimes.
- [Game recording](rust-game-recording.md) covers capture, timestamps, segment recovery and logs.
- [Controller parity](rust-control-parity.md) and [Lua parity](rust-lua-parity.md) describe the device-free comparison cases.
- [Verification sources](rust-verification.md) map the desktop command fixture, replay cases, model comparisons and remaining hardware checks.
- [Audio](rust-audio.md), [speech](rust-speech.md) and [captions](rust-captions.md) identify device, model and queue ownership separately.

## Controller ownership

`RustEngineSession` opens the versioned engine interface on a worker. Each configuration belongs to one generation. Replace it by closing the old session and creating a new one. A device selection names its hardware and physical Windows container. An active USB/IP reservation excludes the managed local host. Remote Play hands the single writer to the native owner for the active route. A running managed player, input registration or output lease must be detached by its owner first. Observation mode has no destination or haptic output. No normal startup path automatically grants live ownership.

The device worker delivers bounded samples to a single arbiter. Input loss, route changes, stale observations, changes of controller identity and disarm cancel outstanding work. A disarm bypasses the command queue. The deadline owner uses a waitable timer, checks freshness on wake and shares the same report sender as the input poll. The USB/IP supervisor reaps its own child before retry. The control worker stops independently of the UI. Studio restores the recorded HidHide changes on failure and after teardown.

The desktop identifies the selected channel separately from the current controller owner. Experimental reports a Rust owner after a snapshot with the current generation and nonzero sequence. The [offline trace reader](rust-replay.md) can join process-specific collection pauses to controller polls, commands, frame processing and the short Xbox comparison. The ABI 9 pair checks the 56-byte controller step, 136-byte frame sample and 176-byte detector report layouts. The live vision and motion plugin interfaces have independent versions.

The controller viewer reads snapshots. Events carry a monotonically increasing sequence, timestamp and owner. Switch events include their navigation generation and an independent sequence. Consumers must reset on changed generation, detect gaps and ignore already-seen events. Counters distinguish a full queue from a missed snapshot, late release, rejected prediction or failed output. An accepted queue submission measures host acceptance only. It does not measure console receipt.

## Capture and provider ownership

The source is either the active native video session or a selected window and its process ID. The direct path uses a dedicated D3D12 queue, an NV12 shader and a bounded pool of frame copies. A stalled fence retains its slot until it is safe to reuse. External capture owns its free-threaded Windows Graphics Capture pool and D3D11 context. Changes to the source, size or backend invalidate prior evidence. Minimize, closure, stale frames and missing data revoke readiness. The controller checks expiration independently while analysis is busy.

The analysis worker receives only the most recent immutable frame. The native provider is configured once under the verified profile lock. Every result keeps the input owner, token, capture time and sequence from submission. Late results cannot refresh the deadline. GPU preprocessing requests require their selected path before arming. Exercise device loss, a missing provider and capture interruption before live evaluation.

## Model execution

Studio resolves the existing per-add-on pose and detector choices. It opens the selected ONNX files read-only, checks the manifest hash and keeps the file locked while the engine loads it. The engine uses the packaged 1.31.1 runtime and validates tensor types, shapes and temporal output ranges. Automatic pose selection treats the primary and movement roles separately. Eight consecutive overruns or an inference failure can select the next verified fallback. A user-pinned model keeps its selection. Release models require their selected execution provider. Acquisition may use the same mixed CUDA operators as the reference path. An object detector may switch to CPU only with full-precision weights and a qualifying CPU measurement.

Live model workers share immutable input frames. A pose sample is consumed once for its original trigger, within the request window. The scene reader has its own history. Detector results distinguish an observed empty frame from no evidence. A single detector serves matching title subscribers with separate policies. Thumbnail admission runs separately from inference. The sampler retains eight preceding inputs in a bounded pool while a busy inference worker can replace its waiting job. Deferred pose analysis alone does not request a full window readback. A newly enabled CPU consumer waits for a frame with pixels. A new capture, change of owner or gap invalidates all pending samples. Stop requests cooperative cancellation before draining worker threads.

The detector settings request reads counters and three 512-sample timing windows on demand. Each detector load gets an identity. A stale response cannot supply another model's timings. The panel separates lost thumbnails and lost inference requests, late reads, stale work and missing history. Unavailable counters stay distinct from observed zero. Frame processing never waits for a percentile calculation.

The model-mode snapshot bits identify the predictor (0), region tracker (1), temporal model (2), primary and movement pose (3 and 4), objects (5), OCR (6), hand landmarks (7) and CUDA selection for primary, movement, temporal, objects and OCR (8 through 12). Bit 13 indicates the D3D11/CUDA input binding. Bits 14–16 indicate an installed policy, a pilot and a signal provider respectively. Bits 17–19 and 20–22 encode the primary and movement pose model ranks after fallback. Zero retains the staged model ID. Worker failures include pose (bit 0), objects (1), scene (2) and hand landmarks (3). Counts and durations are cumulative. Replays must include model hashes, configured modes and actual mode bits.

The D3D11/CUDA option is reserved for fixed-region window capture on the adapter matching CUDA device 0. The sampler uses the reference RGB shader, compares the selected pixels against the last admitted sample, and reads back the four status words. The model tensor stays at a stable CUDA address. Additional CPU consumers can request window pixels separately. If the provider, registration, shader, source or crop is incompatible, the run must be stopped and reconfigured. The direct video decoder uses a separate D3D12 path.

## Script execution and grading

The Rust control owner applies manual settings and suppresses reserved trigger inputs before script composition. Bound programs run in a separate single-consumer worker. During ordinary play idle samples bypass it. A physical shot preempts a pending script. The next request discards obsolete responses. The result queue has space for both waiting requests, the current evaluation and the next tick. A timed-out reply revokes output. The recording limit is 15 seconds while each scripted wait is limited to 10 seconds. The Lua 5.4 worker exposes selected math, iteration and bit operations, Studio input, output, tuning, state and action functions, yielding waits and sparse recordings. Each program has an 8 MiB VM budget, a 4,000-instruction resume limit, 64 numeric state keys and a 60 second run limit. Lua work and incremental GC have separate counters. The device-free rehearsal entry compares against the existing LuaSimulation case inputs. The instruction sets differ between Lua and MoonSharp, so boundary cases require replay.

The native output owner samples variation once per attempt, with a separate seed for repeatable offline traces. Saved physical templates retain their first crossing. The live policy worker reads confirmed headers and environment changes outside prediction. Queue decisions carry their epoch and token. The controller owns corrections and applies accepted changes between attempts. Studio drains the bounded history queue and writes the verified profile, notification and history entry. Actual controller, OCR and saved-profile parity remain unmeasured.

## Recording

Game and diagnostic recordings have separate consent, ownership and stop commands. Each start creates a unique directory on the selected non-system drive. A stale ticket cannot close a replacement. The host adds the embedded review page and reads bounded status snapshots. Native workers own image compression, H.264 extraction, optional hardware window encoding, MP4 finalization, per-frame decisions, controller logs and versioned manifests. The full-game window reader is independent of the vision reader. Only vision invalidation can revoke controller readiness.

The game recorder consumes ordered access units, requests a fresh keyframe on loss and begins new segments after recovery or changes in codec headers. The window reader uses the system compositor clock when available. Controller changes record host acceptance and the poll or deadline timestamp. Shot review matches exact source timestamps, keeps preceding reference pictures and counts a source frame once across overlapping cuts. Prediction queue admission and arbiter acceptance are distinct.

A recorded press can request a wide scene sample during player-model idle time. The sweep retains the active recording ticket. It cannot displace a pending shot sample or append its result to a replacement recording. The heading reader derives its edge pattern from the aligned OCR crop and checks the corresponding full-frame region. A missing pixel buffer cannot confirm a heading disappearance.

The recorder reserves at most 96 MiB per incoming queue, two pending image leases and 1,024 events. Shot pre-roll uses a separate 64 MiB, nine-second, 600-packet ring and three waiting cuts. A frame diagnostic stops at 1 GiB of compressed images or a lower requested budget, 36,000 observations or 64 MiB of report entries. It keeps 5 GiB free, subject to independent concurrent writers. The manifest reports skips and incomplete recordings. Disk pressure, stalled shutdown, encoder compatibility, clock alignment, device loss and replay fidelity still require execution.

## Manual practice

Manual input, training and physical stroke recording require a grant from the controller owner. Pending Lua work is cancelled before the grant. The grant excludes automated output, stale evidence and controller changes. The rehearsal input filter uses the selected channel mask, a 120 ms neutral tail, 15 seconds and 4,096 frames. The stroke worker normalizes 24 samples, rejects incomplete sweeps and optionally requests a grade for that specific stroke. A late result cannot approve a replacement attempt.

Training uses the reviewed add-on geometry and existing session, controller trace and label file conventions. The native tap observes raw input, requested output, host availability and handoff acceptance. It retains separate poll and deadline timestamps, a 10,000-sample trace and a 10-second take. Each stream is cropped from the same frame. Changed geometry, lost required tracking evidence or a missing controller trace marks the take incomplete. Output files still require comparison against the existing preparation and review tools.

## Movement and offline policy

See [native policies](../extensions/native-policies.md) for the version and lifetime rules. Marketplace supplies the game-specific companion and the action declarations. Native policy workers receive an immutable pose and picture, optional fresh objects and crop-relative OCR. They can propose a stick position, a tap, a verified action ID or a trigger. The controller retains the exclusive output route. Input, a changed owner, missing eligibility, expired evidence, an incompatible companion or a worker fault can revoke the run. Only the initiating installed session can decode its background events. Progress and landing statistics stay associated with the initiating profile and configuration revision.

Source resets, changed policy owners and teardown revoke stale pose signals. Cancelling movement preparation restores the previous preview when it remains current. A rejected model change blocks arming until a valid configuration is applied.

Original settings, reference behavior and hardware safety still require offline comparison. Repackage all affected companions against the same SDK in an isolated Experimental catalog when builds resume. Existing release hashes refer to the previous implementations. Do not replace the enrolled packages or publish the Experimental catalog as a Stable update.
