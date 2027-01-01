# Real-time engine replay protocol

## Frozen baseline

| Source | Commit |
| --- | --- |
| AccessRelayStudio-Source | `a009dfe49444ee32078e3dcfde00efa9dc413784` |
| AccessRelayMarketplace-Source | `710950712148b51c784783c645521f8378b3952a` |

Use separate clean checkouts at these SHAs for comparison. The two repositories advance independently on `feature/rust-realtime-engine`. Record the two actual candidate commits with the result. Never use a moving branch name as a measurement identifier.

Use the private beta.85 fixture `game-20261231-001727-0eac31` with `diagnostic-20261231-051727-7711a102`. Keep all media, profile context and raw traces outside Git. The recording manifest identifies a finalized 2560 × 1440 Xbox stream, 68,631 frames and 10 MHz QPC. Use the whole 1,148.455 s timeline, first 30 s for warm-up. Replay source timestamps, controller.csv (including negative offsets), frames.csv, and shot evidence unchanged. Stage one local read-only copy for both runs to exclude cloud latency. Use the recorded input and a sink that cannot attach to live controllers. Confirm quiet, prediction and pose windows before interpreting results.

## Recorded decoder passes

Use PowerShell 7.5 or later with the paired checkouts and private caches on the measurement drive. Set `$frozenStudio` and `$frozenMarketplace` to the clean detached repositories, `$work` to a fresh private directory, `$game` to a local copy of the finished capture and `$candidate` to the candidate WindowsVerification DLL with its matching media DLL. Both processes need the same GStreamer runtime and GPU. Run the following from the Studio migration checkout.

```powershell
$bench = 'tools/desktop/Benchmarks'
& "$bench/Build-RecordedBaseline.ps1" -FrozenStudio $frozenStudio -FrozenMarketplace $frozenMarketplace -ArtifactsPath "$work/frozen"
$baseline = "$work/frozen/bin/WindowsVerification/release/WindowsVerification.dll"
ffprobe -v error -hide_banner -select_streams v:0 -show_entries packet=pts_time,dts_time,size,pos,flags -of csv=p=0 "$game/game.mp4" > "$work/packets.csv"
if ($LASTEXITCODE) { throw 'Packet inspection failed.' }
dotnet $baseline --recorded-decode $game "$work/packets.csv" gstreamer full plain "$work/base-1.jsonl"
if ($LASTEXITCODE) { throw 'Baseline replay failed.' }
dotnet $candidate --recorded-decode $game "$work/packets.csv" rust full plain "$work/rust-1.jsonl"
if ($LASTEXITCODE) { throw 'Candidate replay failed.' }
python -B "$bench/recorded_decode.py" --pair "$work/base-1.jsonl" "$work/rust-1.jsonl"
```

The baseline script links the same offline decoder harness, verification clock and system counter accessor into a private output. Its measurements leave the baseline decoder and managed frame path unchanged. Record both DLL hashes, source revisions, working-tree changes, the packet table and input hashes privately. The analyzer checks that relative acquisition ticks, source timestamps and warm-up boundaries agree. Verify the underlying media bytes with the private hashes.

- Replay at the original QPC offsets. Keep missing and reordered frames, warm-up loss, acquisition gaps, fallback decoder tiers and duplicate or unmatched outputs visible. Use `full` for the fixed session and a 30 s warm-up. Integer seconds select a short check with a 1 s warm-up. Prime a separate decoder with one IDR on both sides.
- Alternate execution order over at least three pairs. Repeat `--pair` in the same report with baseline first regardless of execution order. Compare `plain` and `ring` in separate reports. The latter retains compressed pre-roll. Full diagnostic writing, on-screen presentation and model execution need their own runs.
- Enable verifier-only EventPipe tracing for a separate pair. Pass the normalized trace documents in matching order using one `--gc` per `--pair`. Keep missing coverage unknown. Classify stage overlap into both endpoints, the later endpoint only or neither. The tool marks completion intervals longer than two nominal 60 Hz periods for inspection and separates nonconsecutive inputs and long source intervals. This is an inspection threshold, independent of release criteria.
- For correctness only, supply `ACCESSRELAY_VERIFY_NV12` with tightly packed 2560 × 1440 NV12 reference frames at stride ten beginning with frame zero. Use an independent software decode, no resampling and the exact frame count of the selected interval. The verifier measures 416 × 180 crops in three color channels against the limited-range BT.709 conversion. Expect zero channels differing by more than one level. Compare common thumbnail hashes exactly every 60 inputs. Clear the variable for timing runs. The numeric check itself adds work.

## Offline GC correlation

Run `stream_ab.py --correlate <private-trace.json>` on the isolated measurement host. The input holds one process lifetime and one clock. Supply integer `pid`, `process_start` and QPC `frequency`, plus `intervals` with integer `start`, `end`, a `stage` name and optional metadata such as `sequence`. Include waits as their own stages. Align events to the original process clock before merging. Use actual pause start and resume events for that process.

