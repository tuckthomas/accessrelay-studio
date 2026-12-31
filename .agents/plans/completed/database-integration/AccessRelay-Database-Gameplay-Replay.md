# Gameplay replay and remaining live measurements

30 December 2026 · Tasks 2.6 and 7.4 · Offline controller and recording replay

## Scope

Studio's published desktop host, controller output arbiter, Xbox packet writer, SQLite service and game recorder ran together against nine local 2560 × 1440 H.264 diagnostic clips. FFmpeg copied encoded access units without transcoding. Frames, physical contexts, predictor submissions, stream observations, controller settings and attempt timing came from the recorded session. A private in-process channel accepted controller packets. No Xbox or virtual controller received input.

The source contains 1,903 encoded pictures and 1,440 retained frame reports. The original session submitted 59 predictions and accepted 55. Replay reconstructed controller state from sampled inputs, interpolated 500 Hz polls and the recorded clocks. The reconstructed arbiter had active attempts for 49 submissions and accepted 47 per pass. Seven attempts finished and two did not. This comparison checks what changes between replay arms, without claiming an exact reconstruction of the original live controller timeline.

The staged host has SHA-256 `7D04E0245EB34DCD0B5A0945E2A9262AF33067B809E7D725A8965FDAC3B9252F`. Input digest `e887a4667f6539c3e7bae8e9abe6d3dd0b6ce2875fde7eede0a555f908e9646d` covers the selected manifest, frame reports and extracted access units. The second series loaded the installed Local host with SHA-256 `F84EB4EEAF5FFB3931F51FB5C6B189A7012A1C15B84C48A5A48CFBF0C144D77E`. Startup benchmarking ran in parallel during the Local series. Compare telemetry states within each build.

## Test method

- Each arm cycles the same nine clips 19 times with a 60 fps media clock. The 36,157 pictures represent 602.62 seconds of media. Each arm replays 27,360 frame reports, 931 forecast submissions, 893 accepted forecasts, 171 attempts and 245,480 packet writes. Repetition stresses the pipeline. It adds no independent observations of player performance.
- One warm-up cycle is excluded. Each recording condition has three matched telemetry-off and telemetry-on pairs. Pair 2 reverses order. All arms use one writer in a fresh folder. Telemetry-on writes a stream and vision summary at each ten seconds of media time plus start and end records. The fixture uses known cadence and missing network measurements. The WAL checkpoint setting is 16 pages. No recorder, telemetry or DB queue waits were added to production code.
- The recording-off replay targets 80× speed. The recording-on replay targets 24×, with pauses between bursts if the recorder falls behind. Compare only within the same recording condition. The first exploratory 40× recording pass saturated the recorder, which reported 38 missed pictures and skipped dependent pictures until a keyframe. That run failed and is excluded. The revised pacing is confined to the replay driver. The bundled GStreamer scanner warned about an unused Python plugin. The native recording path ran independently.
- The replay measures time from local dispatch to controller work, controller processing including interpolated polls and submissions, and a packet send to a copying test channel. These exclude real capture, model inference, decoding, GPU composition and network I/O. The actual source reports had historical capture-to-start p95 / p99 of 3.9626 / 10.1712 ms and processing 15.8013 / 24.3643 ms. Those historical values are fixed inputs and cannot measure the overhead of the new code.
- Compare nearest-rank p95 and p99 on the unrounded samples from each arm. Each paired delta subtracts the telemetry-off arm. The release fingerprint covers outcome, actual start, actual anchor and cancellation reason for each attempt. The lateness counter checks the recorded action's anchor against the configured late tolerance.
- Recorded predictions enter the actual controller arbiter. The replay does not execute a vision network or fit new predictions. The vision summary therefore records zero new model decisions and null inference time. The controller submission counts and durations are audited separately. Identical release digests show consistency across arms. They cannot measure a hardware deadline under load because the replay advances scheduled callbacks on the original input timeline.

## Initial stage and first Local results

All 24 measured arms returned the same release digest. Every arm completed 133 releases, with no additional cancellations, late anchors beyond the configured tolerance, rejected packet sends, lost history events, dropped telemetry or failed writes. The recording-on condition covered 216,942 recorded pictures per host across six runs. Every run ended with zero writer backlog. The 122 telemetry rows in each enabled arm consisted of 60 stream windows, 60 vision windows and two connection events. Collection-off arms wrote no telemetry rows.

