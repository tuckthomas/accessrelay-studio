# End-to-end Rust real-time engine checklist

**Status** - **37 of 79 items checked (47%)** on the paired migration branches. The remaining 42 items need execution, measured evidence or production approval. [Regression guide](../../../docs/development/rust-verification.md). [Implementation inventory](../../../docs/development/rust-engine-progress.md) and [frozen replay protocol](../../../docs/development/rust-replay.md). Live measurement, builds, test execution and production cutover are deferred during active use.

**Architecture decision** - Rust owns the entire real-time path from media reception and physical input through presentation, vision, audio processing, output arbitration, deadline scheduling and controller transmission. C# manages the Studio UI, configuration, accounts and session lifecycle through asynchronous commands and telemetry. No frame, audio block, input sample or controller deadline may require managed execution.

**Goal** - Reduce CPU saturation and isolate real-time processing from .NET garbage collection (GC) pauses while preserving stream cadence, vision accuracy, controller timing and audio quality. Profiling guides migration order and implementation choices within the Rust engine.

**Scope** - The engine owns work that must run on a frame, packet, audio, input or deadline schedule. It can use native libraries, device drivers and GPU runtimes directly. Studio retains setup, editor and display logic, authentication, profile storage, history queries, model installation, offline training, MCP and export. These services exchange commands, immutable snapshots or completed data with the engine.

Source paths below are relative to `src/AccessRelayStudio` unless stated otherwise. The Engine and Runtime project files link source from this directory. Live dependencies also exist in `Desktop` and in the repository's `tools/desktop` helper processes.

## Ownership and implementation status

The working copies are under `M:\Elite_Script_Padforge_Instructions\RustEngine`. Use the paired migration branches. Stable runs from the existing enrolled installation. Experimental has its own application and data directories. No production cutover or live measurement is authorized while the active session is in use.

A checked source task means its implementation is present. This does not establish runtime parity. Tasks that combine implementation with measurement, integration or execution stay open until all parts finish. See the [inventory](../../../docs/development/rust-engine-progress.md) for file locations and remaining checks.

| Phase | Owner | Current state |
| --- | --- | --- |
| 0 | Codex | Paired branches pushed. Recheck the recorded baselines at measurement time. |
| 1 | Codex, Claude for GC-1 only | Replay selected. GC-1 reviewed and integrated with frame, controller and Xbox timestamps. Collection deferred. |
| 2 | Codex | Experimental owns media, input, script execution and output. Device, recovery and controller replay evidence is open. |
| 3 | Codex | Both checkouts use live vision 3.3 and motion `0x00010003`. Companion package rebuilds and comparisons are pending. |
| 4–5 | Codex | Capture, model workers, feedback, recording controls, diagnostics and preview are connected. Model fallback and shared detector routing are in source. Accuracy and profiling need measurement. |
| 6 | Codex audio, speech and caption agents | [Audio](../../../docs/development/rust-audio.md), [speech](../../../docs/development/rust-speech.md) and [caption](../../../docs/development/rust-captions.md) sources integrated. No live checks yet. |
| 7 | Codex | [Publisher](../../../docs/development/experimental.md), startup guards, history, preview and [regression fixtures](../../../docs/development/rust-verification.md) prepared. Installation and command execution remain open. |
| 8 | Codex | All builds, test runs and benchmark measurements deferred. |

### Claude assignment GC-1 · Source received and reviewed · Extra reasoning

