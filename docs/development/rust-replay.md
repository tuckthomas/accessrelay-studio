# Real-time engine replay protocol

## Frozen baseline

| Source | Commit |
| --- | --- |
| AccessRelayStudio-Source | `a009dfe49444ee32078e3dcfde00efa9dc413784` |
| AccessRelayMarketplace-Source | `710950712148b51c784783c645521f8378b3952a` |

Use separate clean checkouts at these SHAs for comparison. The two repositories advance independently on `feature/rust-realtime-engine`. Record the two actual candidate commits with the result. Never use a moving branch name as a measurement identifier.

Use the private beta.85 fixture `game-20261231-001727-0eac31` with `diagnostic-20261231-051727-7711a102`. Keep all media, profile context and raw traces outside Git. The recording manifest identifies a finalized 2560 × 1440 Xbox stream, 68,631 frames and 10 MHz QPC. Use the whole 1,148.455 s timeline, first 30 s for warm-up. Replay source timestamps, controller.csv (including negative offsets), frames.csv, and shot evidence unchanged. Stage one local read-only copy for both runs to exclude cloud latency. Use the recorded input and a sink that cannot attach to live controllers. Confirm quiet, prediction and pose windows before interpreting results.

## Offline GC correlation

Run `stream_ab.py --correlate <private-trace.json>` only when replay analysis is authorized. The input holds one process lifetime and one clock. Supply integer `pid`, `process_start` and QPC `frequency`, plus `intervals` with integer `start`, `end`, a `stage` name and optional metadata such as `sequence`. Include waits as their own stages. Align events to the original process clock before merging. Use actual pause start and resume events for that process.

When available, provide a `trace` object with the same identity and frequency, its uninterrupted QPC coverage `start` and `end`, and `pauses` as pairs of integer ticks. Split traces at event loss or clock discontinuities. A missing trace or interval extending outside coverage has unknown overlap. An observed empty pause list means zero overlap. The per-stage p50/p95/p99 summaries separate windows with and without observed pauses. Parallel stages can share the same pause. Never sum stage overlap as process pause time or interpret coincidence as proof of a cause.

The benchmark also accepts controller-only, direct, window and combined workloads. The controller and capture arrays accept intervals, queue depth, drops, deadline errors and misses, along with process GC, allocation and private-memory measurements. All evidence stays outside the repositories.

## Paired protocol

Freeze the OS, power mode, CPU/GPU, driver, monitor cadence, model and plugin hashes, settings fingerprint, provider and device. Record the backend actually selected. Alternate baseline and candidate order across at least three pairs per case. Repeat with diagnostics off and on. Isolate idle, steady and peak windows. Run controller-only, direct decode, external window capture and combined pose, voice effects, captions and recording cases separately. Retain the existing 240-frame XboxAbBenchmark as a short decode comparison, separate from the full replay.

Capture system and app CPU independently with SystemPerformanceMonitor. Include WebView, voice, speaker and narration processes by PID and creation time. Attribute sampled CPU and allocation stacks to threads using an ETW trace with GC, allocation, context switch and GPU events. Keep trace-off pairs for measuring observer overhead. Correlate pause start/end, network gaps, decode, present, prediction, input, scheduled and accepted output on QPC. Separate process allocation and GC totals from VisionPerformance's thread window. Report drops and missing samples explicitly. Do not attribute a stall to GC solely from a nonzero per-second total.

Require exact accepted report order, identities, button states, cancellation and decision outcomes. Compare coordinates in source pixels, detections by ordered class and confidence, timestamps in ticks, PCM by sample and caption order by utterance. Record reference variation before choosing numeric tolerances. Reject a speedup accompanied by queue loss, missed deadlines, audio gaps or shifted work. Leave production defaults and managed dispatch in place until replay, device and failure tests have passed. No performance measurements or cutover have been approved yet.
