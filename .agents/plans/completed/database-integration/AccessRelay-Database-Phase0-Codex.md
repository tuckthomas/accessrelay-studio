# AccessRelay database integration — Codex Phase 0 handoff

The [original verification record](https://github.com/tuckthomas/accessrelay-studio/blob/38dbbda96809ea3819db41b348bf52b3223df411/.agents/plans/completed/database-integration/AccessRelay-Database-Phase0-Codex.md) preserves the exact Marketplace package names, file paths and commands used at the time.

**29 December 2026 · Phase 0G passed · Contract revision 3 approved · Phase 1A ready**

Keep persistence outside the controller, release, capture and transport callbacks. The most pressing existing hazards are a full history scan on the desktop command path and synchronous JSONL appends inside the feedback lock. Neither path should gain a synchronous SQLite call.

| Task | Evidence | Next owner |
|---|---|---|
| 0.2 | Runtime map, six successful Native Home launches, a gameplay snapshot and eight CPU/GPU benchmark results | Gemini Neon independently verified the frozen measurements. |
| 0.5 | [Independent review of revision 1](#task-05-independent-review-of-revision-1) | All ten original findings passed on revision 2. |
| 0.8 | [Independent retest of revision 3](#phase-0g-independent-retest-of-revision-3) | All 37 checks passed. Codex owns Phase 1A. |

**Scope.** The reviews used source inspection, read-only history access, isolated C# builds and in-memory tests. Studio remained undisturbed. Neither production checkout changed.

## Phase 0G independent retest of revision 3

**PASS · 29 December 2026 · Task 0.8 complete. Phase 1A is cleared to start.** Both revision 2 findings are resolved. The [revised contract](AccessRelay-Database-Phase0-Contracts.md#what-changed-in-revision-3) agrees with [Gemini Neon’s 0F handoff](AccessRelay-Database-Phase0-Gemini.md) and [revision 3 manifest](scripts/database-fixture/data/manifest.json). The review covered Studio `262b5e7` and Marketplace `6017457`. Both checkouts were clean.

| Evidence | Verified result |
|---|---|
| Fixture and baseline | Deterministic regeneration, sanitization, all nine manifest digests, the frozen 0.2 replay and the independent baseline comparison passed. The isolated C# build reported zero warnings and zero errors. |
| Contract verifier | 21 checks passed on the 5,407-row fixture and 21 on the read-only saved history. C# and TypeScript agreed on all IDs, segment totals, 118 additional input lines and the classification of 65,536 single-character run IDs. |
| Independent review | The original 34 checks passed. The [checker](scripts/review-database-phase0.mjs) now also tests the revision 3 import file, review timestamps during the repeated daylight-saving hour and the evidence lifecycle. **37 of 37 passed twice**, including a repeat with the checker’s time zone set to Asia/Kolkata. |
| Historical retrieval | The fixture yielded 5,367 attempts, 40 reviews, 222 sessions and 4,908 graded attempts. The P1 query returned 50 of 192 matches beyond the legacy window. Equal timestamps sorted by sequence 362 before 361. |
| Installed history | The read-only snapshot contained 7,540 records, including 7,510 attempts and 30 reviews. No ID collisions or additions on replay. Marketplace agreed on 6,268 graded, 4,033 green and 3,027 clean attempts. Live totals may increase. |

### Revision 3 decisions

- [x] **Accept early links with an existing-parent check.** All four [evidence scenarios](scripts/database-fixture/data/evidence-lifecycle.json) passed. A link was invisible until its row existed. Removing the in-memory parent while preserving the link blocked listing and opening for both callers. A valid sibling clip and Studio’s own recording remained accessible to their owners.
- [x] **Accept the shared key rule and exact-line fallback.** The two ID builders now agree on whitespace-only runs and nonpositive receipts. The [34-line import fixture](scripts/database-fixture/data/shot-feedback-import-rev3.jsonl) produced 29 unique rows, two duplicates, three malformed timestamps and zero conflicts. The 13 fallback attempts and 11 fallback reviews created no extra sessions. All 11 fallback reviews had null attempt links. Distinct receipt-zero lines survived, the literal `3.0` matched `3`, and the maximum safe receipt was preserved.
- [x] **Require explicit time zone offsets on saved timestamps.** Both languages rejected absent offsets, 30 February and hour 24. The two occurrences of 01:30 at the autumn time change produced different UTC IDs. Equivalent offsets produced the same ID, with fractions truncated to milliseconds.

**Handoff.** Claude Code can enter the 0F delivery and this 0G pass in the [shared checklist](AccessRelay-Database-Integration-Checklist.md), retaining both earlier decisions. Codex owns 1A, tasks 1.1–1.3. This decision covers the contracts and examples. Production SQLite implementation, live latency, durability and recovery tests remain ahead. Dashboard startup still needs a successful matched database-off baseline.

### Reproduce the 0G review with Studio running

Run from the workspace root with Node 25.2.1, .NET SDK 10.0.303 and PowerShell 7.6.9 or compatible versions. The final command calls `pwsh` to check the compiled C# ID builders against TypeScript. The build targets only the standalone example.

```powershell
$build = './.verification/database-phase0-20261229/review0G-r3-final/build'
$dll = "$build/bin/HistoryContract/release/HistoryContract.dll"
dotnet build ./scripts/database-contract/csharp/HistoryContract.csproj -c Release --artifacts-path $build -p:NuGetAudit=false --nologo
node ./scripts/database-fixture/verify-fixture.mjs --check-baseline
node ./scripts/verify-database-phase0.mjs --replay ./.verification/database-phase0-20261229/baseline.json
node ./scripts/verify-database-contract.mjs --history ./scripts/database-fixture/data/shot-feedback-history.jsonl --csharp $dll
node ./scripts/review-database-phase0.mjs $dll
```

For the optional saved-history comparison, use `--history ./AccessRelayStudio/Run/ShotFeedbackHistory.jsonl` in the contract verifier command. Keep raw player data local.

## Phase 0G independent retest of revision 2

**Historical decision — Changes required on revision 2.** The original 26 checks passed. Six of eight additional checks passed. Both cases below reproduced in the reference store and passed on revision 3. No files were opened by the clip tests.

### Findings for 0E

| Priority | Finding and reproduction | Acceptance test |
|---|---|---|
| High | **A dangling evidence link is enough to open a clip.** In a new store, the attempt detail request returns `badRequest`. After linking the fixture clip to that absent attempt, lookup lists one item and opening reports `ready` with `opened: true`. In reference.ts, `link`, `evidenceFor` and `open` rely on the link map. The open request requires a row owned by the caller. This models a stale link after history is cleared. Ordinary cross-plugin isolation passed. | Reject or ignore links without a parent. Resolve both listing and opening against an existing row with the same owner and ID. A dangling link must yield no items and `badRequest` with reason `evidenceId` on open. Preserve access to valid linked evidence and the independent recording catalog. |
| High | **The two ID builders disagree on six inputs.** For both attempts and reviews, TypeScript accepts a whitespace-only run with receipt 1, and receipts 0 and −1 with a valid run. HistoryContract.cs rejects all six in `HistoryIds.Key`. The TypeScript `hasKey` check also controls import and session grouping. The same malformed line could be assigned a different identity by the two implementations. | Require a nonblank run and a positive receipt in the shared numeric range for live IDs. Specify the legacy disposition for invalid keys, including whether the exact-line fallback applies. Keep both builders, import and session assignment consistent. Valid and empty-string controls already agree. |

### Verified evidence

| Check | Result |
|---|---|
| Inputs | Studio `262b5e7` and Marketplace `6017457`. Both checkouts clean. [Contract revision 2](AccessRelay-Database-Phase0-Contracts.md), [0F handoff](AccessRelay-Database-Phase0-Gemini.md) and [manifest](scripts/database-fixture/data/manifest.json) matched. Deterministic regeneration and all seven listed file digests passed. |
| Baselines and build | Both baseline verifiers passed. The isolated C# example built with zero warnings and errors. No Studio launch, closure, publisher run or production database was needed. |
| Fixture | The combined verifier passed on 5,407 rows. The independent checker reproduced 5,367 attempts, 40 reviews, 222 sessions, 4,908 graded attempts and 50 of 192 results on the older profile. The tied pair appeared in sequence order 362 then 361. No live insert moved an open page. |
| Read-only history comparison | At the time of the read, C# and TypeScript matched on 7,527 IDs and all segment counts across 7,498 attempts and 29 reviews. The current UI agreed on 6,258 graded, 4,028 green and 3,023 clean attempts. No ID collisions. The live file can grow. |
| Revised examples | The two clocks retained three anchors. Shifts of ±500 ms left the anchor unchanged and ±501 ms required a new one. The 65,536-byte UTF-8 payload queued and the 65,537-byte payload was rejected and counted. All seven stream joins, 3,205 confidence samples, absent clocks and hidden-path refusals matched. |
| Checklist | The 34 phases each have one owner. All 52 task IDs occur once in the phase checklists and match the assignment board. All named dependencies precede their consumers. The board still lists 0F as next, although the delivered fixture was verified here. |

**Four additions accepted.** The checker verified removal of `rawText` from stored and returned attempts and reviews, duplicate handling when only discarded text changes, owner-specific calibration and game rows, chronological group bounds and a distinct rejection count. These are checks of the reference behavior. The production writer and bridge remain future work.

**Both measurement additions accepted.** Compare matched database-off runs first. If variation exceeds a limit, record the affected comparison as inconclusive. A successful database-off Dashboard run is required before measuring that surface. Keep the 20 matched warm pairs for an acceptance decision. Native Home cannot establish Dashboard startup or memory performance. The indexed 50-shot target remains warm p95 ≤ 10 ms at 73,530 entries, with zero database waits on control or capture threads.

Claude Code delivered both corrections in 0E. Gemini Neon supplied the corresponding independent cases in 0F. The [revision 3 decision](#phase-0g-independent-retest-of-revision-3) supersedes this result.

## Runtime and ownership map

These paths start at `AccessRelayStudio-Source/src/AccessRelayStudio/` unless marked Marketplace. The map follows Studio `262b5e7`. Marketplace advanced from `f64c301` with staged changes to `6017457` during measurement. The movement and persistence paths were rechecked after the merge and the timing add-on example passed again. The verification work left both source checkouts untouched.

**Rule for new instrumentation.** A producer may update a counter or offer a small immutable value to a bounded queue without waiting. Never wait on a database, file, network, queue capacity, worker completion or UI dispatch from a latency-sensitive path. Leave existing device and transport operations in place. A background task can still be latency-sensitive.

| Execution context | Current route | Allowed handoff and prohibited waits |
|---|---|---|
| Input poller | `StudioRuntime.RunPoller` → `ControllerOutputArbiter.Sample` → `WriteTracedOutputLocked` → `WriteOutputLocked` | Under `_sync`, retain only counters and receipt identity. No logging, queries, serialization or new blocking locks. Never let a full queue delay input. |
| Release timer | `Core/ReleaseScheduler.Run` → `GetReleaseDeadline` / `AdvanceReleaseDeadline` → `AdvanceVisionDeadlineLocked` → output | Keep the timer and final spin free of telemetry work. Read completed receipts later. Never wait for persistence before a release, cancel or neutral output. |
| Xbox controller transport | `GStreamerPeer.OutputLease.TryWriteSampled` → `Output/XboxStreamControllerOutput.TryWrite` → `IXboxInputChannel.TrySend`. Rust provides a separate output lease. | This is on the direct call path. Use the existing counter window after the fact. No new HTTP, file or database work inside the peer, channel or timing locks. Missing backend metrics stay null. |
| Video arrival and window capture | `Vision/DecodedStreamCapture` subscribes to frame and texture publication. `RemotePlayCapture.FrameArrived` and `WindowGameVideo.Capture` receive free-running window frames. | Pass sequence, source generation and monotonic ticks only. Never retain frame leases, buffers or GPU handles for analytics. No readback for storage. |
| Vision worker | `DesktopVisionService` starts `VisionSession.StartDirect` or `Start`. The dedicated `Run` thread takes frames, observes telemetry, invokes the predictor, calls `SubmitVisionPrediction` and records `VisionPerformanceBuffer` samples. | Read aggregate snapshots on a lower-priority consumer. Avoid database calls during frame acquisition, pose selection, inference or prediction submission. Preserve the eight-file diagnostic rotation. |
| Movement and Autopilot | `VisionPoseWorker.OfferOverlay` → worker `Infer` → `VisionMovement` / `VisionAutopilot` observation. `VisionHudOcrWorker.Run` supplies HUD updates. The poller consumes the latest result through `Poll` and `Apply`. | Keep movement and shot pose identities distinct. Record observed game events separately from proposed actions. Never await storage in an observation, action, hold or poll. Reject results from a retired run. |
| Feedback and review | `LiveFeedbackOcr.RunAsync` → `HandleOcrFeedback` → Marketplace feedback session `Evaluate` or `ReviewLast` → host validation, settings save, diagnostic feedback and `RecordOcrEntryLocked`. | Capture the actual applied and persisted outcomes under `_ocrGate`. Offer an owned copy without blocking. Preserve immediate in-memory feedback. Move history I/O off the lock. A review gets a distinct ID linked to its attempt. |
| Connection and watchdog | `DesktopXboxRemotePlay` → `XboxPlaybackOwner.ConnectAsync` → `XboxRemoteConnection.RunAsync`. Ten-second reports call `Measurements.Add`. Session checks use `CheckSessionAsync` and `XboxHomeService.RequestAsync`. | Emit interval and sanitized retry/renewal events without delaying media checks. Only the existing session worker owns network retries. Preserve first-interval metadata before the summary skips warm-up. Never persist tokens, HTTP bodies or raw trace lines. |
| Recording and training | `GameRecorder.Offer*` → recording thread. `ShotClipRecording`, `VisionDiagnosticRecorder` and `VisionTrainingRecorder` have independent consumers. | Offers, controller trace taps and capture callbacks must return promptly. File workers own media I/O. Publish stable IDs and finalization outcomes after files close. No SQLite transaction spans encoding or file writes. |
| Archive movement | `DesktopRecordingFolders.Tick` → `AddNewAsync` → `SavedRecordingsAsync` → `RecordingMover.RunAsync` → copy, verify, commit, cleanup. | The mover owns file and remote-drive waits. Its current `Save` rewrites the move list under a lock. Persist transitions on the worker without holding UI or database locks across transfers. Validate the destination before source cleanup. |
| Desktop and plugin UI | `DesktopWindow.xaml.cs` routes `vision.*` to `DesktopVisionService.InvokeAsync`. `feedbackHistoryRead` scans all lines synchronously. Marketplace `ui/Performance.tsx` requests a 5,000-entry tail before filtering. | Dispatch bounded, cancellable queries off the UI thread. Keep the live 100-entry view responsive. Discard stale responses after a context change. Never wait for history on startup, Stop All or profile selection. |
| Stop, disconnect and exit | `StopAllAsync`, `XboxPlaybackOwner.Stop` / `FinishAsync`, `RememberStream`, `VisionSession.Stop` / `Dispose`, `DesktopWindow.CloseAsync` and `StudioRuntime.DisposeAsync`. | Neutralize output first. Cancel producers and respect existing completion boundaries. Accept terminal events through recorder and connection completion. Drain the writer asynchronously outside runtime locks, with a timeout and a recoverable incomplete marker. Stop All must not shut down storage needed for the next session. |

**Marketplace persistence.** `AutopilotPlugin.CreateAutopilotSession` passes `_store.Save` into `NbaLiveAutopilotSession`. Its `ObserveHud` invokes `_persist` synchronously on the HUD worker after updating progress. Avoid adding database work to that call. Keep settings and progress saves separate from new event logging. The Lockdown Defender tracker runs `Analyze` from the movement observer and must return without a persistence dependency.

**Writer boundary.** Studio owns the provider, migrations and recovery. Keep core contracts independent of SQLite. Sample coalescing is acceptable for periodic counters if drops are counted. Attempts, reviews and settings outcomes need explicit delivery or a visible gap. Allocate a separate priority queue and use a worker-owned recovery journal. A process crash before the first durable write can still lose a queued event. Revision 1 acknowledges a row at transaction commit. The immediate queue response confirms only admission.

## Baselines with database integration absent

**Environment.** Windows x64 build 26300, AMD Ryzen 7 3800X, 8 cores and 16 logical processors, 31.91 GiB visible RAM, RTX 2070 with 8 GiB VRAM and driver 610.88. Installed Studio reports `1.9.0-beta.82+330676ac8dadf336ae334d55c9fd00efdc4441fe`. The installed version string differs from the source revision. The snapshot records the host DLL digest for comparability. Rebaseline the candidate build with collection disabled before judging changes.

### Startup and memory — fresh isolated measurements

The existing DesktopBenchmarks runner used a clean verification root, passive content detection, no keyboard input and no Xbox connection. Order 0 seeded the fixture. Each later run started a fresh process with the same data directory. Times are from the launch request to Native Home content. The measure excludes cold-boot and interactive Dashboard timing.

| Metric | Observed |
|---|---:|
| First Native Home launch | 2,882.98 ms |
| Five subsequent launches, in order | 1,888.87 / 1,915.32 / 2,582.10 / 2,724.62 / 2,208.74 ms |
| Median warm startup | 2,208.74 ms |
| Median per-launch peak private working set | 39.72 MiB |
| Median per-launch peak private commit | 152.14 MiB |
| Median warm-run shutdown | 314.21 ms |
| Residual processes from six launches | 0 |

**Dashboard coverage is open.** Two isolated full-interface attempts exited before content and one timed out. No browser child was recorded by the runner. The traced attempt recorded WebView initialization but no ready Dashboard. No failure time was used as a readiness score. Obtain a successful, matched Dashboard run before evaluating Dashboard startup or memory. Native Home excludes WebView memory.

### Gameplay — previously recorded session

The paired snapshot at 18:46:59 EST on 29 December used 2560 × 1440 capture, meter geometry and no training capture. Measurement generation 16 covered 3,137.20 seconds, 112,217 processed frames, 12 replaced captures and 124 decisions. The latest eight files overlap, so only the latest paired snapshot contributes. Rolling windows differ from generation totals.

| Signal | Window | Median | p95 | p99 |
|---|---:|---:|---:|---:|
| Capture to vision start | 2,048 frames | 1.6382 ms | 3.5375 ms | 4.3145 ms |
| Vision processing | 2,048 frames | 1.1915 ms | 7.5177 ms | 12.5886 ms |
| Capture readback | 2,048 frames | 1.5270 ms | 3.3987 ms | 4.0770 ms |
| Local controller send | 256 accepted writes | 0.0160 ms | 0.0416 ms | Unavailable |
| Physical sample through local send | Latest stage interval | 0.0361 ms | Unavailable | Unavailable |

- **Deadlines.** Zero missed deadlines and 13 automated releases in this generation. The last 2,048 frames contained zero timed decisions. The 16.67 ms decision-budget overrun rate is therefore unknown. Never turn an empty denominator into a pass.
- **Controller.** 1,031,926 accepted writes and zero rejected at the snapshot. Poll and release lock acquisition p99 measured 0.0028 ms and 0.0009 ms respectively. Handoff measures local delivery, excluding console acknowledgment.
- **Memory.** The vision worker allocated 2,439,046,208 bytes cumulatively in the rolling window. This measures allocation churn. Use process measurements above for resident memory at launch. Steady-state gameplay memory needs paired sampling in Phase 2.

### Pose inference — existing benchmark replay

`VisionSession.cs` sets the predictor's inference field to zero and assigns signal cost to preprocessing. The zero cannot represent pose inference. The separate installed RTMO reports use 60 replay frames at 1280 × 720, 10 warm-ups and 180 timed observations per model and provider. `RtmoBenchmark.Measure` includes crop preparation, inference, decoding and coordinate mapping. Model startup and disk reads are excluded.

| Model | CUDA median | CUDA p95 | CPU median | CPU p95 |
|---|---:|---:|---:|---:|
| RTMO-t | 20.75 ms | 35.88 ms | 64.51 ms | 93.76 ms |
| RTMO-s | 27.77 ms | 43.04 ms | 188.80 ms | 239.04 ms |
| RTMO-m | 40.78 ms | 56.81 ms | 370.48 ms | 455.65 ms |
| RTMO-l | 61.37 ms | 72.83 ms | 663.16 ms | 764.46 ms |

## Performance budget for task 0.5

Codex recommends the following limits for implementation. Keep the 10× scale fixed at 73,530 records from the frozen baseline even as live history grows. SQLite timing remains unmeasured. Compare enabled and disabled runs of the **same candidate binary**, hardware, provider, content, settings and recording state. Alternate order. Keep recording-on and recording-off results separate. Use nearest-rank percentiles on underlying observations. Never combine overlapping windows as independent samples.

| Check | Proposed acceptance rule |
|---|---|
| Gameplay isolation | Zero database waits, synchronous persistence calls or queue-capacity waits introduced on critical paths. Zero extra missed releases or rejected controller writes in matched replay. |
| Frame age and vision processing | For each metric, p95 increase ≤ 0.25 ms and p99 increase ≤ 0.50 ms. Compare at least three matched 10-minute pairs with actual decision frames. |
| Local input handoff | Send p95 increase ≤ 0.010 ms. Instrument p99 separately and limit its increase to 0.020 ms. Require at least 10,000 writes per arm. |
| Pose replay | For each matched model and provider, p95 increase ≤ 5%. Use identical frame bytes and model hashes, 10 warm-ups and at least 180 measured calls per arm. |
| Startup and memory | At least 20 matched warm pairs per surface. Median content increase ≤ 100 ms and p95 increase ≤ 200 ms. Median launch peak private working set increase ≤ 16 MiB. Compare steady-state private commit after 10 minutes with a 32 MiB increase limit. |
| Indexed history | At 73,530 feedback records, p95 ≤ 10 ms for 50 matching graded attempts after 10 warm-ups and 100 measured queries on an open local connection. Verify keys and order independently. Measure UI rendering separately. |
| Overload and recovery | No silent loss of acknowledged attempts or reviews. Count all drops and retries. Writer drain budget ≤ 2 seconds after producer shutdown, with recovery on the next launch. Check disk full, held write lock, unavailable archive and abrupt exit using disposable data. |

## Task 0.5 independent review of revision 1

**Historical decision — Changes required on revision 1.** The independent checker passed 16 of 26 checks on 29 December 2026. All ten failures in this section were resolved in revision 2. See the [current decision](#phase-0g-independent-retest-of-revision-3).

### What passed

| Workload | Evidence |
|---|---|
| Fixture and baseline | The manifest revision and all six file digests matched. Independent fixture regeneration, raw baseline checks and the frozen 0.2 replay passed. No new startup timings were collected. |
| Saved history, read once for comparison | 7,479 entries at review time, including 7,451 attempts and 28 reviews. No ID collisions or additions on replay. C# and TypeScript agreed on IDs and segment counts. Marketplace agreed on 6,221 graded, 4,001 green and 3,005 clean. Five of 25 groups required rows beyond the current UI window. Live totals can change. |
| Event to filtered page | Offered the 5,407 fixture events to `ReferenceStore.record` twice. The second pass added zero rows and reported 5,407 duplicates, zero conflicts. A `historyPage` request for graded P1 shots in `rec` returned 50 of 192, with a next cursor. The newest event was `attempt/a0000000000000000000000000000004/79` and the 50th ended in `/24`. No P1 attempt appears in the last 5,000 entries. |
| Ordering and aggregates | All 4,908 graded IDs across 12 groups matched the declared ordering. The C# check independently matched all 5,407 IDs and segment counts. The fixture includes 5,367 attempts, 40 reviews, 1,225 greens and 2,941 clean attempts. Later inserts left the open page sequence unchanged. Null versus zero, ping fallback, 23/25-hour days and 167/169-hour weeks passed. |
| Import and evidence examples | The edge-file simulation kept seven attempts, two reviews and the first version of the conflict. It identified two exact repeats, two content-derived IDs, two malformed lines and one blank line. Four vision windows, seven calibration rows, moved clips and file counts reconciled. The recording inventory accounts for 238,555,136 physical bytes and 292,558,848 logical bytes. |
| Timeline and queue | The four-hour fixture retained 1,435 of 1,440 intervals. Five gaps, counter totals, RTT percentiles and both drift probes reconciled. The C# example used `TryWrite` and reported 150 queued, 4,900 lost events and 4,950 dropped samples under saturation. Its average-time check cannot establish a per-call bound. |

**Separate verifier failure.** The coordinator’s combined fixture run stops at `verify-database-contract.mjs` in the newest-50 comparison. Only two positions differ. Marketplace `Performance.tsx` sorts equal UTC values in insertion order, 361 then 362. Revision 1 correctly returns 362 then 361. The independent check also split this pair across two pages and confirmed no omission or repeat. Keep the sequence rule. Compare membership and grading with Marketplace, then apply the contract’s secondary key to expected IDs before checking order. Keep a test for the legacy difference.

### Ten failed checks and required decisions

| Checks | Reproduction and finding | Change for the next revision |
|---|---|---|
| 1–2 · Plugin isolation | Two plugins sharing a table definition and local ID produced two rows on a one-plugin query. With separate definitions, both received the same two clips. `select` compares table objects, and `link` and `evidenceFor` key by ID alone. | Scope page, aggregate, link and evidence lookup to the host-bound plugin. Recheck ownership on open. Include the caller scope in the opening path, which currently accepts only an evidence ID and action. Test both shared and separate definitions. |
| 3 · Hidden paths | `detail` returned both hidden `MoveJobs.source` and `target` through the original payload. The normal page projection cannot protect this response. | Restrict public detail to approved fields across the row, payload and reviews, or deny detail for internal tables. Keep the unmodified private payload inside Studio. Test all three hidden path fields, including `folder`. |
| 4–5 · Event metadata | A populated session disappeared from detail. A page filtering on the declared `sessionId` returned `badRequest`. `record` copies only ID, sequence and UTC from the event and `refusal` skips shared fields. | Preserve session ID, clock ID, ticks and payload version. Use the common field dictionary for permitted filters and projections. Verify that two otherwise similar attempts in different sessions stay separate. |
| 6 · Imported values | The dictionary requires `runId`, `receiptId` and `tempo` even though the edge fixture and fallback IDs allow missing keys. Both null-tempo examples agree with Marketplace grading. | Document nullable legacy values. Keep strict validation for newly produced IDs. Use the original line without its line ending for the declared content fallback. Preserve null tempo. Both examples are green, only the timing shot is clean. |
| 7–8 · Clock storage | Three anchors map to just two unique `Clocks.clockId` keys. `Sessions.clockId` is mandatory even for imports with no identifiable clock. | Store process clocks once, with append-only anchors keyed by clock ID and anchor ticks. Allow unknown clocks on imported sessions. Demonstrate recovery of all three anchors without rewriting old times. |
| 9 · Missing start | Six of seven join probes matched. With a known connection but missing start ticks and clock, `joinStream` returned `noConnection` where the fixture expects `gap`. | Reserve `noConnection` for an absent connection. Return `gap` for insufficient timing, a different clock or a missing interval on a known connection. Do not substitute capture time. Expect three matches, three gaps and one absent connection. |
| 10 · Refusal reasons | All four refusal states agreed. An invalid zone and mismatched cursor returned `timeZone` and `after` where the fixture expects `Mars/Olympus` and `cursorMismatch`. | Publish stable reason values. Recommend the existing field names `timeZone` and `after`. Align the independent expectations with the published rule. |

### Answers to the six coordinator questions

1. **Attempt identity accepted.** Namespace by plugin and use `attempt/<runId>/<receiptId>`. The arbiter initializes one run GUID and only increments its receipt counter. 1,376 saved entries lack generation. Retain generation for session changes and reconcile task 1.6. Store reviews separately and report any conflicting same-millisecond ID.
2. **Clocks and connections accepted with changes.** Support multiple sessions per connection, a new connection on reconnect and window capture without a connection. Preserve each anchor and never subtract ticks across clocks. See checks 7–9.
3. **Bridge exemption narrowed.** Exempt exactly `historyPage`, `historyAggregate`, `historyDetail` and `historyEvidence` from foreground signaling and full snapshot publication on both success and error. Keep `historyEvidenceOpen` an explicit foreground action. The host must bind the plugin of the displayed page. Preserve UI API 1 and shared React. Runtime 33 is current and 34 is available.
4. **Soft review link accepted.** Preserve orphans and link late reviews to the original attempt. Only attempts create imported sessions, in receipt order within a run. That gives **222 sessions**. Counting reviews gives 223 in receipt order or 259 in file order. Neither mixed count should drive acceptance. Never reopen a session when a profile changes back.
5. **Payload and clock thresholds accepted as initial limits.** Accept up to 65,536 UTF-8 bytes, reject and count 65,537. Keep serialization off control and capture threads. Write a fresh anchor when absolute drift exceeds 500 ms in either direction. Exactly ±500 ms stays on the existing anchor. The 300 ms and 1,250 ms examples exercise the proposal. Boundary checks belong in the next verifier.
6. **Confidence aggregation accepted.** Compute nearest-rank p50 from valid observations in each non-overlapping interval and record the valid sample count. Use null when none were observed. A no-model predictor gets null inference time. An interval without decisions gets null decision-overrun metrics. Avoid summing overlapping snapshots or lifetime counters.

The 0D handoff was completed through 0E, 0F and 0G. The checker now targets the revised contract. Use the [current reproduction steps](#reproduce-the-0g-review-with-studio-running).

## Reproduce the 0.2 baseline

Run from the project root with Node 25.2.1 or a compatible Node release supporting TypeScript stripping. The replay command reads a sanitized snapshot and the current source helpers. It does not launch Studio. Keep the snapshot because the installed attempt reports rotate.

```powershell
node --check ./scripts/verify-database-phase0.mjs
node ./scripts/verify-database-phase0.mjs --smoke
node ./scripts/verify-database-phase0.mjs --replay ./.verification/database-phase0-20261229/baseline.json
```

The original runner was `AccessRelayStudio-Source/tools/desktop/Benchmarks/bin/Release/net10.0-windows10.0.26100.0/DesktopBenchmarks.exe`. Run from a fresh measurement directory, using absolute paths for the installed executable and a fresh fixture directory. Use `--studio <exe> --fixture <folder> --profile clean --label baseline --native-home --scenario db-off-native --order <0..5> --content-only`. Omit `--native-home` and use scenario `db-off` for separate full-interface attempts. Exclude traces and failed launches from timing comparisons.

The original raw runner reports are under `.verification/database-phase0-20261229/artifacts/benchmarks/runs/`. The verifier's `--capture <new.json>` reads these startup reports, the latest paired `Diagnostics/Vision/attempt-*.json` and `InstalledPacks/.shared/vision/benchmark-{Cpu,Cuda}.json` from the installed app. It refuses to overwrite existing snapshots. For a new launch series, pass its separate runner report folder as the optional final argument after the new JSON filename.