GC-1 is complete for this pass. Codex integrated the helper into `stream_ab.py --correlate`. One invocation now compares the earlier and later restart markers and excludes incomplete coverage before correlation. See [trace fields](../../../docs/development/rust-replay.md#offline-gc-correlation). No additional Claude work is assigned. Test execution and replay evidence remain open.

**Scope** One offline helper for the Phase 1 GC correlation task, used again in Phase 8. Work in the Studio migration checkout on `feature/rust-realtime-engine`. Codex owns all other work, including trace capture, benchmark integration and review. Keep this to one implementation pass. Stop after handing back the diff and any open questions.

**Write only** `tools/desktop/Benchmarks/gc_overlap.py` and `tools/desktop/Benchmarks/test_gc_overlap.py`. Use the Python standard library. Read `docs/development/rust-replay.md` and `tools/desktop/Benchmarks/stream_ab.py` for context. No builds, test execution, installs, Git operations, benchmark runs, live capture, private recordings or changes to Studio, Marketplace, the checklist or existing benchmark files.

**Deliverable** Implement `correlate(intervals, pauses, frequency)` for one process and one QPC timeline. Each interval is a dictionary with integer `start` and `end` ticks and a `stage` string. Pauses are pairs of integer ticks, or `None` for an unavailable trace. Return the interval dictionaries in original order with `duration_ms` and `gc_overlap_ms` appended. Use half-open ranges. Merge overlapping or duplicate pauses once, handle unsorted inputs, reject reversed intervals and nonpositive frequencies, and avoid a full scan of all pauses per interval. Missing trace data yields `None`, an observed empty trace yields zero. Report overlap without inferring causation.

**Acceptance** Supply unexecuted `unittest` cases for edge contact, containment, partial overlap, duplicates, a pause spanning adjacent stages, large tick values, missing versus empty data, and invalid input. Codex owns integration. Verification waits for authorization.

## 0. Set up matching migration branches

- [x] Verify that `AccessRelayStudio-Source` and `AccessRelayMarketplace-Source` both have clean working trees. Preserve any pending work before switching branches.
- [x] In each repository, fetch from `origin` and fast-forward `main` to `origin/main`. Resolve any divergence before branching.
- [x] Record each repository's full `main` commit SHA alongside the Phase 1 measurements. Use this pair as the baseline for benchmarking and rollback.
- [x] Create `feature/rust-realtime-engine` in each repository from its recorded commit. Push both branches and verify that each tracks its own `origin/feature/rust-realtime-engine`.
- [ ] Verify both checkouts still match the recorded commits before measuring the baseline. Keep both baseline revisions available while developing Experimental. Require completed Phase 1 measurements before enabling production cutover.

Keep migration work on these branches. Continue regular fixes and beta releases on `main` and periodically merge each repository's `main` into its migration branch.

## 1. Establish a reproducible baseline

The reported symptom is stream lag at 99% system CPU usage with 16-21 GB of 32 GB RAM in use. Studio's share of that CPU load remains unknown. At 60 FPS, the interval between frames is 16.67 ms.

Previous shot recordings contain the following process-wide GC pause totals per approximately one-second telemetry window. Each distinct capture timestamp counts once, even when multiple frames contain the same telemetry.

| Studio build | Recording | Windows | Median pause total | Maximum pause total |
| --- | --- | ---: | ---: | ---: |
| beta.83 | `diagnostic-20261231-002015-d5e48108` | 108 | 16.13 ms | 166.60 ms |
| beta.84 | `diagnostic-20261231-040728-c6108f10` | 15 | 2.28 ms | 8.65 ms |
| beta.85 | `diagnostic-20261231-051727-7711a102` | 38 | 0.00 ms | 7.66 ms |

These samples cover different builds and gameplay modes. They cannot establish the effect of a code change. Beta.85 also had slow presentation intervals in windows with zero recorded GC pause time.

- [ ] **Evidence pending** Choose a fixed 1440p60 replay with representative quiet periods, active predictions, pose analysis and diagnostic capture. Preserve input events and timestamps. Record the build, plugin versions, hardware, model settings and execution providers.
- [ ] Establish separate runs with diagnostics off and on. Hold the replay, enabled features, warm-up period and measurement duration constant between baseline and candidate runs.
- [ ] Capture system CPU and Studio process CPU separately using `SystemPerformanceMonitor.cs`. Measure the engine, WebView and voice, speaker and narration helpers separately to catch work shifted between processes. Profile CPU time by thread and call stack across capture, decoding, presentation, vision, inference, controller output, audio, UI and recording.
- [ ] Record managed allocation rate in MiB/s, bytes per frame, allocation stacks, Gen 0/1/2 collections, large object heap allocations and individual GC pause durations. Distinguish process-wide totals from capture-thread measurements in `VisionSession.cs` and `VisionPerformance.cs`.
- [ ] **Evidence pending** Claude delivered GC-1. Codex owns measurements. Align GC events with decode, presentation, prediction and controller timestamps. Record p50, p95 and p99 intervals, dropped frames, queue depth and missed deadlines. Investigate stalls without GC separately, including CPU scheduling delays, GPU waits and network gaps.
- [ ] [Paired timing prepared](../../../docs/development/rust-replay.md#paired-xbox-decoder-passes) Reuse `XboxAbBenchmark.cs`, `StreamPressure.cs` and `GStreamerStages.cs` where applicable. Measure profiling overhead and record normal run-to-run variation before setting acceptance thresholds.
- [ ] [Workloads specified](../../../docs/development/rust-verification.md#public-studio-commands) Add test cases for controller-only operation, direct Remote Play, external window capture and simultaneous vision, captions, voice effects and recording. Record which backend actually ran. Measure inactive, steady-state and peak load separately.

## 2. Transfer real-time ownership to Rust

- [x] [Source map](../../../docs/development/rust-media-ownership.md) Trace both the GStreamer and Rust media backends from reception through decode and presentation. Map every managed callback, lock, queue and GPU resource that the engine must take over.
- [x] **Source implemented** Move media scheduling, frame queues, GPU surface lifetimes and presentation into Rust. Keep rendering and controller delivery independent of slow inference, diagnostic writes and UI updates.
- [x] **Source implemented** Move physical and accessible input sampling, prediction submission, output arbitration, release scheduling and controller transmission into Rust. Use `StudioRuntime.SubmitVisionPrediction`, `ControllerOutputArbiter.cs` and `ReleaseScheduler.cs` as behavioral references.
- [x] **Source implemented** Preserve physical input priority, accessibility controls, cancellation, stale-session rejection, release deadlines and disconnect behavior. Ensure exactly one component can issue live output.
- [ ] [Shared timelines prepared](../../../docs/development/rust-control-parity.md) Replay identical controller events through the existing and Rust schedulers with live output disabled. Compare output sequences and deadline errors before transferring control to Rust.
- [x] **Source implemented** Define asynchronous configuration and session commands from Studio. Publish bounded telemetry snapshots that the UI can consume at its own rate. Keep managed locks, synchronous callbacks and acknowledgments out of the real-time loop.

### Media transport, capture and clocks

- [ ] **Production cutover deferred** Make Rust the production media owner. `XboxMediaBackendSelection` in `RemotePlay/RustMediaPeer.cs` currently defaults to GStreamer. Remove the managed default and override dependency at cutover. Route any retained codec or software fallback through Rust.
- [ ] **Evidence pending** Reuse the existing Rust `RemotePlay/MediaEngine` and transport code. Move the observation pump in `XboxRemoteConnection.cs` and the texture, CPU frame, compressed video, caption audio and channel callbacks in `RustMediaPeer.cs` into the engine. Verify each path with subscribers enabled.
- [ ] **Evidence pending** Preserve packet ordering, jitter buffering, loss recovery, keyframe requests, audio synchronization, channel readiness and stall detection. Separate media recovery from Studio's account renewal and session keepalive work. Test reconnects and voice renegotiation without duplicate outputs.
- [x] **Source implemented** Cover both direct decode and external Windows Graphics Capture. Port the live work in `DecodedStreamCapture.cs`, `RemotePlayCapture.cs`, `CaptureD3D11*.cs` and `LatestFrameBuffer.cs`. Handle resize, minimize, source closure, adapter changes and device loss without reusing stale frames.
- [ ] **Evidence pending** Preserve D3D11 and D3D12 texture ownership, fences, CUDA interop, NV12 conversion, CPU readback and software decode. Keep swap-chain attachment and window layout in Studio. Verify that presentation continues when the UI dispatcher is busy.
- [x] **Source implemented** Move frame correlation, timing windows and delay compensation from `XboxFrameClock.cs`, `StreamTelemetry.cs`, `StreamDelayTracker.cs` and `XboxStreamTelemetryReader.cs` into Rust. Map source timestamps to one monotonic clock for audio, frames, input, deadlines and recordings. Distinguish missing samples from zero and reset timing on source changes.

### Controller devices, accessibility and output routes

- [x] **Source implemented** Port `StudioRuntime.Poll` and the live readers under `Input/`. Preserve GameInput, raw HID, SDL, driver and keyboard paddle selection, foreground and background operation, device identity, hot-plug, wireless wake and idle waits. Exclude virtual devices from physical selection.
- [ ] **Evidence pending** Receive raw paddle and switch events independently of the managed window message pump. Preserve brief taps between polls, editor suppression, held versus pressed edges and Co-Pilot ownership of buttons, triggers and axes. Test device changes during a hold.
- [x] **Source implemented** Reproduce the ordering of deadzones, smoothing, sticky buttons, reserved triggers, voice actions and manual overrides. Move switch navigation, player-menu input capture and neutral-state gating to Rust. Keep focus rendering in the UI and preserve the generation and sequence rules used by `switch-scanner.ts`.
- [ ] **Evidence pending** Transfer active route selection, retry timing and neutralization from `ControllerOutputRouter.cs` and desktop timers. Cover local USB/IP output through the existing Rust virtual Xbox host and ordered Remote Play reports through `XboxStreamControllerOutput.cs`. Verify report layout, sample timestamps, backpressure and exactly one active destination.
- [ ] **Evidence pending** Preserve controller isolation across route changes and crashes. Coordinate HidHide setup and restoration with Studio outside the polling loop. Verify disconnect, stop and shutdown release held controls and detach readers before device handles are freed.
- [x] **Source implemented** Port lock, release and profile feedback dispatch from `AccessibilityFeedback.cs` and `WindowsFeedbackOutput.cs`. Bound cue queues, cancel stale audio and vibration on device or profile changes and keep driver calls off the deadline thread.

### Script execution, movement and controller policies

- [ ] **Evidence pending** Move `MacroEngine.Tick` and live `LuaControllerScript.cs` execution off MoonSharp in the managed poll loop. Host Lua from Rust and preserve the restricted API, instruction budget, waits, cancellation, tuning, script state and reset rules, replay, sound and plugin actions. Measure script VM pauses separately from .NET GC.
- [ ] [Replay cases prepared](../../../docs/development/rust-lua-parity.md) Verify saved scripts, built-in sequences, moved add-on actions, pose signals, practice inputs and calibration trials against the same timestamped inputs. Keep the editor and MCP offline rehearsal synchronized with live semantics by running shared cases against `src/AccessRelayStudio.Application/LuaSimulation.cs` and the native runtime.
- [x] **Source implemented** Move live `VisionMovement`, `VisionAutopilot`, `AutopilotActions` and goal selection into Rust. Preserve per-axis manual priority, hold ownership, offline-only restrictions, stop on manual input, stale evidence rejection and cancellation when a script starts. Discard delayed worker results after ownership changes.
- [ ] **Evidence pending** Replace the shared managed lock and timer dependency in polling and scheduled releases. Preserve high-resolution wakes, late-wake freshness checks, cancellation and the single report writer for polling and deadline events. Verify the wireless sleep exception only under its existing Remote Play conditions.

## 3. Move vision plugin calls into the Rust engine

Stable shares pixels and classification masks with Rust, with C# serializing observation requests and reading JSON results. Experimental uses typed Rust calls for prediction, scene analysis and tracking. Retain the Stable path through parity review.

- [ ] **Evidence pending** Measure call frequency, payload sizes, allocations and CPU time in `NativeVisionSessions.cs`, `NativeVisionRuntime.cs` and the Marketplace plugin's `native/src/abi.rs` to establish the cost of the existing path.
- [x] **Source implemented** Replace the per-frame C# round trip with typed Rust calls inside the engine. Use a versioned native interface where separately loaded plugins require one. Reserve JSON for configuration, persistence and infrequent operations.
- [x] **Source implemented** Define buffer ownership, lifetimes, capacities and error handling for pixels, masks, pose samples, movement history, tracked objects and prediction results. Specify field widths, layout and optional values across the plugin boundary.
- [x] **Source implemented** Reuse per-session storage and shared frame buffers. Prevent borrowed pointers from surviving a call. Keep allocation and deallocation on the same side of the interface.
- [ ] **Evidence pending** Preserve sequence and timestamp checks, finite-number validation, prediction deadlines, cancellation and session isolation. Test malformed lengths, missing fields, oversized responses and incompatible plugin versions.
- [ ] Verify prediction, scene and tracking results against the existing implementation on identical recorded inputs. Remove the managed per-frame dispatch and JSON paths after parity checks pass.
- [x] **Source implemented** Keep the shared engine contract game-neutral in Studio. Keep game-specific Rust implementations and their tests in the Marketplace repository.
- [x] [Plugin inventory](../../../docs/development/rust-engine-progress.md#installed-plugins) Inventory active managed and native plugin entry points in `InstalledGamePlugins.cs`. Cover region tracking, environment monitoring, pose signals, guides, movement, actions, feedback and history events. Coordinate the native contract and package rollout before removing managed live dispatch. Reject an incompatible live plugin before arming output.

## 4. Migrate vision processing and diagnostic capture

- [x] **Source implemented** Port both predictor and direct model modes from `VisionSession.cs`. Include acquisition, calibration crops, temporal RGB history, region tracking and CPU or CUDA inference in `VisionModel.cs`. Reset history on capture gaps and generation changes. Preserve readiness and arming checks.
- [x] **Source implemented** Port the live model preparation and result handling in `VisionAnalysisModels.cs` to Rust. Reuse scratch storage for keypoints, detections, sorting and duplicate filtering.
- [x] **Source implemented** Replace per-inference task creation and filtering in `VisionPoseWorker.cs` with persistent Rust workers. Preserve cancellation, pose selection and frame freshness.
- [x] **Source implemented** Move the live work in `VisionObjectWorker.cs` and `VisionObjectModel.cs` into Rust. Reuse frame storage, scene fingerprints and model output buffers. Protect snapshots held by concurrent readers.
- [x] **Source implemented** Preserve primary and movement model selection, per-add-on overrides, shared object inference and result freshness. Distinguish a valid empty detection from missing or late evidence. Keep optional overlay and object jobs from delaying active predictions.
- [x] **Source implemented** Move feedback heading detection, OCR scheduling and live environment monitoring into Rust. Preserve the priority of time-sensitive decisions and feedback over background HUD reads. Port the validation and timing updates in `DesktopVisionService.cs` (`HandleOcrFeedback`) without making decisions depend on UI dispatch or profile writes.
- [x] **Source implemented** Validate feedback against the current session, action, profile and receipt. Preserve independent timing and tempo limits, review behavior and pending updates for the next attempt. Prevent stale or paused sessions from changing live settings.

### Recording and synchronized evidence

- [x] **Source implemented** Move frame metadata capture and clip buffering from `VisionDiagnosticRecorder.cs` and `ShotClipRecording.cs` into bounded native queues. Hand off completed snapshots for asynchronous export without blocking capture.
- [ ] Confirm that disabling recording removes diagnostic work from the frame loop. Verify saved clips, timestamps and diagnostic fields remain complete under queue pressure.
- [x] **Source implemented** Cover full-game recording separately from shot clips. Transfer the live paths in `GameRecorder.cs`, `WindowGameVideo.cs`, `CompressedShotRing.cs` and `GpuShotPool.cs` to Rust. Preserve keyframe recovery, segment boundaries, capture timestamps and alignment with `frames.csv` and `controller.csv`. Closing the preview must leave whole-game recording running.
- [x] **Source implemented** Move physical input recording, stroke capture, training frame capture, `GameInputLog` and `VisionTrainingTrace` producers into Rust. Preserve raw input before scripts, actual output acceptance and separate poll and deadline timestamps. Keep training interlocks and recording limits intact.
- [ ] **Evidence pending** Bound recording queues by memory and age. Verify slow storage, disk exhaustion, encoder failure and interrupted shutdown produce visible loss or failure information without delaying gameplay. Keep file indexing, dataset preparation and exports outside real-time workers.

## 5. Optimize processing within the Rust engine

- [ ] [Reference corpus prepared](../../../docs/development/rust-verification.md#image-and-detector-comparisons) Benchmark Rust SIMD and GPU paths for pose image resizing, channel conversion and normalization against the C# baseline. Include transfer and synchronization costs.
- [ ] [Fixed workloads prepared](../../../docs/development/rust-verification.md#image-and-detector-comparisons) Benchmark Rust pose and object postprocessing for filtering, sorting, keypoint extraction and duplicate suppression. Check detection ordering, confidence thresholds and coordinates against reference outputs.
- [x] **Source implemented** Share native scene tracking and pose history across workers with explicit ownership and bounded retention.
- [ ] [OCR fixtures prepared](../../../docs/development/rust-verification.md#image-and-detector-comparisons) Move live OCR preprocessing and connected-component analysis into Rust. Compare CPU cost and recognition accuracy with the baseline.
- [ ] Measure native allocations, process memory and CPU alongside managed GC metrics. Use the results to tune buffer sizes, worker counts and CPU or GPU execution.

## 6. Migrate live audio, voice commands and captions

- [ ] **Evidence pending** Move real-time audio routing and voice effects into Rust. Preserve buffer reuse from `VoiceEffectsProcessor.cs` and check audio quality, latency and missed deadlines across representative effects and block sizes.
- [ ] **Evidence pending** Move WASAPI capture, resampling, block pacing, playback, microphone monitoring and voice recording into Rust. Cover `VoiceSignal.cs`, `VirtualMicPipe.cs`, `XboxVoiceRoute.cs` and the existing Rust virtual microphone host. Test device changes, mute, underflow, route changes and recovery without overlapping writers.
- [ ] **Evidence pending** Take ownership of live voice conversion, speech and speaker model queues in Rust. Port the streaming work in `NeuralVoiceWorker.cs`, `CaptionModelPipe.cs` and the live modes of `VoiceHost`, `SpeakerHost` and `NarrationHost` under `tools/desktop`. Keep the existing C++ and trained voice model workers behind native queues. Use bounded, cancellable requests for isolated model workers and test slow, failed and restarted workers.
- [x] **Source implemented** Port voice command capture, acoustic matching, recognition and intent arbitration. Preserve configured phrase restrictions, confidence checks, command expiration, generation checks and manual input priority. A delayed recognition result must never replay after a stall.
- [x] **Source implemented** Move soundboard key and controller polling out of the 20 ms dispatcher timer in `DesktopVoiceSoundboard.cs`. Preserve keyboard, XInput and script triggers, destination selection, speech playback and cue cancellation. Keep UI narration requests asynchronous.
- [x] **Source implemented** Replace the managed PCM copies in `CaptionAudioSession.cs` with bounded native audio buffers. Preserve explicit source selection, voice activity detection, outbound self-speech handling, partial and final transcript ordering and cancellation.
- [ ] **Evidence pending** Move speaker indicator crops, OCR, speaker matching and `CaptionFusion.Accept` out of the desktop dispatcher. Align visual and audio evidence by capture time. Keep raw audio and speaker embeddings out of UI snapshots. Test captions with missing visual evidence, overlapping speech, late results and model changes.

## 7. Separate presentation, persistence and engine lifecycle

- [x] **Source implemented** Produce preview frames, pose geometry, guides and detection outlines in Rust. Publish the latest snapshot for the embedded player, detached preview and external overlays. Avoid full-frame copies for hidden previews. Keep WinUI, WebView, switch focus, the controller viewer and display formatting in Studio.
- [ ] **Evidence pending** Publish bounded engine counters and event streams for diagnostics, the statistics overlay, stream history and `PluginHistoryChannel`. Preserve timestamps, session IDs, loss counters and recording consent. Keep SQLite writes, reports and notifications off frame and input threads. Test slow consumers and a closed UI.
- [x] **Source implemented** Define startup, readiness, configuration changes, disarm, cancellation and teardown across the engine boundary. Reject stale commands after reconnects. On engine or host failure, neutralize output and release devices, threads and GPU resources without requiring a UI acknowledgment.
- [ ] **Evidence pending** Update project boundaries, plugin SDK documentation and packaging checks for the engine and its native dependencies. Verify clean installs and updates include required binaries, notices and model runtime libraries. Exercise missing or mismatched components before output can start.
- [x] [Regression sources](../../../docs/development/rust-verification.md) Use existing controller, Lua, accessibility, movement, caption, voice, recording, GPU and Xbox verification fixtures as regression references. Port checks tied to retired managed classes to the native implementation. Preserve end-to-end coverage through Studio's public commands.

## 8. Validate the end-to-end engine

Follow the [verification guide](../../../docs/development/rust-verification.md) and [paired protocol](../../../docs/development/rust-replay.md#paired-protocol) when authorized. A missing trace, stale detector snapshot, silent decoder or skipped device case is missing evidence. Keep the two repositories on the matching branch until joint sign-off.

- [ ] Before merging either migration branch into `main`, record both candidate commit SHAs and test them together. Verify that Studio loads the Marketplace vision plugin and processes a replay through the shared engine contract. Verify the planned merge order works with the versions that will be deployed together.

- [ ] Trace a complete session and verify that media, vision, audio, input and output continue without per-frame or per-sample calls into C#. Check that no temporary managed bridge remains in the real-time path.
- [ ] Exercise UI stalls, delayed telemetry consumption and managed GC pauses in a controlled test. Verify that the engine continues to present frames, deliver audio and meet controller deadlines.
- [ ] Repeat the same replay for baseline and candidate builds. Report process CPU, allocation rate, bytes per frame, GC frequency and pauses, native memory, frame intervals and controller latency side by side.
- [ ] Verify prediction decisions, timing corrections, pose and object results, controller actions, audio continuity and recorded evidence. Document numerical tolerances before comparing outputs.
- [ ] Exercise cancellation, reconnects, resolution changes, plugin unload, recording start and stop, and prolonged concurrent workloads. Check for memory growth, stale frames, leaked buffers and queue buildup.
- [ ] Confirm improvements during a separate live session under representative CPU pressure. Record whether lag persists when GC pauses are absent.
- [ ] Compare CPU usage, allocation rates and timing against baseline variation. Document regressions and correct them before sign-off. Require verified Rust ownership of the full real-time path, behavioral parity and repeatable performance gains.