The database used 516,096 bytes with telemetry and 266,240 bytes without it. The difference of 249,856 bytes in 602.62 seconds corresponds to about 1.42 MiB per hour at this workload. These figures use SQLite page counts. They exclude the WAL and temporary videos. This short replay includes one-time allocation costs, so it does not predict sustained disk use.

Worst increases in p95 / p99 across three pairs are in milliseconds. CPU and managed allocation columns show median per-arm totals with telemetry off / on. CPU time includes recorder work and can exceed foreground elapsed time when threads overlap. The forecast column isolates submission to the controller. The original budget does not specify a separate forecast threshold.

| Host | Recording | Dispatch | Controller work | Send | Forecast | CPU ms | Allocated MiB |
|---|---|---:|---:|---:|---:|---:|---:|
| Staged | Off | +0.0000 / +0.0001 | +0.0004 / +0.0017 | +0.0001 / +0.0000 | +0.0017 / +0.0050 | 250 / 281 | 29.54 / 35.04 |
| Staged | On | +0.0080 / +0.0187 | +0.0016 / +0.0147 | +0.0000 / +0.0001 | +0.0084 / +0.0114 | 5219 / 5641 | 35.86 / 41.12 |
| Local | Off | +0.0001 / +0.0002 | +0.0024 / +0.0062 | +0.0000 / +0.0000 | +0.0089 / +0.0249 | 219 / 234 | 29.54 / 34.78 |
| Local | On | +0.0069 / +0.0220 | +0.0015 / +0.0151 | +0.0000 / +0.0001 | +0.0060 / +0.0073 | 6234 / 5391 | 36.86 / 41.40 |

### Staged results by arm

Observed peak queue depth 4. Longest writer drain 34.39 ms. The six recording arms copied 12,563,554,338 encoded bytes and finished without picture loss.

| Pair | Recording | Telemetry | Dispatch p95 / p99 ms | Controller work p95 / p99 ms | Send p95 / p99 ms | Wall seconds | Pacing pauses |
|---:|---|---|---:|---:|---:|---:|---:|
| 1 | Off | Off | 0.0002 / 0.0007 | 0.0127 / 0.0342 | 0.0005 / 0.0006 | 7.55 | 0 |
| 1 | Off | On | 0.0002 / 0.0005 | 0.0067 / 0.0170 | 0.0002 / 0.0002 | 7.55 | 0 |
| 1 | On | Off | 0.0224 / 0.0407 | 0.0108 / 0.0286 | 0.0002 / 0.0002 | 27.24 | 27 |
| 1 | On | On | 0.0304 / 0.0594 | 0.0124 / 0.0416 | 0.0002 / 0.0002 | 25.12 | 16 |
| 2 | On | On | 0.0291 / 0.0532 | 0.0122 / 0.0405 | 0.0002 / 0.0003 | 25.15 | 0 |
| 2 | On | Off | 0.0250 / 0.0422 | 0.0113 / 0.0258 | 0.0002 / 0.0002 | 25.24 | 4 |
| 2 | Off | On | 0.0001 / 0.0007 | 0.0082 / 0.0182 | 0.0001 / 0.0002 | 7.54 | 0 |
| 2 | Off | Off | 0.0001 / 0.0006 | 0.0078 / 0.0167 | 0.0001 / 0.0002 | 7.54 | 0 |
| 3 | Off | Off | 0.0001 / 0.0005 | 0.0073 / 0.0165 | 0.0001 / 0.0002 | 7.54 | 0 |
| 3 | Off | On | 0.0001 / 0.0006 | 0.0075 / 0.0182 | 0.0002 / 0.0002 | 7.55 | 0 |
| 3 | On | Off | 0.0218 / 0.0364 | 0.0104 / 0.0227 | 0.0002 / 0.0002 | 25.17 | 0 |
| 3 | On | On | 0.0235 / 0.0398 | 0.0109 / 0.0235 | 0.0002 / 0.0002 | 25.12 | 0 |

### Local results by arm

Observed peak queue depth 4. Longest writer drain 11.20 ms. The six recording arms copied 12,563,554,338 encoded bytes and finished without picture loss.