When available, provide a `trace` object with the same identity and frequency, QPC coverage `start` and `end`, and `pauses` in integer ticks. Prefer triples `[pause_start, GCRestartEEBegin, GCRestartEEEnd]` from the same suspension. A delayed end event may include time spent waiting to log the restart. A single invocation compares the earlier and later endpoints separately in `gc_overlap_low_ms`, `gc_overlap_high_ms`, `by_stage_low` and `by_stage_high`. Treat these as sensitivity estimates. The single `gc_overlap_ms` is only available when both results agree. Pairs `[pause_start, resume]` retain the original single-endpoint behavior.

List every lost span in `trace.gaps` as a half-open tick pair, widened to cover any suspension with a missing endpoint. Include the event loss count as `trace.lost_events`. A positive count with no localized gaps excludes the whole trace. Split clock discontinuities into separate inputs. Any step crossing a gap or extending outside trace coverage is excluded before correlation. Its row retains an explicit reason in `gc_coverage` and null overlap. A fully observed empty pause list yields zero. Per-stage summaries report unobserved steps separately. Inspect `observed` and `excluded` before comparing tails. Parallel stages can share the same pause. Never sum stage overlap as process pause time or interpret coincidence as proof of a cause.

The benchmark also accepts controller-only, direct, window and combined workloads. The controller and capture arrays accept intervals, queue depth, drops, deadline errors and misses, along with process GC, allocation and private-memory measurements. All evidence stays outside the repositories.

### Joining a frame diagnostic

The Experimental media ABI is 9. Both sides check the 136-byte frame, 56-byte controller and 176-byte detector layouts. `stream_ab.py --correlate trace.json --vision diagnostic.json` can read one manual frame diagnostic directly. For the instrumented managed path it also accepts an automatic attempt diagnostic. Use the detailed report that contains `frames`. A saved performance summary contains aggregate statistics only. Existing controller intervals in the trace document are preserved.

Add `process_start_filetime` to the top-level trace document using the exact Windows process creation FILETIME in 100 ns units from the process being traced. Preserve it as an integer. If the nested trace supplies this value it must match too. The reader compares this identity with the diagnostic, along with PID and QPC frequency. The separate `process_start` remains a QPC tick. Never subtract FILETIME from QPC or estimate tick boundaries from rounded durations. Older reports from the frozen baseline lack this identity or exact start ticks. Use independently recorded intervals with `--correlate` alone for those reports.

The join emits `vision_wait` from local capture to processing start and `vision_processing` from start to completion. Direct Xbox frames may also supply `decode`, `decode_to_submit` and `decode_to_display`. The latter two durations overlap. A display acknowledgement refers to its own decode timestamp and can arrive on a later observation. `reported_on_sequence` names that observation. Submission does not establish display. Missing decoder inputs and display acknowledgements produce no fabricated intervals. A frame diagnostic samples at most 2,048 processed frames and cannot count unobserved presentations. Inspect `vision_window.stages`, `lost_samples`, capture drops and trace exclusions before interpreting it. Any nonzero native sample loss makes the window incomplete. Keep separate diagnostics separate to avoid double-counting overlapping frames. The importer carries only timing and provenance from the diagnostic.

### Controller steps

Use the migration checkout for two separate authorized launches, one in managed reference mode and one in Rust mode. Keep the frozen baseline separate. Its original controller path lacks these trace records. For each launch point `ACCESSRELAY_BENCHMARK_TRACE` at a new private JSONL file using an absolute path on the measurement drive and set `ACCESSRELAY_CONTROLLER_TRACE=1`. Both are required. Repeat each run without tracing to measure overhead. Each optional queue holds 4,096 attempts. The sender uses a nonblocking write and a background reader exports batches of up to 256 entries. Controller rows contain no button states, stick positions, device identifiers or script contents.

Add `--controller path-to-benchmark.jsonl` to `--correlate`, with or without `--vision`. Supply the same process creation FILETIME described above. For long traces select a bounded `controller_window` in the JSON input as a half-open pair of QPC completion ticks. The reader still checks identity, session counters and gaps across the whole file. It ignores other benchmark stages. Each document covers one engine. Set `controller_engine` to `managed` or `rust` to require a match. The reader rejects mixed engines and conflicts with a labeled vision diagnostic. Older controller batches without a label remain `unspecified` and cannot satisfy an explicit engine requirement.

`controller_poll` measures from the physical sample through the local send attempt, including any time awaiting script output. The managed reader stamps the sample after polling and `started` on acquisition of the controller lock. The Rust writer uses the source sample and its final processing step. `controller_command` starts at a command or deadline wake, including immediate managed prediction submission. `before_send` marks the route call. `handoff_ms` measures just that call. Only `live` and `accepted` together indicate acceptance on an active route. No local clock proves console receipt. Sequence restarts with a new engine instance. A configuration epoch alone does not restart the sequence.

`controller_neutral` identifies explicit safety resets. Compare the handoff separately. Rust can time cancellation before the route call. Managed `Neutralize` exposes no acceptance result, so its row covers the call only and `accepted` is null. Older unlabeled batches grouped resets under commands. Avoid comparing those command tails directly with the newer ones.

