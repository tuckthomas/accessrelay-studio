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

When available, provide a `trace` object with the same identity and frequency, QPC coverage `start` and `end`, and `pauses` in integer ticks. Prefer triples `[pause_start, GCRestartEEBegin, GCRestartEEEnd]` from the same suspension. A delayed end event may include time spent waiting to log the restart. A single invocation compares the earlier and later endpoints separately in `gc_overlap_low_ms`, `gc_overlap_high_ms`, `by_stage_low` and `by_stage_high`. Treat these as sensitivity estimates. The single `gc_overlap_ms` is only available when both results agree. Pairs `[pause_start, resume]` retain the original single-endpoint behavior.

List every lost span in `trace.gaps` as a half-open tick pair, widened to cover any suspension with a missing endpoint. Include the event loss count as `trace.lost_events`. A positive count with no localized gaps excludes the whole trace. Split clock discontinuities into separate inputs. Any step crossing a gap or extending outside trace coverage is excluded before correlation. Its row retains an explicit reason in `gc_coverage` and null overlap. A fully observed empty pause list yields zero. Per-stage summaries report unobserved steps separately. Inspect `observed` and `excluded` before comparing tails. Parallel stages can share the same pause. Never sum stage overlap as process pause time or interpret coincidence as proof of a cause.

The benchmark also accepts controller-only, direct, window and combined workloads. The controller and capture arrays accept intervals, queue depth, drops, deadline errors and misses, along with process GC, allocation and private-memory measurements. All evidence stays outside the repositories.

### Joining a frame diagnostic

The Experimental media ABI is 8. Both sides check the 136-byte metric layout. After the testing hold is lifted, `stream_ab.py --correlate trace.json --vision diagnostic.json` can read one manual frame diagnostic directly. For the instrumented managed path it also accepts an automatic attempt diagnostic. Use the detailed report that contains `frames`. A saved performance summary contains aggregate statistics only. Existing controller intervals in the trace document are preserved.

Add `process_start_filetime` to the top-level trace document using the exact Windows process creation FILETIME in 100 ns units from the process being traced. Preserve it as an integer. If the nested trace supplies this value it must match too. The reader compares this identity with the diagnostic, along with PID and QPC frequency. The separate `process_start` remains a QPC tick. Never subtract FILETIME from QPC or estimate tick boundaries from rounded durations. Older reports from the frozen baseline lack this identity or exact start ticks. Use independently recorded intervals with `--correlate` alone for those reports.

The join emits `vision_wait` from local capture to processing start and `vision_processing` from start to completion. Direct Xbox frames may also supply `decode`, `decode_to_submit` and `decode_to_display`. The latter two durations overlap. A display acknowledgement refers to its own decode timestamp and can arrive on a later observation. `reported_on_sequence` names that observation. Submission does not establish display. Missing decoder inputs and display acknowledgements produce no fabricated intervals. A frame diagnostic samples at most 2,048 processed frames and cannot count unobserved presentations. Inspect `vision_window.stages`, `lost_samples`, capture drops and trace exclusions before interpreting it. Any nonzero native sample loss makes the window incomplete. Keep separate diagnostics separate to avoid double-counting overlapping frames. The importer carries only timing and provenance from the diagnostic.

### Controller steps

During an authorized Experimental trace, point `ACCESSRELAY_BENCHMARK_TRACE` at a new private JSONL file on the measurement drive and set `ACCESSRELAY_CONTROLLER_TRACE=1` for that launch. Both are required. Repeat without trace collection to measure the instrumentation cost. The optional native queue holds 4,096 attempts. The sender uses a nonblocking write and the separate reader exports batches of up to 256 entries. The trace contains no button states, stick positions, device identifiers or script contents.

Add `--controller path-to-benchmark.jsonl` to `--correlate`, with or without `--vision`. Supply the same process creation FILETIME described above. For long traces select a bounded `controller_window` in the JSON input as a half-open pair of QPC completion ticks. The reader still checks identity, session counters and gaps across the whole file. It ignores other benchmark stages.

`controller_poll` measures from the physical sample through the local send attempt, including any time awaiting script output. `controller_command` measures from the command or deadline wake, including a safety neutral. `started` identifies the final processing step and `before_send` the route call. `handoff_ms` measures just that call. Only `live` and `accepted` together indicate acceptance on an active route. No local clock proves console receipt. Sequence restarts with a new engine instance. A configuration epoch alone does not restart the sequence.

Inspect both `lost` and `sequence_gaps` under `controller_sessions`. They can refer to the same loss. A nonzero value marks incomplete evidence. Omitted attempts have no recoverable duration. GC coverage is assessed separately for each retained attempt. Let at least one more batch arrive after the measurement window and confirm the final included sequence before relying on the tail. Shutdown never waits for the optional file writer.

## Native performance runs

Experimental saves format 5 for native vision windows. The manifest hash identifies the loaded temporal manifest or the installed native provider package. A capture-only run can omit it. A configured GPU preference does not prove a GPU tensor ran. Use the recorded provider, preprocessing path and mode bits. Native observations carry null managed allocation and Gen 0–2 counters. Measure process work separately and join GC pauses using the trace protocol above. Treat a nonzero `lostMetricSamples` as incomplete coverage. The desktop refuses direct timing comparisons between instrumentation revisions or incomplete runs. Use the paired protocol for cross-engine evidence.

## Paired protocol

Freeze the OS, power mode, CPU/GPU, driver, monitor cadence, model and plugin hashes, settings fingerprint, provider and device. Record the backend actually selected. Alternate baseline and candidate order across at least three pairs per case. Repeat with diagnostics off and on. Isolate idle, steady and peak windows. Run controller-only, direct decode, external window capture and combined pose, voice effects, captions and recording cases separately. Retain the existing 240-frame XboxAbBenchmark as a short decode comparison, separate from the full replay.

Capture system and app CPU independently with SystemPerformanceMonitor. Include WebView, voice, speaker and narration processes by PID and creation time. Attribute sampled CPU and allocation stacks to threads using an ETW trace with GC, allocation, context switch and GPU events. Keep trace-off pairs for measuring observer overhead. Correlate pause start/end, network gaps, decode, present, prediction, input, scheduled and accepted output on QPC. Separate process allocation and GC totals from VisionPerformance's thread window. Report drops and missing samples explicitly. Do not attribute a stall to GC solely from a nonzero per-second total.

Require exact accepted report order, identities, button states, cancellation and decision outcomes. Compare coordinates in source pixels, detections by ordered class and confidence, timestamps in ticks, PCM by sample and caption order by utterance. Record reference variation before choosing numeric tolerances. Reject a speedup accompanied by queue loss, missed deadlines, audio gaps or shifted work. Leave production defaults and managed dispatch in place until replay, device and failure tests have passed. No performance measurements or cutover have been approved yet.