| Pair | Recording | Telemetry | Dispatch p95 / p99 ms | Controller work p95 / p99 ms | Send p95 / p99 ms | Wall seconds | Pacing pauses |
|---:|---|---|---:|---:|---:|---:|---:|
| 1 | Off | Off | 0.0002 / 0.0007 | 0.0095 / 0.0265 | 0.0003 / 0.0004 | 7.54 | 0 |
| 1 | Off | On | 0.0002 / 0.0005 | 0.0073 / 0.0167 | 0.0001 / 0.0002 | 7.54 | 0 |
| 1 | On | Off | 0.0221 / 0.0369 | 0.0104 / 0.0237 | 0.0002 / 0.0002 | 25.14 | 0 |
| 1 | On | On | 0.0290 / 0.0589 | 0.0119 / 0.0388 | 0.0002 / 0.0003 | 25.15 | 11 |
| 2 | On | On | 0.0260 / 0.0482 | 0.0110 / 0.0349 | 0.0002 / 0.0003 | 25.12 | 0 |
| 2 | On | Off | 0.0266 / 0.0552 | 0.0104 / 0.0312 | 0.0002 / 0.0002 | 27.26 | 83 |
| 2 | Off | On | 0.0002 / 0.0007 | 0.0090 / 0.0214 | 0.0001 / 0.0002 | 7.55 | 0 |
| 2 | Off | Off | 0.0001 / 0.0005 | 0.0066 / 0.0152 | 0.0001 / 0.0002 | 7.54 | 0 |
| 3 | Off | Off | 0.0002 / 0.0007 | 0.0089 / 0.0246 | 0.0001 / 0.0002 | 7.55 | 0 |
| 3 | Off | On | 0.0002 / 0.0007 | 0.0087 / 0.0241 | 0.0001 / 0.0002 | 7.54 | 0 |
| 3 | On | Off | 0.0236 / 0.0416 | 0.0111 / 0.0297 | 0.0002 / 0.0003 | 25.13 | 0 |
| 3 | On | On | 0.0233 / 0.0421 | 0.0104 / 0.0281 | 0.0002 / 0.0002 | 25.15 | 8 |

## Repeated runs after the window visibility changes

Two subsequent Studio builds changed background startup verification. The installed host changed on each build. Both repeated the same 12-arm workload with the same source and controller release digest. Each host handled 2,945,760 accepted sends and 216,942 recorded pictures. Neither series lost a picture, rejected a send or dropped a telemetry row. There were no late anchors. The observed backlog returned to zero in every arm. Concurrent verification work varied between series.

- **Intermediate** host `B670A6F41493E068CCBD775038E47554777A7FD1835D6D9164E5D2959BB47423`. Peak backlog 4, longest drain 112.61 ms. Private results are under `.verification/database-final/performance/replay-13a66dc06299426fab458d839a35548b/`.
- **Delivered** host `7231EC359D5175A40C04FD4A8D12D5B82A21DB50F06562906799662E4834CC64`. Peak backlog 14, longest drain 141.58 ms. Private results are under `.verification/database-final/performance/replay-e5296bb331af4277a52f262090220bb5/`.

The columns give the largest telemetry-on increase across three pairs for each percentile in ms. CPU and managed allocations are median totals per arm. Timing is local to the accelerated replay.

| Host | Recording | Dispatch p95 / p99 | Work p95 / p99 | Handoff p95 / p99 | CPU ms off / on | Allocated MiB off / on |
|---|---|---:|---:|---:|---:|---:|
| Intermediate | Off | +0.0001 / +0.0001 | +0.0005 / +0.0095 | +0.0000 / +0.0000 | 218.8 / 390.6 | 29.55 / 35.05 |
| Intermediate | On | +0.0026 / +0.0057 | +0.0004 / +0.0006 | +0.0000 / +0.0000 | 7296.9 / 6062.5 | 37.22 / 41.75 |
| Delivered | Off | +0.0000 / +0.0001 | +0.0007 / +0.0016 | +0.0000 / +0.0000 | 156.2 / 281.2 | 29.54 / 35.04 |
| Delivered | On | +0.0037 / +0.0098 | +0.0007 / +0.0056 | +0.0000 / +0.0000 | 4875.0 / 5453.1 | 35.65 / 43.75 |

### Delivered host by arm