Inspect both `lost` and `sequence_gaps` under `controller_sessions`. They can refer to the same loss. A nonzero value marks incomplete evidence. Omitted attempts have no recoverable duration. GC coverage is assessed separately for each retained attempt. Let at least one more batch arrive after the measurement window and confirm the final included sequence before relying on the tail. Shutdown never waits for the optional file writer.

### Paired Xbox decoder passes

Place the matching Experimental media DLL beside WindowsVerification. Keep the 240-frame synthetic comparison separate from gameplay replay. Use `--xbox-ab-benchmark <new-output.jsonl>` for an untraced control. Repeat with `ACCESSRELAY_XBOX_AB_TRACE=1` and collect process-specific GC events over the same window. Feed that second output to `stream_ab.py --correlate trace.json --xbox-ab traced-output.jsonl`. Supply the benchmark PID, process creation FILETIME, process start QPC and frequency as above. A timing-only run can omit the nested GC trace. Each streaming pass has its own entry in `xbox_passes`. The top-level interval summaries remain separate. Recovery and reliability rows have no per-frame intervals.

Both decoders consume the same ordered inputs. The first 60 inputs warm up each streaming pass. The remaining 180 can contribute at most one measurement each, matched by presentation timestamp at 100 ns precision. Missing, duplicate or synthesized timestamps cannot establish a sample. Check `missing_frames`, `timed_decode_tiers`, `observed` and `excluded` for each pass. The last two count stages. A frame may have an observed decode and an unobserved vision stage. No timed frames leaves an empty distribution. The importer rejects mismatched identity, clocks, stage order, counts or duplicate frames. Run `stream_ab.py --compare <output.jsonl>` on each run separately. The report separates decoder combinations so a software fallback cannot silently join a hardware group. Keep the machine, driver, package hashes and settings alongside the output.

Here `decode` spans input handoff to host-visible output. `vision_processing` ends after the managed classification, bands and optional thumbnail work in this short comparison. Neither stage measures actual display. The pose case copies a thumbnail and the recording case exercises a compressed ring. Full inference and disk behavior require the separate Studio runs. `first_decode_ms` includes pass startup following backend-specific preparation. Keep it separate from cold start. Process load, allocation and pause counters include startup and warm-up. Recording deltas require the same single known timed decoder as the active reference.

The short reliability probes check local offer creation and refusal of voice before permission. Successful chat delivery and reconnection still require the loopback and device checks. The loss cases remove encoded frames, while the network impairment schedules act on packets. Do not combine these results.

## Native performance runs

Experimental saves format 5 for native vision windows. The manifest hash identifies the loaded temporal manifest or the installed native provider package. A capture-only run can omit it. A configured GPU preference does not prove a GPU tensor ran. Use the recorded provider, preprocessing path and mode bits. Native observations carry null managed allocation and Gen 0–2 counters. Measure process work separately and join GC pauses using the trace protocol above. Treat a nonzero `lostMetricSamples` as incomplete coverage. The desktop refuses direct timing comparisons between instrumentation revisions or incomplete runs. Use the paired protocol for cross-engine evidence.

## Paired protocol

Freeze the OS, power mode, CPU/GPU, driver, monitor cadence, model and plugin hashes, settings fingerprint, provider and device. Record the backend actually selected. Alternate baseline and candidate order across at least three pairs per case. Repeat with diagnostics off and on. Isolate idle, steady and peak windows. Run controller-only, direct decode, external window capture and combined pose, voice effects, captions and recording cases separately. Retain the existing 240-frame XboxAbBenchmark as a short decode comparison, separate from the full replay.

For a full Studio comparison, pass one JSON object per line to `stream_ab.py --compare <runs.jsonl>`. Use `backend` values `managed` and `rust` for the observed engine. Keep the shorter `gstreamer` and `rust` decoder comparisons in a separate file. Pair on the same `fixture`, `pair`, `profile`, `workload`, `phase` (`idle`, `steady` or `peak`), `diagnostics` and `trace_enabled` booleans. Missing switches stay separate from explicit false. Supply unaggregated arrays under `metrics`, using the units in `--schema`. For controller-only work, omit decoder metrics. Include an actual zero only when observed.

Capture system and app CPU independently with SystemPerformanceMonitor. Include WebView, voice, speaker and narration processes by PID and creation time. Attribute sampled CPU and allocation stacks to threads using an ETW trace with GC, allocation, context switch and GPU events. Keep trace-off pairs for measuring observer overhead. Correlate pause start/end, network gaps, decode, present, prediction, input, scheduled and accepted output on QPC. Separate process allocation and GC totals from VisionPerformance's thread window. Report drops and missing samples explicitly. Do not attribute a stall to GC solely from a nonzero per-second total.

Require exact accepted report order, identities, button states, cancellation and decision outcomes. Compare coordinates in source pixels, detections by ordered class and confidence, timestamps in ticks, PCM by sample and caption order by utterance. Record reference variation before choosing numeric tolerances. Reject a speedup accompanied by queue loss, missed deadlines, audio gaps or shifted work. Leave production defaults and managed dispatch in place until replay, device and failure tests have passed. No performance measurements or cutover have been approved yet.
