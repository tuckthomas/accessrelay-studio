# AccessRelay database integration checklist

The [original verification record](https://github.com/tuckthomas/accessrelay-studio/blob/38dbbda96809ea3819db41b348bf52b3223df411/.agents/plans/completed/database-integration/AccessRelay-Database-Integration-Checklist.md) preserves the exact Marketplace package names, file paths and commands used at the time.

**30 December 2026 · Contract revision 3 · Codex owns 1C–7E · Installed locally · 49 of 52 tasks complete · Release checks open**

Build one local SQLite database for searchable gameplay history, stream diagnostics and training metadata. A player should be able to find the last 50 graded shots for a profile, investigate hour four of a stream and open the corresponding clip without loading every historical record. Gameplay must continue if the database is unavailable.

## Current status

**Studio 1.9.0-beta.82, Timing add-on 2.2.17 and Autopilot 0.3.27 are installed locally.** Version 0.3.27 loads on the next Studio launch. The 29 December Open Court Athletics recording used 0.3.26. The [installed verification record](AccessRelay-Database-Local-Verification.md) supersedes the earlier staged status. Codex owns 1C through 7E and maintains this plan. Completed assignments retain their original owners.

| Scope | Result |
|---|---|
| SQLite and import | The installed host matched a copy of all 7,655 saved rows and the 5,407-row fixture. Zero differences in ordered keys, grading, sessions or review links. The [live import](AccessRelay-Database-Local-Verification.md#live-open-court-athletics-verification) matched all 7,655 original lines and all 324 sessions. |
| Stream, dashboard and catalog | [Stream timeline](AccessRelay-Database-Phase2-Codex.md), [recording catalog](AccessRelayStudio-Source/docs/development/database-catalog.md) and [controller and recording replay](AccessRelay-Database-Gameplay-Replay.md) passed their isolated checks. |
| Model comparison | [Six installed model workloads](AccessRelay-Database-Phase5-Installed.md) completed. No model switch or profile change. Recommendations default to observation. |
| Delivery and recovery | The publisher verified 904 files and both shortcuts. The original history and all 297 inventoried settings files matched. The [rollback drill](AccessRelay-Database-Recovery-Codex.md) preserved 8,686 database events. |
| Game tracking | [3.5](#phase-3b) passed the [recorded Open Run replay and simulated King of the Court transitions](AccessRelay-Database-Local-Verification.md#autopilot-0327-game-boundaries). Existing history was preserved. |
| Recorded games | [Theater and Theater 3v3](AccessRelay-Database-Local-Verification.md#theater-recording-audit-on-30-december) matched all 9 shots to SQLite. Both recordings were complete, with 55,869 video frames and zero reported missed inputs or frames. |
| Open checks | [7.2](#phase-7b) needs a successful full Dashboard startup and memory comparison. [2.6](#phase-2c) and [7.4](#phase-7c) need the same six matched live gameplay pairs. |

The local update was authorized after Studio closed. Installation checks used disposable data. The user subsequently opened Studio and a live recording was checked read-only. No Git commit, push or public release was made. The handoff log is chronological.

## Assignment board

The owner handles every task and supplies the exit evidence for that phase. Verification phases use separate reference calculations, fixtures or recovery exercises. Record their results separately from implementation. Select a phase to jump to its checklist.

| Phase | Sole owner | Deliverable | Task IDs | Requires | Status |
|---|---|---|---|---|---|
| [0A](#phase-0a) | Claude Code | Original contracts and file ownership | 0.1, 0.4 | — | Delivered |
| [0B](#phase-0b) | Codex | Runtime map and database-off baseline | 0.2 | — | Delivered |
| [0C](#phase-0c) | Gemini Neon | Independent fixture and expected results | 0.3 | [0A](#phase-0a) | Delivered |
| [0D](#phase-0d) | Codex | Review of revision 1 | 0.5 | [0A](#phase-0a), [0B](#phase-0b), [0C](#phase-0c) | Resolved in [0G](#phase-0g) |
| [0E](#phase-0e) | Claude Code | Contract corrections | 0.6 | [0D](#phase-0d) | Delivered |
| [0F](#phase-0f) | Gemini Neon | Revised fixture and expectations | 0.7 | [0E](#phase-0e) | Delivered |
| [0G](#phase-0g) | Codex | Independent retest and start decision | 0.8 | [0E](#phase-0e), [0F](#phase-0f) | Passed |
| [1A](#phase-1a) | Codex | SQLite service and host SDK | 1.1, 1.2, 1.3 | [0G](#phase-0g) | Delivered |
| [1B](#phase-1b) | Claude Code | Timing add-on schema and UI scope | 1.4 | [1A](#phase-1a) | Delivered |
| [1C](#phase-1c) | Codex | History API, import and recovery paths | 1.5, 1.6 | [1B](#phase-1b) | Implemented and tested |
| [1D](#phase-1d) | Codex | Independent import reconciliation | 1.7 | [1C](#phase-1c) | Passed |
| [1E](#phase-1e) | Codex | Cutover and recovery review | 1.8 | [1D](#phase-1d) | Isolated recovery passed |
| [2A](#phase-2a) | Codex | Stream timeline and vision storage | 2.1, 2.2, 2.3 | [1E](#phase-1e) | Implemented and tested |
| [2B](#phase-2b) | Codex | Retention and deletion controls | 2.4 | [2A](#phase-2a) | Implemented and tested |
| [2C](#phase-2c) | Codex | Timeline and performance verification | 2.5, 2.6 | [2B](#phase-2b) | Replay passed, live gameplay pending |
| [3A](#phase-3a) | Codex | Dashboard queries and exports | 3.1 | [1E](#phase-1e) | Implemented and tested |
| [3B](#phase-3b) | Codex | Shot dashboards, calibration and game events | 3.2, 3.3, 3.5 | [3A](#phase-3a) | Game boundary replay passed |
| [3C](#phase-3c) | Codex | Stream comparisons | 3.4 | [3B](#phase-3b), [2C](#phase-2c) | Replay passed |
| [3D](#phase-3d) | Codex | Dashboard and export reconciliation | 3.6 | [3C](#phase-3c) | Fixture and UI tests passed |
| [4A](#phase-4a) | Codex | Recording catalog and move reconciliation | 4.1, 4.2, 4.3 | [1E](#phase-1e) | Implemented and tested |
| [4B](#phase-4b) | Codex | Independent recording inventory | 4.4 | [4A](#phase-4a) | Inventory complete |
| [4C](#phase-4c) | Codex | Copy interruption and archive recovery | 4.5 | [4B](#phase-4b) | Passed |
| [5A](#phase-5a) | Codex | Dataset manifests and model benchmarks | 5.1, 5.2, 5.3 | [2C](#phase-2c), [4C](#phase-4c) | Benchmarked on installed runtime |
| [5B](#phase-5b) | Codex | Training and benchmark SDK queries | 5.4 | [5A](#phase-5a) | Implemented and tested |
| [5C](#phase-5c) | Codex | Dataset and benchmark review | 5.5 | [5B](#phase-5b) | Replay passed |
| [6A](#phase-6a) | Codex | Held-out recommendation analysis | 6.1, 6.2, 6.3 | [3D](#phase-3d), [5C](#phase-5c) | Offline evaluation tested |
| [6B](#phase-6b) | Codex | Recommendation controls | 6.4 | [6A](#phase-6a) | UI tests passed |
| [6C](#phase-6c) | Codex | Host validation and rollback replay | 6.5, 6.6 | [6B](#phase-6b) | Host checks passed |
| [6D](#phase-6d) | Codex | Independent settings verification | 6.7 | [6C](#phase-6c) | Disposable profile checks passed |
| [7A](#phase-7a) | Codex | Release scope and Marketplace packages | 7.1, 7.5 | [1E](#phase-1e), Scope | Packages verified locally |
| [7B](#phase-7b) | Codex | Independent scale measurements | 7.2 | [7A](#phase-7a) | Scale and Native Home passed, full Dashboard pending |
| [7C](#phase-7c) | Codex | Windows integration and disaster recovery | 7.3, 7.4 | [7A](#phase-7a) | Recovery passed, live gameplay pending |
| [7D](#phase-7d) | Codex | Authorized local delivery | 7.6 | [7B](#phase-7b), [7C](#phase-7c) | Installed and verified locally |
| [7E](#phase-7e) | Codex | Delivery review and closeout | 7.7 | [7D](#phase-7d) | Local review recorded, release pending |

### Release dependencies and sign-off

- **Sequencing** — Phase 0G approved revision 3. The 1D reference check and 1E recovery drill cover the same staged mapping. Parallel implementation and synthetic tests can proceed with live checks open. Acceptance still follows the dependencies on the board.
- **Recommendations** — Keep recommendations in observation mode for unknown game builds, models or revisions. Settings and audit tests use disposable profiles. Pending live measurements cannot be replaced by replay.
- **Delivery scope** — Public release requires 1E, 2C, 3D, 4C, 5C and 6D for the complete feature set, plus passing 7B and 7C on the same build. Repeat affected checks when inputs change. The user authorized local delivery with Studio closed. The 7D installation proceeded before full performance acceptance. That exception applies only to this Local installation. The open checks still block release sign-off.

- **Failed checks** — Resolve the defect, rerun the affected checks and retain the failure and retest evidence.

### File ownership and evidence

- Codex maintains the root plan, contracts, fixtures, host, plugins, packaging and verification from 1C onward. Preserve the separation between shared Studio code and game-specific Marketplace code.
- Check a task only when its evidence is available. Compare the implementation with independently derived expectations. Separate same-author verification from external review. Label fixtures, replay, benchmarks and live sessions separately. Leave unverified checks open.
- Preserve the approved identities and rules. Document any versioned contract change. Keep original history and profiles intact. Use disposable data for isolated verification. Local installation, publication and Git pushes are separate actions.
- Follow each repository’s `AGENTS.md` and the Studio UI guide for UI edits. Preserve unrelated work, profiles, installed add-ons and current timing values. Exclude private databases, raw logs, clips and identifiers from commits and handoffs. The current contract and fixture checks can run with Studio open.

## Installed candidate and release gates

29 December 2026 · Studio base `262b5e7` and Marketplace base `6017457` plus local changes · Runtime contract 34 · SQLite schema 3 · UI API 1

The [Local verification record](AccessRelay-Database-Local-Verification.md) identifies the installed binaries, measurements, package hashes and remaining checks. The earlier [Studio verification record](AccessRelayStudio-Source/docs/development/database-integration.md) contains host, engine, runtime, native provider and UI hashes, the complete cutover and recovery procedure, reproducible tests and the exact measurement populations. The [catalog record](AccessRelayStudio-Source/docs/development/database-catalog.md) includes physical and logical byte counts, discrepancy categories, model timings and manifest checks.

| Installed Marketplace package | Private assets + shared reference | SHA-256 of pack.json |
|---|---:|---|
| Timing add-on 2.2.17 | 44 + 1 | `D67893717C144A551AA6292E793DDFEE9A19471B47D38AB44D3AF22661DEDEB4` |
| Autopilot 0.3.27 | 17 + 1 | `12129F68EE69441A49B2195CEC0D9C4E9E69A61AA0529258A35B4DCF7D07C5BD` |

For the verification commands in the Studio record, set these paths from the Studio source checkout.

```powershell
$approvedDeclaration = (Get-Item '../scripts/database-contract/*-v1.json' -ErrorAction Stop).FullName
$historyPackage = (Get-Item '../AccessRelayMarketplace-Source/packages/*/2.2.17/pack.json' |
    Get-FileHash -Algorithm SHA256 | Where-Object Hash -eq 'D67893717C144A551AA6292E793DDFEE9A19471B47D38AB44D3AF22661DEDEB4').Path
$eventPackage = (Get-Item '../AccessRelayMarketplace-Source/packages/*/0.3.27/pack.json' |
    Get-FileHash -Algorithm SHA256 | Where-Object Hash -eq '12129F68EE69441A49B2195CEC0D9C4E9E69A61AA0529258A35B4DCF7D07C5BD').Path
if (!$historyPackage -or !$eventPackage) { throw 'Restore the archived package versions before replay.' }
```

| Final task | Decision and evidence |
|---|---|
| 2.6 | **Open.** The original replay and [Theater pair](AccessRelay-Database-Gameplay-Replay.md#theater-pair) each passed all 12 installed runs. Three live windows were checked, including [two more recorded games](AccessRelay-Database-Local-Verification.md#theater-recording-audit-on-30-december). All three had recording on and detailed history off. Live frame age, handoff, steady-state memory and recording overhead still need three matched ten-minute pairs in each recording condition. |
| 5.3 | **Complete.** [Installed CUDA results](AccessRelay-Database-Phase5-Installed.md) cover matched RTMO, hand and text inference, labels, latency, resources and drops. The hand and text probes had no positive matches on these crops. |
| 7.2 | **Open.** At 76,550 feedback rows the indexed p95 was 1.705 ms. Native Home and standalone WebView2 and Chrome each ran 20 pairs. The [integrated Dashboard](AccessRelay-Database-Local-Verification.md#remaining-acceptance-checks) again timed out on 30 December with no browser child. The separate composition probe failed with a fresh temporary profile. |
| 7.3 | **Passed.** [Clean installation, rollback, WAL backup and re-upgrade](AccessRelay-Database-Recovery-Codex.md) preserved all committed events and settings in isolated copies. |
| 7.4 | **Open.** Installed ownership, provider, test suites and offline recording replay passed. Live Autopilot and the timing add-on writes were verified. The new games showed zero scheduling misses and no rejected writes across 216,301 reported sends. Use the same paired live runs as 2.6 for sign-off. |
| 7.6 | **Complete.** The enrolled publisher verified all 904 files. Both shortcuts, 25 UI files and every asset in both add-ons matched. |
| 7.7 | **Complete for local delivery.** The [review](AccessRelay-Database-Local-Verification.md) records phases, exact versions, hashes, counts, exceptions and recovery. Public release remains pending. |

## Evidence behind the decision

The figures below describe the local assessment on 29 December 2026. Recount the actual input at import time. The two repository revisions observed during planning were Studio `324b342` and Marketplace `4ea2cd2`.

| Observation | Consequence |
|---|---|
| 42.25 MB of feedback, 7,353 records, 7,325 distinct attempts and 28 manual reviews | Store reviews separately and retain the link to the original attempt. |
| The host parses every line. The UI requests 5,000 rows before filtering. | 2,353 records, about 32%, and four profiles were outside the returned history. Apply the filter before the limit. |
| Xbox keeps 720 roughly ten-second intervals and six completed summaries until Studio exits. The previous log contained 1,393 stream samples. | Persist the full timeline across restarts. A rolling two-hour summary cannot explain the entire preceding four-hour session. |
| Vision rotates eight attempt reports. | Retain compact attempt evidence and link to detailed files while they exist. |
| 38 completed recording moves and 38 completed diagnostic moves contained 743 shot clips and 115.83 GB, 98.5% video. Local vision training data occupied another 39.29 GB. | Index files in place. Keep large media and raw training inputs external. |
| Of 76 waiting moves, 44 source folders were absent at their recorded paths. | Reconcile source, destination and availability before retrying. Missing paths alone do not establish data loss. |

### Retrieval benchmark

A temporary local .NET test returned the same 50 graded attempts for one profile and mode. Measurements cover warm backend retrieval and selection only. The indexed version selected the fields needed for the result. It did not deserialize every full record.

| Strategy | Median | Managed allocation per call | Timed runs |
|---|---:|---:|---:|
| Current JSONL scan, retain 5,000, select 50 | 317.93 ms | 172.06 MB | 7 |
| SQLite, read 5,000 JSON documents, select 50 | 237.02 ms | 136.62 MB | 7 |
| SQLite, indexed selection of 50 | 0.45 ms | 0.021 MB | 101 |

The measured improvement of about 700× applies to this query. Measure page rendering, startup, capture latency and storage growth separately. The main payoff comes from indexed fields, small result sets and persistent history. A separate database server adds deployment work without a current multi-user requirement.

## Storage design

Use `Microsoft.Data.Sqlite` in Studio's desktop host. The per-user location is `%LOCALAPPDATA%\AccessRelayStudio\Data\AccessRelay.db`, outside the replaceable installation and the Google Drive archive. Give verification runs a separate disposable root. Keep SQLite dependencies out of the engine, game packages and real-time control code.

| Logical tables | Definition owner | Minimum searchable fields |
|---|---|---|
| `Clocks`, clock anchors and `Connections` | Studio | Clock ID, frequency, monotonic anchor ticks, UTC anchor, connection ID, previous connection and end reason |
| `Sessions` | Studio | Session, parent connection, run, generation, UTC bounds, game, plugin, profile revision, mode key, build versions, configuration fingerprint |
| `StreamMetrics` | Studio | Connection, interval, elapsed time, FPS, RTT and source, jitter, decode, loss, repaired packets, longest gap, overruns |
| `StreamEvents` | Studio | Connection, timestamp, event type, outcome, retry count, duration, sanitized reason |
| `VisionMetrics` | Studio | Session, interval, provider, model, inference and frame age percentiles, confidence, drops, missed deadlines |
| `GameEvents` | Studio envelope, plugin payload | Session, plugin, event identity, kind, timestamp, version, evidence reference |
| `ShotAttempts` and `ShotReviews` | Timing add-on | Run, generation, receipt, profile, mode, shot type, timing, tempo, fill speed, backup reason, stream reference, outcome, review identity |
| `CalibrationHistory` | Plugin through Studio | Attempt, setting scope, old and new correction, saved or session-only status, reason, actor, reversal reference |
| `Recordings`, `RecordingFiles` and `MoveJobs` | Studio | Stable recording ID, session, path, clip offsets, size, existing checksum, availability, move state and verification |
| `TrainingSamples` and dataset membership | Studio with plugin labels | Sample, source clip or frame range, label origin, quality, dataset version, split, exclusions |
| `ModelBenchmarks` | Studio with plugin metrics | Model hash, hardware, provider, resolution, game, workload, dataset version, accuracy, latency percentiles and resource use |

**Files remain authoritative** for MP4s, BGRA frames, full diagnostic reports, frame and controller CSV traces, ONNX models, portable profile JSON and user preferences. Preserve export formats. Keep selected aggregates in SQLite and resolve heavy evidence on demand. Account credentials, renewal tokens, chat audio and raw screen text do not belong in analytics.

## Contracts and baseline · Critical

### Phase 0A

**Claude Code** — Original contracts and file ownership

- [x] **0.1** — Publish the host and plugin interface map, data dictionary, task boundaries and example requests for recording an event, fetching a page, aggregating a trend and opening evidence. Keep Studio game-neutral. Preserve `GameUiHost.apiVersion === 1` and the shared React instance.
- [x] **0.4** — Specify IDs, UTC timestamps, monotonic ticks and frequency, units, null semantics and schema versions. A connection can contain several gameplay sessions. Split session context on profile, mode or build changes. Define how to handle incomplete joins and clock changes.

**Exit evidence** — Provide examples, a versioned data dictionary and a single writer for each shared file. The review in 0D found issues in revision 1.

### Phase 0B

**Codex** — Runtime map and database-off baseline

- [x] **0.2** — Trace capture, feedback, session, movement and shutdown calls. Mark every thread where database, file or network waits are prohibited. Establish disabled-feature baselines for startup, frame age, inference, input handoff, missed deadlines and memory.

**Exit evidence** — Record thread boundaries, hardware, measurements and missing coverage. Keep Native Home and Dashboard timings separate.

### Phase 0C

**Gemini Neon** — Independent fixture and expected results

- [x] **0.3** — Build a sanitized fixture and expected results independently of the implementation. Cover reviews, repeated receipt numbers across runs, profile changes, missing modes, stream gaps, null measurements and moved clips. Include more than 5,000 events and one four-hour timeline.

**Exit evidence** — Provide a reproducible manifest and independent results. Verify the frozen 0B measurements against the underlying reports.

### Phase 0D

**Codex** — Review of revision 1

- [x] **0.5** — Review the contracts against both checkouts. Demonstrate one event flowing through a test double into a filtered page. Record test hardware, comparable workloads, numeric regression limits and measurement method before implementation. Use a proposed warm p95 target of 10 ms for the indexed 50-shot read at 10× history. Require zero database waits on control or capture threads.

**Exit evidence** — The [review](AccessRelay-Database-Phase0-Codex.md) records the test-double result, both repository revisions, numeric budgets and decision. Both runs had the same 10 failures. Follow 0E–0G for correction and retest.

### Phase 0E

**Claude Code** — Contract corrections

- [x] **0.6** — Resolve plugin and evidence isolation, hidden detail paths, missing event metadata and session filters. Define nullable import fields, clock anchors, missing-start joins and error reasons. Reconcile the six coordinator decisions, the performance limits and the legacy tie-order comparison. Increment the contract revision and update the dictionary, examples and verifier together.

**Exit evidence** — Publish a new revision with a change log covering every 0D finding and the six design decisions. Include executable examples and the corrected verifier. [Revision 2](AccessRelay-Database-Phase0-Contracts.md#what-changed-in-revision-2) resolved every 0D finding. Reopened after 0G and delivered as [revision 3](AccessRelay-Database-Phase0-Contracts.md#what-changed-in-revision-3), which resolves both 0G findings. The independent decision belongs to 0G.

### Phase 0F

**Gemini Neon** — Revised fixture and expectations

- [x] **0.7** — Build expectations without importing the reference implementation. Cover 222 attempt-only sessions, null tempo, an attempt with a known connection but missing start ticks, three clock anchors, confidence samples, tied timestamps and the agreed refusal reasons. Include isolation cases for two plugins with identical local IDs.

**Exit evidence** — Deliver the matching manifest, independent counts, representative keys and reproducible commands. Show the expected differences from revision 1. The revision 2 fixture was delivered and Codex verified it. Revision 3 added [shot-feedback-import-rev3.jsonl](scripts/database-fixture/data/shot-feedback-import-rev3.jsonl) (34 lines covering unusable keys, same-run receipt 0, literal `3.0`, and malformed saved times) and [evidence-lifecycle.json](scripts/database-fixture/data/evidence-lifecycle.json) (4 scenarios), keeping all 6 prior data files unchanged across 9 manifest digests. Verified independently and accepted in 0G; see [Gemini Neon's handoff](AccessRelay-Database-Phase0-Gemini.md).

### Phase 0G

**Codex** — Independent retest and start decision

- [x] **0.8** — Bind the independent checks to the new signatures. Rebuild the isolated C# example, check the frozen baseline, run the combined fixture verifier and rerun all 26 review cases or their direct equivalents. Verify the filtered page, clock and payload boundaries, scopes and hidden fields. Record the revisions, commands, results and remaining limitations.

**Exit evidence** — Record a pass against both checkouts before 1A can start. On failure, list the remaining cases and reopen the affected upstream phases. The retest of revision 2 passed 32 of 34 checks and reopened 0E and 0F. On revision 3, all 37 checks in [review-database-phase0.mjs](scripts/review-database-phase0.mjs) passed twice (including `Asia/Kolkata` time zone), with 21/21 contract checks passing on both the 5,407-row fixture and 7,540 read-only saved rows against Studio `262b5e7` and Marketplace `6017457` (both clean). **Phase 1A is cleared to start.** Dashboard database-off startup baseline remains open. See [Codex's 0G decision](AccessRelay-Database-Phase0-Codex.md#phase-0g-independent-retest-of-revision-3).

## SQLite foundation, plugin SDK and shot import · Critical

### Phase 1A

**Codex** — SQLite service and host SDK

- [x] **1.1** — Add the provider and native Windows dependency. Verify packaged loading. Create the per-user store, enable WAL, enforce foreign keys on each connection and serialize schema upgrades. Test a fresh install, interrupted upgrade, a second Studio process and an unsupported newer database. Expose the approved optional history contracts in the SDK and verify the disabled fallback for existing plugins.
- [x] **1.2** — Implement a bounded nonblocking producer queue, one background writer, batched transactions, short read operations, bounded contention retries and shutdown draining. Keep checkpoints and maintenance off capture, controller and UI threads. Expose backlog, dropped samples, write failures and recovery status.
- [x] **1.3** — Prioritize attempts, reviews and setting changes over periodic counters. Coalesce expendable metrics first. Preserve recoverable source events for retry and surface any unrecoverable gap. Test queue saturation, read-only storage, disk full, locked files and abrupt termination without interrupting gameplay.

**Exit evidence** — Demonstrate packaged native loading, upgrade safety, bounded offers, visible failures and recovery. Publish the host SDK surface needed by 1B.

### Phase 1B

**Claude Code** — Timing add-on schema and UI scope

- [x] **1.4** — Define the timing add-on's typed fields, versioned mappings and grading rules in Marketplace. Keep manual reviews linked without increasing the attempt count. Distinguish proposed, applied, persisted and failed timing changes. Bind history requests to the plugin displayed in Studio and preserve UI API 1 and shared React.

**Exit evidence** — Supply a versioned Marketplace mapping, examples for attempts and reviews, and a host UI wrapper that binds the displayed plugin.

### Phase 1C

**Codex** — History API, import and recovery paths

- [x] **1.5** — Implement typed, plugin-scoped write, query, aggregate and export operations. Use parameterized queries, cursor pagination and deterministic ordering. Index profile, mode and time, plus session and event identity. Restrict plugin access to approved fields and operations. Do not expose a raw SQL command to the UI. Enforce host scope on detail and evidence, including file opening. Provide the feature switch, recovery journal and replay path for 1E.
- [x] **1.6** — Import the current `ShotFeedbackHistory.jsonl` once with a resumable checkpoint and input fingerprint. Reconcile records appended during import. Apply the identity and fallback rules accepted in 0G. The 0D recommendation uses plugin, run and receipt for attempt identity, generation for session changes and a content-derived key for incomplete rows. Keep separate review IDs and split imported sessions on attempts only. Report malformed lines and unresolved fields without inventing values.

**Exit evidence** — Run the mapping through a packaged host. Provide indexed query plans, isolation tests, resumable import evidence, recovery commands and a reversible cutover candidate.

### Phase 1D

**Codex** — Independent import reconciliation

- [x] **1.7** — Independently compare counts, individual keys, review links, per-mode totals and latest 50 results. Repeat import twice and interrupt once. Verify that old entries with unknown mode stay unclassified and that all source rows are accounted for.

**Exit evidence** — Produce a reconciliation report with line dispositions, mismatched IDs, totals and ordered keys for each run. Report unresolved differences.

### Phase 1E

**Codex** — Cutover and recovery review

- [x] **1.8** — Independently review cutover and recovery. Keep original inputs untouched. Test an isolated backup and restore, parity reads, a feature-off path and replay of subsequent events without duplicates. Verify a bounded recovery journal for failed writes and JSONL export. Document the cutover to SQLite as the query source and system of record for new history. Retire the temporary comparison mode through the feature switch only after parity and recovery pass.

**Exit evidence** — Record whether the host passes restore, rollback and parity checks. Require the independent reconciliation and unchanged profiles, timing and gameplay before accepting the foundation.

## Stream and vision history · Critical

### Phase 2A

**Codex** — Stream timeline and vision storage

- [x] **2.1** — Persist every existing approximately ten-second Xbox measurement with connection settings, duration and a warm-up marker. Keep the in-memory window for live decisions. Distinguish missing values from zero and counter resets from packet loss.
- [x] **2.2** — Record connection start, renewal attempts, keepalive outcomes, retries, stalls, recovery, reconnects and termination. Store sanitized reason codes. Keep the existing retry policy unchanged. Close interrupted sessions explicitly on the next launch.
- [x] **2.3** — Aggregate vision and controller timing outside frame callbacks. Link each attempt to its contemporaneous stream sample, model selection and capture context. Preserve measurement age and identify stale samples. Keep raw per-frame traces in files. Provide host support for the retention, preview and clear operations used in 2B.

**Exit evidence** — Reconstruct one disconnect sequence and expose interval data, gap markers and the host operations needed for retention controls.

### Phase 2B

**Codex** — Retention and deletion controls

- [x] **2.4** — Define retention and deletion controls for detailed samples, summaries and events, including a storage budget and a preview of what expires. Respect existing diagnostic preferences. Test disable, clear, retention expiry and restart. Prevent cleared data from returning through reimport.

**Exit evidence** — Show the storage budget, expiry preview, preference handling, clear and restart behavior on disposable data.

### Phase 2C

**Codex** — Timeline and performance verification

- [x] **2.5** — Replay four hours at ten-second intervals. Account for all 1,440 scheduled intervals, including warm-up and any explicitly missing observations. Confirm the first hour remains queryable after restart and after seven later sessions. Compare interval totals, percentiles and events with the fixture.
- [ ] **2.6** — Compare matched telemetry-on and telemetry-off runs against 0D budgets using the 0B baseline. Report frame age, handoff p95/p99, CPU, allocations, write backlog, dropped records and database growth per hour. Check that sustained writes and checkpointing do not stall gameplay.

**Exit evidence** — Reconcile the full timeline, repeat retention checks and report costs against the 0B baseline and 0D limits. Label replayed causes separately from live observations. [Installed replay evidence](AccessRelay-Database-Gameplay-Replay.md) covers the offline portion. Live acceptance remains open.

## Dashboards, calibration history and game analytics · High

### Phase 3A

**Codex** — Dashboard queries and exports

- [x] **3.1** — Implement filter-first queries and aggregates for dates, session, profile, game, mode, build and settings. Return small projections for dashboard cards. Fetch individual detail on demand. Support cancellation, consistent pagination and complete filtered exports.

**Exit evidence** — Provide query plans and bounded results for filtered pages, aggregates and exports, including empty and superseded requests.

### Phase 3B

**Codex** — Shot dashboards, calibration and game events

- [x] **3.2** — Replace the 5,000-entry UI request with scoped reads. Show last 10, 25 and 50 graded shots, session and daily trends, clean sample counts, grade distributions, early/late bias and confidence. Merge live results once. Preserve the existing definitions of graded, green and clean.
- [x] **3.3** — Add a correction timeline showing changes, reviews, scope and save outcomes. Compare equivalent samples before and after a change or game update. Preserve one shared timing correction per mode. Shot type and movement are analysis dimensions.
- [x] **3.5** — Define Autopilot events for location, possession, turnovers, attempts, makes, game duration, challenge progress and VC. Show only supported metrics. Require observed scoring or rewards for makes and VC. Keep timing grades separate from baskets made. **[Retested in 0.3.27](AccessRelay-Database-Local-Verification.md#autopilot-0327-game-boundaries).** Separate Open Run restarts, King of the Court losses and continuing games after wins. Ignore flicker and menu retries.

**Exit evidence** — Demonstrate access to older profiles, correction history and supported game metrics. Include keyboard navigation and accessibility checks.

### Phase 3C

**Codex** — Stream comparisons

- [x] **3.4** — Add a stream comparison view for settings, FPS, RTT, jitter, decode gaps, dropped frames, disconnects and recovery. Link events to shots and available diagnostic evidence. Identify gaps in coverage and avoid attributing causes from timing alone.

**Exit evidence** — Demonstrate one cross-session comparison with linked shot evidence and one with missing measurements.

### Phase 3D

**Codex** — Dashboard and export reconciliation

- [x] **3.6** — Reconcile UI totals and exports against independent calculations. Exercise old profiles beyond the original limit, daylight-saving boundaries, repeated reviews, empty filters, partial sessions and missing evidence. Check last-50 latency and full page render time separately.

**Exit evidence** — Verify the selected population, visible totals, filtered exports, historical reach and separate backend and render timings.

## Recording catalog and diagnostic links · High

### Phase 4A

**Codex** — Recording catalog and move reconciliation

- [x] **4.1** — Inventory existing recording manifests, diagnostic manifests, move history and active roots. Link recordings, segments, shots and reports by stable identity and offsets. Keep uncertain historical matches unresolved. Allow a clip to exist without a full-game recording.
- [x] **4.2** — Register create, finalize, move and delete events. Replace routine full rescans with incremental updates plus bounded reconciliation on startup, reconnect or explicit refresh. Display local, archived, offline, partial and missing states separately.
- [x] **4.3** — Reconcile outstanding moves against source and destination evidence. Keep a single authoritative move journal during transition. Preserve file verification, retry, cancellation and the pause during gameplay. Never treat a database commit alone as proof of a successful copy.

**Exit evidence** — Demonstrate searchable recordings, working clip links and a single move journal. Leave unresolved user files untouched.

### Phase 4B

**Codex** — Independent recording inventory

- [x] **4.4** — Produce a read-only discrepancy report for orphaned manifests, duplicate IDs, inaccessible archives, partial transfers, stale paths and missing evidence. Report physical bytes separately from logical references.

**Exit evidence** — Return reconciled counts, logical and physical byte totals, remaining exceptions and the evidence for each classification.

### Phase 4C

**Codex** — Copy interruption and archive recovery

- [x] **4.5** — Interrupt a fixture copy before verification, after verification and during finalization. Reopen with the archive unavailable, reconnect and retry. Prove the only verified copy survives and that existing capture, review and training tools can still open the files.

**Exit evidence** — Verify the inventory against disposable copies and document recovery across all interruption points, including offline archive access.

## Training datasets and model benchmarks · Medium

### Phase 5A

**Codex** — Dataset manifests and model benchmarks

- [x] **5.1** — Index source recordings, clip boundaries, frame ranges, input traces, labels, label origin, quality flags and model predictions. Track revisions and exclusions. Keep manual labels distinguishable from model-generated labels.
- [x] **5.2** — Build reproducible dataset manifests for the timing add-on and Autopilot. Select failures, uncertain predictions and underrepresented conditions. Separate training, validation and held-out data by source session and group overlapping clips together.
- [x] **5.3** — Compare available RTMO variants and plugin models on matched workloads. Record hardware, runtime, provider, resolution, preprocessing, warm-up, model hash, accuracy, p50/p95/p99 latency, resource use and dropped frames. Distinguish isolated inference from gameplay workload cost.

**Exit evidence** — Deliver a reproducible dataset with provenance and a hardware-specific comparison including sample counts, error rates and runtime costs. [Installed comparison](AccessRelay-Database-Phase5-Installed.md) and [staged comparison](AccessRelay-Database-Phase5-Models.md) use the same model, frame and label digests.

### Phase 5B

**Codex** — Training and benchmark SDK queries

- [x] **5.4** — Expose manifest and benchmark queries through Studio's SDK. Retain file-based training and export entry points. Keep the live database local. Preserve global model selection and per-game overrides until an explicit change is applied.

**Exit evidence** — Demonstrate retrieval of the manifest and comparable benchmark rows without changing model selection or breaking file-based workflows.

### Phase 5C

**Codex** — Dataset and benchmark review

- [x] **5.5** — Rebuild one dataset from its manifest, check for split leakage and duplicate clips, verify label provenance and compare two benchmark records. Confirm an unavailable source produces an actionable report without silently changing the dataset.

**Exit evidence** — Rebuild the dataset, compare the SDK results against source manifests and record the leakage, provenance and missing-source decisions.

## Evidence-based optimization · Medium

### Phase 6A

**Codex** — Held-out recommendation analysis

- [x] **6.1** — Test associations among fill speed, stream conditions, backup timing, correction changes and graded results within comparable builds, profiles and modes. Separate contested attempts and ambiguous outcomes. Report sample sizes and uncertainty.
- [x] **6.2** — Evaluate Autopilot shooting zones, turnovers, possession outcomes and progress rates. Forecast challenge completion and VC per hour only with verified observations and elapsed play time. Identify missing inputs explicitly.
- [x] **6.3** — Define minimum sample size, improvement threshold, regression threshold and cooldown before evaluating held-out sessions. Check for drift after game, plugin or model updates. Include a no-change result when evidence is weak.

**Exit evidence** — Freeze thresholds before evaluating held-out results. Provide supporting samples, exclusions, uncertainty and a no-change case.

### Phase 6B

**Codex** — Recommendation controls

- [x] **6.4** — Show recommendations with supporting sessions, expected change, exclusions and an undo action. Start in observation mode. Treat automatic application and automatic rollback as separate opt-in controls for the new recommendations.

**Exit evidence** — Demonstrate observation mode, independent opt-ins, supporting evidence and reversal controls with inert examples.

### Phase 6C

**Codex** — Host validation and rollback replay

- [x] **6.5** — Use existing host validation and settings persistence for accepted changes. Record old and new values, scope and reason. Reject stale recommendations. Reverse only the affected change and protect later manual edits. Keep database reads outside the live timing loop.
- [x] **6.6** — Replay improvement, regression, insufficient evidence, a changed profile and a newer manual correction. Confirm observation mode changes no settings and a permitted rollback restores the intended value exactly.

**Exit evidence** — Verify the recommendations and controls against the host. Provide a change history and before-and-after values for each replay case.

### Phase 6D

**Codex** — Independent settings verification

- [x] **6.7** — Independently compare the settings and audit records from 6C with expected values before and after a permitted rollback. Confirm stale actions remain disabled, a later manual edit survives and observation mode leaves existing Auto-Tune behavior unchanged.

**Exit evidence** — Reproduce the host results using disposable profiles. Record exact reversals, preserved manual edits and unchanged defaults.

## Integration, recovery and local delivery · Release

### Phase 7A

**Codex** — Release scope and Marketplace packages

- [x] **7.1** — Reconcile interface revisions, package versions, dependencies and open blockers across both repositories. Document data ownership, retention, clear/export, backup, restore and the exact cutover sequence. Identify the last recoverable state.
- [x] **7.5** — Complete the Marketplace build, test, package and validation sequence for each affected plugin. Verify UI host compatibility, updated package metadata, catalog hashes and game ownership. Include the validated package list and hashes in the candidate manifest.

**Exit evidence** — Identify the exact included phase IDs and revisions, package list, ownership checks, outstanding issues and rollback instructions.

### Phase 7B

**Codex** — Independent scale measurements

- [ ] **7.2** — Run independent scale tests at current volume and 10× history. Compare identical result keys, cold and warm reads, page rendering, startup, memory, database growth and writer backlog. Publish median and p95 results with workload, hardware and run counts.

**Exit evidence** — Publish comparison results and a budget decision for the exact candidate and included workloads. [Scale, render and startup results](AccessRelay-Database-Local-Verification.md#scale-and-startup) cover all available measurements. Full Studio Dashboard launch remains open.

### Phase 7C

**Codex** — Windows integration and disaster recovery

- [x] **7.3** — Test clean installation, upgrade, restart, locked database, disk exhaustion, corrupt test copy, missing plugin, disabled history and restored backup. Use a consistent SQLite backup with WAL active. Exercise rollback on isolated data and verify all committed events and current profiles survive.
- [ ] **7.4** — On the accepted cutover candidate, confirm that temporary comparison mode is disabled. Run the Studio ownership check, relevant .NET verification suites, Windows recording and runtime checks, UI tests and guardrails. Verify provider libraries in the isolated candidate output. Compare gameplay overhead against the 0D budget with recording both enabled and disabled.

**Exit evidence** — Produce recovery evidence, suite results and a compatibility check of the packaged plugins against the candidate. Use isolated data for fault tests. [Recovery passed](AccessRelay-Database-Recovery-Codex.md). The [live workload](AccessRelay-Database-Gameplay-Replay.md#live-checks-still-required) remains open.

### Phase 7D

**Codex** — Authorized local delivery

- [x] **7.6** — Integrate the complete working tree, including other current edits. During an authorized local delivery, run the enrolled Studio publisher after the last edit, then verify the installed Local channel, provider libraries, shortcuts, UI assets and add-ons. Recheck if concurrent edits invalidate the build.

**Exit evidence** — Match measurements and recovery evidence to the final candidate before delivery. Record installed versions, provider loading, shortcuts and add-on verification. The [installed receipt and verification](AccessRelay-Database-Local-Verification.md#local-delivery) cover this authorized local update.

### Phase 7E

**Codex** — Delivery review and closeout

- [x] **7.7** — Review evidence from both repositories, reconcile all counts and blockers and record the exact delivered phase IDs. Keep pending live checks open. Separate local delivery from any Git push or public release.

**Exit evidence** — Record the scope, independently checked evidence, verified restore, exceptions, open live checks and final decision for this delivery. [Local delivery reviewed](AccessRelay-Database-Local-Verification.md). Tasks 2.6, 7.2 and 7.4 remain open.

## Implementation references

Paths below are relative to the two checkouts. The integration record links the implemented components, test commands and recovery procedure.

| Area | Existing files |
|---|---|
| Studio feedback and plugin contracts | `Desktop/DesktopVisionService.cs`, `Core/VisionGamePlugin.cs`, `Core/InstalledGamePlugins.cs`, `docs/extensions/installed-game-plugins.md` |
| Studio streaming | `RemotePlay/XboxRemoteConnection.cs`, `RemotePlay/XboxStreamSession.cs`, `Desktop/DesktopStreamTuning.cs`, `Core/DirectStreamMetrics.cs`, `Core/StreamTelemetry.cs` |
| Studio evidence and retention | `Vision/VisionSession.cs`, `Vision/VisionDiagnosticRecorder.cs`, `Diagnostics/DiagnosticStore.cs` |
| Studio recording management | `Desktop/DesktopGameRecording.cs`, `Desktop/DesktopRecordingFolders.cs`, `Vision/GameRecorder.cs`, `Vision/RecordingMover.cs` |
| Marketplace Timing add-on | Feedback session, `ui/Performance.tsx`, `ui/TimingFeedback.tsx`, `training/` |
| Marketplace Autopilot | Progress store, `docs/Autopilot-ML.md`, `training/` |

Short Studio source paths use the prefix `AccessRelayStudio-Source/src/AccessRelayStudio/`. The Studio documentation and Marketplace paths start at their respective repository roots.

### Verification commands for implementation owners

Run the following from `AccessRelayStudio-Source` for applicable changes. Use the affected verification suites in addition to these checks.

```powershell
python tools/architecture/check_game_ownership.py
dotnet run --project src/AccessRelayStudio/Verification/Verification.csproj -c Release
node tools/ui/generate-tokens.mjs --check
```

For each edited plugin UI, run `node build-ui.mjs` and then `pnpm exec vitest run` in that plugin directory. After resolving the archived paths above, run the following from `AccessRelayMarketplace-Source`.

```powershell
$pluginId = (Get-Content -LiteralPath $historyPackage -Raw | ConvertFrom-Json).id
python tools/package_plugin.py $pluginId --sdk ../AccessRelayStudio-Source
python tools/validate.py
```

Only phase 7D uses the delivery commands below. Run them from the enrolled `AccessRelayStudio-Source` checkout during an authorized local delivery.

```powershell
./scripts/Publish-Beta.ps1 -Local
./scripts/Publish-Beta.ps1 -VerifyLocal
```

## Handoff log

The assignment board tracks current status. Append dated results here using the full phase ID. Keep failed reviews in the record when a later revision passes.

| Date | Phase | Result | Evidence |
|---|---|---|---|
| 29 Dec 2026 | 0A | Revision 1 delivered | [Contracts and file assignments](AccessRelay-Database-Phase0-Contracts.md) and [contract verifier](scripts/verify-database-contract.mjs). Studio `262b5e7`, Marketplace `6017457`. The initial comparison covered 7,433 saved rows. |
| 29 Dec 2026 | 0B | Baseline delivered | [Runtime map and measurements](AccessRelay-Database-Phase0-Codex.md) and [baseline verifier](scripts/verify-database-phase0.mjs). Six Native Home launches. Dashboard readiness remains unmeasured after three isolated attempts. |
| 29 Dec 2026 | 0C | Fixture delivered, baseline independently reproduced | [Fixture handoff](AccessRelay-Database-Phase0-Gemini.md), [manifest](scripts/database-fixture/data/manifest.json) and [verifier](scripts/database-fixture/verify-fixture.mjs). 5,367 attempts, 40 reviews and four hours of telemetry. |
| 29 Dec 2026 | 0D | Revision 1 failed, resolved in 0G | [Review and performance limits](AccessRelay-Database-Phase0-Codex.md) and [independent checker](scripts/review-database-phase0.mjs). Both runs produced 16 passes and 10 failures. C# and TypeScript agreed on 7,479 saved records in the later read-only comparison. Implementation awaits 0G. |
| 29 Dec 2026 | 0E | Revision 2 delivered, not yet independently checked | [Change log, limits and handoff](AccessRelay-Database-Phase0-Contracts.md#what-changed-in-revision-2) and [contract verifier](scripts/verify-database-contract.mjs). Studio `262b5e7`, Marketplace `6017457`, both unchanged. The verifier passes on the 0C fixture and on 7,502 saved rows. Codex's unchanged checker passes 22 of 26. The other four wait for 0F and for new signatures in 0G. |
| 29 Dec 2026 | 0F | Revision 2 fixture delivered and verified by Codex | [Fixture handoff](AccessRelay-Database-Phase0-Gemini.md), [manifest](scripts/database-fixture/data/manifest.json) and [verifier](scripts/database-fixture/verify-fixture.mjs). 222 sessions, three clock anchors, two add-ons with the same IDs and the agreed refusal reasons. |
| 29 Dec 2026 | 0G | Revision 2 failed, resolved by revision 3 | [Retest and decision](AccessRelay-Database-Phase0-Codex.md#phase-0g-independent-retest-of-revision-2) and [independent checker](scripts/review-database-phase0.mjs). 32 of 34 checks passed, including all ten from 0D. A leftover link could open a clip, and the two ID builders disagreed on six inputs. |
| 29 Dec 2026 | 0E | Revision 3 delivered, not yet independently checked | [Change log and handoff](AccessRelay-Database-Phase0-Contracts.md#what-changed-in-revision-3) and [contract verifier](scripts/verify-database-contract.mjs). Studio `262b5e7`, Marketplace `6017457`, both unchanged. The verifier passes on the 0F fixture and on 7,529 saved rows. Codex's unchanged checker passes 33 of 34. The last check waits for the 0F manifest. |
| 29 Dec 2026 | 0F | Revision 3 fixture delivered and verified | [Fixture handoff](AccessRelay-Database-Phase0-Gemini.md), [manifest](scripts/database-fixture/data/manifest.json) and [verifier](scripts/database-fixture/verify-fixture.mjs). All 9 manifest digests verified (`contractRevision: 3`). Added `shot-feedback-import-rev3.jsonl` (34 lines: unusable run/receipt keys, same-run receipt `0`, literal `3.0`, malformed saved times) and `evidence-lifecycle.json` (4 scenarios); all 6 prior data files unchanged. |
| 29 Dec 2026 | 0G | Passed on revision 3; Phase 1A cleared to start | [Retest and decision](AccessRelay-Database-Phase0-Codex.md#phase-0g-independent-retest-of-revision-3) and [independent checker](scripts/review-database-phase0.mjs). 37 of 37 checks passed twice (including `Asia/Kolkata` time zone); 21/21 contract checks passed on both the 5,407-row fixture and 7,540 read-only saved rows. Studio `262b5e7`, Marketplace `6017457`, both clean. Dashboard database-off baseline remains open. |
| 29 Dec 2026 | 1A | Delivered by Codex, staged and not installed | [Handoff and evidence](AccessRelayStudio-Source/docs/development/database-phase-1a.md) and [plugin instructions](AccessRelayStudio-Source/docs/extensions/installed-game-plugins.md#optional-history-runtime-contract-34). Studio `262b5e7` with local changes, Marketplace `6017457`. Codex reports 41 of 41 packaged checks twice, 52 regression passes and a contract 33 add-on that still loads. These are synthetic tests. Live gameplay, startup and memory comparisons are still open, and so is the Dashboard database-off baseline from 0B. Existing history is untouched. |
| 29 Dec 2026 | 1B | Delivered, checked in 1C and 1D | Handoff, examples and limits, saved examples and checker. Studio `262b5e7` and Marketplace `6017457`, both with local changes. The timing add-on's declaration equals contract revision 3 and gives the expected counts on the 0F fixture and on 7,600 saved rows. The unpublished 2.2.17 package loads in the staged 1A SDK. History requests are bound to the add-on on screen. Not tested in a live game. Marketplace validation stays stopped until 7A publishes 2.2.17. |
| 29 Dec 2026 | 1C–7E | Reassigned to Codex | All remaining work and plan maintenance transferred at the user’s request. Prior results and owners retained. |
| 29 Dec 2026 | 1C, 1D, 1E | Implemented and checked on isolated data | Both add-ons loaded. The Marketplace history guide records the 1B decisions. [Independent reconciliation](scripts/reconcile-database-history.mjs) matched 7,603 attempts, 30 reviews, 324 sessions, 4,433 unclassified attempts and zero orphans. Another line arrived after the snapshot. The 5,407-row fixture matched 5,367 attempts, 40 reviews and one orphan. Backup, restore, stale clear refusal and replay passed. |
| 29 Dec 2026 | 2A, 2B, 2C, 3C | Replay passed, 2.6 open | [Stream checks](AccessRelay-Database-Phase2-Codex.md) covered 1,435 observations and five gaps, all 360 first-hour intervals after seven later sessions, restart, retention and clear. The staged run repeated 18 checks and three synthetic pairs. |
| 29 Dec 2026 | 3A, 3B, 3D | Indexed reads, export and UI checked | The plugin fixture reconciled 220 historical attempts, 192 graded, both daylight-saving transitions and ordered top 50. The focused Analytics render was 466 ms in jsdom with synthetic replies and 3,099 ms under concurrent load. Controller histograms remain live-only. |
| 29 Dec 2026 | 4A, 4B, 4C | Catalog and media tests passed | The read-only audit found 152 jobs, 44 waiting without a source, five missing evidence references and one size discrepancy. Those categories overlap. No live moves or repairs ran. All 11 synthetic videos decoded after transfer. |
| 29 Dec 2026 | 5A, 5B, 5C | Manifest checks passed, 5.3 open | The final package passed all 18 catalog checks. Independent calculations checked 70 local members, 43 timing add-on members in 27 source groups and an exact 924-step Autopilot replay. No duplicate IDs or cross-split groups. |
| 29 Dec 2026 | 6A, 6B, 6C, 6D | Offline tests passed | The game-specific tests cover evidence selection, held-out results, no change and regression. Fifteen host checks covered scope, cooldown, opt-ins, persistence, exact reversal and protection of later edits. A separate SQL assertion checked the linked audit entries in a disposable database. No live recommendation was applied. |
| 29 Dec 2026 | 7A, 7B, 7C | Isolated candidate only | All 11 packages validated. Timing add-on passed 124 UI tests, Autopilot passed 14 and both passed core verification. Studio passed 52 core, 296 UI and seven browser checks. Early UI timeouts were rerun with longer waits. Warm median / p95 for 50 results was 2.745 / 5.641 ms at 7,634 rows and 2.312 / 6.163 ms at 76,340. Both used the profile and mode index. All 260 ordered comparisons passed. |
| 29 Dec 2026 | 7D, 7E | Deferred | The current Local installation remains unchanged. Read-only verification reported it behind the working tree. No installation, commit, remote push or release. |
| 29 Dec 2026 | 5A | 5.3 completed | Matched [installed model comparison](AccessRelay-Database-Phase5-Installed.md) on 180 frames per workload and six runners. All scheduled frames processed. Model selection unchanged. |
| 29 Dec 2026 | 2C, 7B, 7C | Replay and scale passed, 2.6, 7.2 and 7.4 open | [Final verification](AccessRelay-Database-Local-Verification.md) matched all 7,655 saved and 5,407 fixture lines. All 300 ordered scale comparisons passed. Native Home and standalone rendering each ran 20 matched pairs. The full Dashboard failed before navigation. [Twelve installed replay runs](AccessRelay-Database-Gameplay-Replay.md) passed. Live Xbox performance remains unmeasured. |
| 29 Dec 2026 | 7C | 7.3 passed | [Upgrade and rollback](AccessRelay-Database-Recovery-Codex.md) restored all 898 prior files and two protected inputs. The WAL backup, restore and re-upgrade preserved 8,686 events. All 31 copied profile and settings files matched. |
| 29 Dec 2026 | 7D, 7E | 7.6 installed, 7.7 local review complete | After the user closed Studio, the Local publisher verified 904 files against 1,148 paths. Timing add-on 2.2.17 and Autopilot 0.3.26 are installed. Both shortcuts, 297 settings files and the source history were preserved. [Local delivery record](AccessRelay-Database-Local-Verification.md). No commit, push or public release. |
| 29 Dec 2026 | 7B–7E | Rechecked after concurrent verification-window updates | Final Studio fingerprint `3A7B8570BD61`, host `7231EC359D51`. All 904 files, 144 host checks, both imports, 300 ordered scale results, 12 replay arms and the recovery drill passed again. Native Home met the measured limits across 20 serial pairs. The embedded Dashboard timed out with history off. No live measurements claimed. |
| 29 Dec 2026 | 1D, 2C, 7C | Live import passed, one recording observed | [First ten minutes of Open Court Athletics](AccessRelay-Database-Local-Verification.md#live-open-court-athletics-verification). All 7,655 original rows matched. 19 diagnostic attempts matched live SQLite rows, 13 Autopilot makes and 35,704 video frames were observed. Detailed stream history was off. The paired performance checks remain open. |
| 29 Dec 2026 | 3B | 3.5 reopened | Score and grade reset in the same video. Autopilot grouped all 13 confirmed threes under one game ID. Two start markers preceded the first shot and no end marker separated the games. No live data changed. |
| 29 Dec 2026 | 3B | 3.5 replay passed | Autopilot 0.3.27 separated two games in 540 frames from the saved Open Court Athletics recording. Simulated Street Kings continuations, loss, score flicker and menu retries passed. Installed beside 0.3.26. Live activation deferred to the next launch. |
| 30 Dec 2026 | 2C, 7B, 7C | Two recorded games verified, Dashboard control still blocked | [Theater captures](AccessRelay-Database-Local-Verification.md#theater-recording-audit-on-30-december) matched nine clips and all nine grades and outcomes. Neither recording lasted ten minutes. Studio launched in isolation but the Dashboard never reported content. No timed-out launch was scored. |
| 30 Dec 2026 | 2C, 7C | [Theater replay passed](AccessRelay-Database-Gameplay-Replay.md#theater-pair) | Corrected the replay to use each receipt’s effective timing. Six matched offline pairs covered 3,109,920 sends, 2,052 completed releases and 223,896 recorded frames. No late anchors, dropped frames or lost events. Six live pairs still required. |