| Pair | Recording | Telemetry | Dispatch p95 / p99 ms | Controller work p95 / p99 ms | Send p95 / p99 ms | Wall seconds | Pacing pauses |
|---:|---|---|---:|---:|---:|---:|---:|
| 1 | Off | Off | 0.0002 / 0.0006 | 0.0099 / 0.0273 | 0.0003 / 0.0004 | 7.56 | 0 |
| 1 | Off | On | 0.0002 / 0.0006 | 0.0081 / 0.0195 | 0.0001 / 0.0002 | 7.54 | 0 |
| 1 | On | Off | 0.0274 / 0.0513 | 0.0113 / 0.0362 | 0.0001 / 0.0003 | 25.17 | 0 |
| 1 | On | On | 0.0272 / 0.0509 | 0.0116 / 0.0356 | 0.0001 / 0.0003 | 25.14 | 0 |
| 2 | On | On | 0.0239 / 0.0422 | 0.0107 / 0.0250 | 0.0001 / 0.0002 | 25.25 | 3 |
| 2 | On | Off | 0.0238 / 0.0420 | 0.0112 / 0.0311 | 0.0001 / 0.0002 | 25.13 | 0 |
| 2 | Off | On | 0.0001 / 0.0005 | 0.0072 / 0.0172 | 0.0001 / 0.0002 | 7.68 | 0 |
| 2 | Off | Off | 0.0001 / 0.0004 | 0.0065 / 0.0156 | 0.0001 / 0.0002 | 7.54 | 0 |
| 3 | Off | Off | 0.0001 / 0.0004 | 0.0063 / 0.0155 | 0.0001 / 0.0002 | 7.54 | 0 |
| 3 | Off | On | 0.0001 / 0.0004 | 0.0065 / 0.0158 | 0.0001 / 0.0002 | 7.55 | 0 |
| 3 | On | Off | 0.0229 / 0.0393 | 0.0102 / 0.0234 | 0.0001 / 0.0002 | 25.13 | 0 |
| 3 | On | On | 0.0266 / 0.0491 | 0.0109 / 0.0290 | 0.0001 / 0.0002 | 25.14 | 10 |

## Theater pair

The [two saved Xbox games](AccessRelay-Database-Local-Verification.md#theater-recording-audit-on-30-december) supplied four Theater clips and five Theater 3v3 clips. The nine clips contain 1,964 encoded pictures and 1,518 retained frame reports. Live capture recorded 69 forecast submissions and 65 accepted forecasts. The replay uses the installed Studio host and GStreamer runtime. It sends packets to memory and stores telemetry only in disposable databases. The original single-session workload remains available separately.

**First run excluded.** Using the opening settings for every shot reproduced eight of nine completions. The second Theater shot used a correction of −78.59375 ms after an adjustment. The session had started at −61.09375 ms. Under the opening value, the replay rejected a continuation before its stroke was committed. SQLite and the live diagnostic both reported a completed attempt. The revised input reads the saved timing and tempo corrections from each attempt, keeping each game's own controller settings. No profile, live timing or saved shot changed.

**What the comparison tests.** Each pass replays the same clips and interpolated controller polls. The test compares release fingerprints across all conditions and separately compares each replayed anchor against the captured anchor. The two source manifests, clip reports and encoded data are pinned by digest. A change to any source file fails verification. The new workload requires all nine completions, zero missed deadlines and anchor differences within the captured 5 ms tolerance.

The live diagnostics retain the result of each forecast. The replay reconstructs the controller's response to those forecasts and uses deterministic variation. It cannot reconstruct every live input poll, scheduling delay or model inference. Repeating clips measures system overhead for that workload. It does not increase the sample of independent games.

**All 12 corrected runs passed the replay limits.** Each condition used three matched telemetry-off/on pairs. Each run covered 621.93 seconds of media, 19 passes over the same nine shots, 28,842 frame reports and 259,160 sends. All 2,052 replayed releases completed. The maximum difference from a live anchor was 0.8905 ms. All runs had identical release fingerprints. The reconstructed controller submitted and accepted 66 forecasts per pass, compared with 69 submissions and 65 acceptances in the original clips.

Across 3,109,920 sends and 223,896 recorded pictures, the runs reported zero send rejections, missed deadlines, missed pictures, dropped samples, lost events or failed writes. Peak observed backlog was 12 and every run ended at zero. The longest measured writer drain was 50.65 ms. Detailed history added 126 telemetry rows and 262,144 database bytes per enabled run, about 1.45 MiB per media hour including one-time allocation.

The latency columns show the largest paired increase in p95 / p99, in milliseconds. CPU and managed allocation columns show the median total per accelerated run, with telemetry off / on. Those totals vary with recorder buffer reuse, process load and the speed of the replay. They do not measure ten-minute private memory in a live game.

| Recording | Dispatch ms | Controller work ms | Packet handoff ms | CPU ms | Allocated MiB |
|---|---|---|---|---:|---:|
| Off | 0.0000 / 0.0000 | 0.0016 / 0.0208 | 0.0000 / 0.0001 | 125.00 / 765.62 | 31.00 / 36.75 |
| On | 0.0020 / 0.0280 | 0.0005 / 0.0075 | 0.0000 / 0.0001 | 10,671.88 / 11,312.50 | 208.71 / 82.88 |

The original input digest and results still pass their own checks. The corrected Theater run is retained privately in `.verification/database-final/performance/replay-7b85353f217d426589cae1b504134833/results.json`. The failed opening-settings run remains separately recorded. The [live acceptance requirements](#live-checks-still-required) are unchanged.

## Reproduction

Run from the project root using the Windows PowerShell 7 shell and the same private source diagnostic. The harness needs the .NET 10 SDK, Python, FFmpeg, the managed stage and the bundled GStreamer runtime. Inputs stay read-only. The recorder writes temporary files in an isolated workspace folder. The runner removes its own extracted media and GStreamer copy when finished.

```powershell
pwsh -NoProfile -File scripts/run-database-recording-replay.ps1
pwsh -NoProfile -File scripts/run-database-recording-replay.ps1 -Package AccessRelayStudio-Source/AccessRelayStudio-Beta
pwsh -NoProfile -File scripts/run-database-recording-replay.ps1 -Package AccessRelayStudio-Source/AccessRelayStudio-Beta -GStreamer AccessRelayStudio-Source/AccessRelayStudio-Beta/RemotePlay/GStreamer -Workload TheaterPair
python scripts/database-recording-replay/check-collector.py
```

The individual checks are in [Program.cs](scripts/database-recording-replay/Program.cs) and [report.py](scripts/database-recording-replay/report.py). [The launcher](scripts/run-database-recording-replay.ps1) selects the same host for both arms and creates a separate run directory. The comparison fails if the matching population, trajectory, number of recorded pictures, send count, telemetry count, writer integrity, latency limits or drain limit fail.

## Live checks still required

Tasks 2.6 and 7.4 require full Xbox gameplay through the installed candidate. The replay covers the local packet and recording paths. It cannot supply 120 wall-clock minutes of matched live capture. For the live comparison, retain diagnostic consent across all sessions and change only stream-history collection within each pair. Keep the game, scene, add-on, settings, resolution, frame rate, provider and hardware fixed. Complete three alternating ten-minute pairs per recording condition with real decisions and at least 10,000 writes per arm. Include network latency, controller rejections, deadline misses, dropped samples, backlog and steady-state memory. Check the original [performance limits](AccessRelay-Database-Phase0-Codex.md).

[measure-database-gameplay.py](scripts/measure-database-gameplay.py) is a read-only helper for a future active session. It checks the saved collection policy and host digest, samples process memory and CPU, gathers local DB size and row changes, reads new rotating diagnostics and removes duplicate frame observations. Use explicit condition labels. The helper does not launch Studio, alter collection, operate the controller or start recording.

```powershell
python scripts/measure-database-gameplay.py .verification/database-final/performance/live-pair1-off-off.json --pair 1 --telemetry off --recording off
```

The helper requires Python with psutil. Database counters include complete intervals in the current run and newly committed gap markers. Run the [collector check](scripts/database-recording-replay/check-collector.py) to exercise duplicate observations, interval boundaries, counter resets and read-only access. The recording label is operator-confirmed. Supply a fresh output filename for each condition. The rotating diagnostics retain selected frames and rolling controller percentiles only. Never combine overlapping summaries into a per-send p99. The helper labels all such evidence partial. Full acceptance requires underlying handoff timings or an equivalent complete non-overlapping measurement. Its parsing and ranking checks used eight existing reports with 276 distinct frames and repeated each report twice without double-counting.
