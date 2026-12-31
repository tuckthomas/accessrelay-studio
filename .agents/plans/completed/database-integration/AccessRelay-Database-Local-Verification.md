# AccessRelay database verification for the installed Local build

The [original verification record](https://github.com/tuckthomas/accessrelay-studio/blob/38dbbda96809ea3819db41b348bf52b3223df411/.agents/plans/completed/database-integration/AccessRelay-Database-Local-Verification.md) preserves the exact Marketplace package names, file paths and commands used at the time.

30 December 2026 · Windows x64 · Studio 1.9.0-beta.82 · Runtime contract 34 · SQLite schema 3 · UI API 1

**Local installation verified. Release acceptance remains open.** [Task 3.5 passed its regression replay in Autopilot 0.3.27](#autopilot-0327-game-boundaries). The original live session used 0.3.26. The installed code covers 1A–1E, 2A–2C, 3A–3D, 4A–4C, 5A–5C, 6A–6D and the packages in 7A. Of the final seven checklist tasks, 5.3, 7.3, 7.6 and 7.7 have the required evidence. Tasks 2.6 and 7.4 share a live gameplay requirement. Task 7.2 lacks the integrated Dashboard startup and memory comparison. Earlier staged numbers in the [Studio record](AccessRelayStudio-Source/docs/development/database-integration.md) describe a prior build.

## Local delivery

The user closed Studio and authorized completion. The enrolled Local publisher ran on the complete Studio working tree. Both compatible add-ons were installed from Marketplace. Two concurrent updates changed how background verification windows stay hidden. The final Local receipt, add-ons, source fingerprint, database and rollback were checked again after those updates. Verification used isolated profiles. The normal desktop session remained closed during installation. The user then launched Studio for gameplay. No commit, Git push, branch switch, public release or remote upload was performed.

- Studio base `262b5e7` and Marketplace base `6017457` include local working changes. The initial publisher run checked 327 compiled source documents and 1,148 paths, updated 50 files and retained 374 files from the newer .NET runtime. The final verification checked all 904 files against 1,148 paths. The enrollment and Local channel were preserved. Both desktop and taskbar shortcuts retain their original hashes and resolve to the same enrolled executable without arguments.
- All 25 generated UI files matched installed hashes. The installer also retained three older JavaScript chunks outside this receipt. None of the current UI files references them. The ownership audit and render tests used only receipt files. No user files were removed.
- Timing add-on 2.2.17 has 44 private assets and one shared reference. Autopilot 0.3.26 has 17 private assets and one shared reference. Both installed manifests matched the built versions. All referenced private and shared files passed SHA-256 checks.
- All 297 previously inventoried settings and profile files and the original shot history were byte-identical after installation. The previous 898-file payload, receipt, settings hash inventory and original history snapshot are retained privately in `.verification/database-final/before/`. The inventory records settings hashes only.
- No process, user or machine override for `ACCESSRELAY_HISTORY` was present at verification. The default path opens `%LOCALAPPDATA%\AccessRelayStudio\Data\AccessRelay.db` and imports saved feedback when the add-on registers. The [live import](#live-open-court-athletics-verification) completed with zero mismatches. No benchmark database was substituted. Detailed stream collection defaults off. Diagnostics require consent. Recommendations default to observation. No model, timing, profile or opt-in was changed.

| Identity | SHA-256 |
|---|---|
| Studio working tree | `3A7B8570BD61835539727ECAE535A1E8635EE829185CC164C018CA17B82399D2` |
| AccessRelayStudio.dll | `7231EC359D5175A40C04FD4A8D12D5B82A21DB50F06562906799662E4834CC64` |
| AccessRelayStudio.Engine.dll | `759A3E4EDEC57BD309A241B977BEB33FF1D58E6BDEF017E0CDBFE03837E14932` |
| AccessRelayStudio.Runtime.dll | `E30E54563BABB29864C09E5E671BF622D024B6262CBC80951B436DC9C7F974A9` |
| AccessRelay.MediaEngine.dll | `D78580318D912552CE83C8BDACB311B5536DCD0FEBBD22A2A376BE398D23BBF2` |
| e_sqlite3.dll | `4DCBB2AD197D893355EFA004257E048F2C850FEB1078158F4BAAB0F7B53AC45F` |
| Microsoft.Data.Sqlite.dll | `4B061C36EDA8A4FF30E964779440E8B52E9EC27759F9A4C93B39D79AC059B281` |
| SQLitePCLRaw.provider.e_sqlite3.dll | `5952881328B818BBBD525C72FD28075CB5F5541D3E8E1A9D748EE997A8F5D1D4` |
| DesktopUi/index.html | `30EFC77B80D7A4462B8215C43CB2FC1E9273A6FE6CDAAA2659DA8E24AE743A1A` |
| Timing add-on pack.json | `D67893717C144A551AA6292E793DDFEE9A19471B47D38AB44D3AF22661DEDEB4` |
| Autopilot 0.3.26 pack.json (original installation) | `402C3CBAA780F7A4F1562395C43E3E08DFEB349EE28B4334DEFDF52407B70AA0` |

## Data, recovery and test coverage

The last installed host ran on an isolated copy of the 44,154,641-byte pre-update file. All 7,655 lines imported, comprising 7,625 attempts and 30 reviews with no orphans. The importer reported 4,433 unclassified attempts, 324 sessions, 6,363 graded attempts, 4,128 greens and 3,090 clean results. Two unchanged reimports added no rows. Import and checkpoint recovery took 9.90 seconds in the interrupted import test. The separate scale setup took 9.96 seconds. Neither duration measures desktop startup.

The [independent reference](scripts/reconcile-database-history.mjs) found zero mismatches for the saved data and the 5,407-line fixture. The latter included 5,367 attempts, 40 reviews, one deliberate orphan, 222 sessions and 4,908 graded results. Both checks included ordered keys, classification, links, sessions and totals.

| Check | Evidence |
|---|---|
| Installed host | Passed 41 writer, 17 recovery and edge, 15 policy, 18 stream, 18 catalog, 20 fixture import and 15 saved import checks. Includes locked, full-device simulation, corrupt, missing-plugin, disabled-history and journal cases. |
| [Clean install and rollback](AccessRelay-Database-Recovery-Codex.md) | The real installer ran against disposable copies. A failed upgrade restored all 898 prior payload files and two protected files. The online WAL backup, restore and re-upgrade preserved all 8,686 event rows, including 1,029 derived rows and two probes. All 31 copied profile and preference files retained their hashes. |
| Studio source and package | Ownership passed for source and an isolated copy of all 904 installed application files. Generated tokens and both Git whitespace checks passed. The previous working-tree run passed 52 core, 296 UI and seven browser tests, Windows decoder and model-selection checks, UI guardrails and recording recovery. The Local publisher also passed both Rust test groups, four and seven cases. |
| Marketplace | Eleven versioned packages validated against source and catalog. Prior add-on suites passed 124 timing add-on and 14 Autopilot UI tests, core tests and 384 Autopilot simulations. |
| [Installed model comparison](AccessRelay-Database-Phase5-Installed.md) | Four RTMO sizes, hand and text used the same frame bytes and labels as the [staged comparison](AccessRelay-Database-Phase5-Models.md). Each ran 10 warm-ups, 180 isolated and 180 paced frames. No scheduled frames were lost in the installed run. RTMO T/S/M/L located 23/36/38/36 of 51 marked targets. The hand test passed 0 of 8 small crops and the text test 0 of 12 repeats of one scoreboard name. These limited probes support no model switch. |
| [Local gameplay replay](AccessRelay-Database-Gameplay-Replay.md) | Three telemetry pairs per recording condition, 12 runs of 602.62 seconds of repeated media each. All 2,945,760 local sends succeeded. All 216,942 recorded pictures were accounted for. Zero telemetry drops, lost events or late anchors. Peak backlog 14, final backlog zero. An earlier experimental 40× recording run lost 38 pictures. The 24× recording runs passed. |

## Scale and startup

Windows x64, AMD64 Family 23 Model 113, 16 logical processors and GeForce RTX 2070 8 GiB. Query times are milliseconds for the 50 most recent graded results in the largest profile and game mode group. The 10× case duplicates physical rows with unique ordered identities and the same distribution. Both plans used `HistoryByProfileMode`. Independent ordering from the input matched 150 complete result sets per size, including all cold reads, warm-ups and fresh connections.

| Population | First call in fresh process, median / p95 | Fresh connection, median / p95 | Warm query, median / p95 | Database and WAL bytes | Writer backlog at end |
|---|---:|---:|---:|---:|---:|
| 7,655 | 151.156 / 162.640 | 6.168 / 7.439 | 2.187 / 2.979 | 137,358,992 | 0 |
| 76,550 | 122.692 / 126.925 | 4.176 / 5.139 | 1.480 / 1.705 | 784,454,472 | 0 |

The 20 cold-process measurements time the first query in each new process and exclude process creation. The Windows file cache was uncontrolled. The 20 fresh connections ran with a warm filesystem. The host loop discarded 10 warm-ups and measured 100 queries. Fresh and warm medians use the host harness's lower middle observation. The process reported 40,083,456 and 45,486,080 private bytes, with cumulative peak working sets of 90,968,064 and 99,209,216 bytes. WAL size varies with checkpoints. The 10 ms indexed p95 target passed at both sizes.

Each startup or render series used one excluded warm-up pair and 20 alternating measured off/on pairs. Native Home launched 42 separate processes with clean isolated roots, verified the expected database presence in each arm and closed without residual processes. The render checks used the installed bundle, synthetic local responses, a 1440 × 930 viewport and two animation frames after Dashboard readiness.

| Metric | Off median / p95 | On median / p95 |
|---|---:|---:|
| Native Home content, ms | 1,122.62 / 1,394.58 | 1,101.69 / 1,355.54 |
| Native Home peak private working set, MiB | 39.46 / 39.74 | 40.39 / 40.86 |
| Native Home peak private commit, MiB | 150.74 / 151.84 | 151.95 / 153.16 |
| Native Home shutdown, ms | 93.19 / 127.64 | 96.64 / 133.44 |
| Dashboard render in standalone WebView2 159.0.4402.78, ms | 163.35 / 184.40 | 153.80 / 180.00 |
| Dashboard render in Chrome 159.0.8154.113, ms | 234.60 / 316.60 | 238.85 / 288.90 |

Native Home met the measured 0D limits. Median content changed by -20.93 ms, p95 by -39.04 ms and median private working set by +0.93 MiB. Limits are +100 ms, +200 ms and +16 MiB. Model and recording tests overlapped part of the run. The live ten-minute private commit limit remains unmeasured.

The first Local build passed Native Home timing. A later build kept the verification window hidden but lost its accessibility tree. The final build uses zero opacity and blocks input and activation for the verification window. A trial that overlapped exit observation failed the process ownership check. Those runs were excluded. The final series ran serially with the full exit observation period. All 42 reports under `startup/native-serial/` passed the window and process checks.

## Live Open Court Athletics verification

29 December 2026, 11:29:14–11:39:14 PM Eastern · Studio 1.9.0-beta.82 · Xbox · 2560 × 1440 · Recording on · Detailed stream history off

After the user opened Studio, the live SQLite import ledger matched the validated reference on all 7,655 lines. The comparison checked the line number, disposition, event ID, session, review target, mode, profile and UTC timestamp. Every event ID was unique. The 324 historical sessions matched. The live store reported no gap rows at inspection.

The active video and diagnostic folders began less than one second apart. The game recorder lists the timing add-on as the source add-on. The live database independently contains Autopilot events for Open Court Athletics. A frame decoded from the growing MP4 at 11:35:49 PM showed the Open Court Athletics court and a tied 3–3 game. The live index trailed the capture clock by under a second at the earlier 11:35:22 PM check. The counts below cover the first ten minutes of the recording, across game boundaries.

| Signal | Observed |
|---|---|
| Video | 35,704 frames at 59.51 fps. The recording index was contiguous. There were 5,265 controller state rows. |
| Recorder and diagnostics | Latest recorder manifest at 604.9 seconds reported 0 missed frames and 0 missed inputs. Diagnostic files reported 0 dropped frames and 0 frames skipped in the selected clips. |
| Timing add-on | 19 of 19 attempts matched a diagnostic by run and receipt, with 19 linked to sessions. 19 feedback comparisons, 0 grade differences and 0 outcome differences. 14 completed and 5 cancelled. |
| Autopilot | 16 shot banners, 13 confirmed makes and 13 progress events. Autopilot uses score evidence. Timing add-on also records cancelled releases. |
| Stream | 56 logged samples, median 59.55 fps and 4.00 ms round trip. Maximum reported decode gap 207.47 ms. 2 samples reported display queue overruns. |
| Input handoff | 138,333 accepted and 0 rejected writes between the first and last in-window reports, covering 587.0 seconds. Median of reported rolling send p95 values 0.070 ms. |
| Vision | 2,833 distinct diagnostic frames, 132 predictions submitted and 118 accepted. Median / p95 / p99 frame age was 2.272 / 7.261 / 13.269 ms and processing was 2.443 / 19.744 / 33.633 ms. |

**Original 3.5 failure in 0.3.26.** The ten-minute window contained 16 Autopilot shot-banner events and 13 confirmed three-pointers. All used one game ID. The court view showed 18–10 with a B+ grade around 11:33:54 PM, then 3–3 with a C+ grade at the later check. Both in-window game-start markers preceded the first shot banner. No game-end marker separated the games. The 39 points are a recording-wide count. They cannot be attributed to a single game. The Autopilot observer used only repeated rematch-menu text to finish a game. The restart automation already recognized the recap independently. The original game IDs and all saved events were left intact.

**Decision.** Live import, add-on writes and recording were observed together. This is a single telemetry-off observation. Tasks 2.6 and 7.4 still need paired comparisons. Retained frames cover selected shot intervals. Rolling transport percentiles cannot yield the overall per-send p99. Process CPU, private memory, full allocations and queue traces were unavailable. No telemetry consent or app setting changed. No database write, input, window operation or recording control was issued by the verifier.

The private read-only helper and aggregate report are in `.verification/database-final/live/observe.py` and `.verification/database-final/live/first-ten-minutes.json`. The recording may have continued beyond this cutoff.

## Autopilot 0.3.27 game boundaries

**Task 3.5 passed the recorded replay and synthetic regressions.** The saved Open Court Athletics video ran for 1,332.76 seconds with 79,371 frames, zero missed frames and zero missed inputs. The recap showed 21 player points. The next game opened at 0–0. These observations come from the original 0.3.26 recording.

- **Open Court Athletics.** The first confirmed recap in the automatic Open Run sequence closes the old game. The next game starts when play returns. Subsequent recap pages, button retries and the Start command cannot create games on their own. The saved video replay covered seconds 272–326 at 10 fps and 1280 × 720. The restart automation recognized the first recap at 283.8 seconds and issued the simulated Start at 294.3 seconds. The controller log recorded Start at 294.36 seconds. With only scoreboard presence supplied to the HUD test, 540 pictures produced four simulated menu inputs, one game end, two distinct game IDs and no invented reward.
- **Street Kings.** King of the Court uses the automated loss recap only on a loss. Continuing games can use a confirmed player points reset or a sustained team scoreboard reset across a break. The latter can separate games even when teammates did all the scoring. A reset alone never awards a win, a basket or VC. Synthetic tests covered consecutive continuations, a loss without personal points, flicker, delayed HUD samples and scoreboard widths at 1280, 1920 and 2560 pixels. No live Street Kings run was used.
- **Installed package.** All 17 private assets and the shared model matched their hashes. Installed manifest SHA-256 was `12129F68EE69441A49B2195CEC0D9C4E9E69A61AA0529258A35B4DCF7D07C5BD`. Autopilot core checks, 14 UI tests, 11 Marketplace packages and 17 isolated history and recovery checks passed. The isolated loader verified Timing add-on 2.2.17 and Autopilot 0.3.27 together. The core test build emitted two existing CA2014 warnings in `DefenseReplay.cs`.
- **Activation.** The local installer preserved 0.3.26. Windows denied access to the running Studio add-on update channel. The next Studio launch selects 0.3.27. The active session was never restarted and historical rows were not rewritten. This replay verifies the fix offline. A fresh live session on 0.3.27 has not been measured.

For the original private recording, run the Autopilot core checks with `--open-run-replay <game.mp4> 272 54 10 1280 4 history`. The log is in `.verification/database-final/live/recorded-restart-0.3.27.log`. The replay has no controller connection.

## Theater recording audit on 30 December

Both Xbox recordings were matched to their diagnostic captures by wall time, monotonic clock and shot run and receipt numbers. The session join independently checked the recording's mode, add-on, run and profile. Both captures used Studio 1.9.0-beta.82 and timing add-on 2.2.17. All nine attempts matched their SQLite grades and outcomes. All nine finished without backup timing or a missed five-millisecond anchor deadline. A late grade describes the result reported by the game. The anchor deadline measures local scheduling.

| Observed in the saved files | Theater | Theater 3v3 |
|---|---:|---:|
| Start, Eastern | 12:24:41 a.m. | 12:34:28 a.m. |
| Duration | 6 min 50.36 s | 8 min 43.33 s |
| Indexed and encoded 2560 × 1440 frames | 24,540 | 31,329 |
| Missed pictures / inputs / diagnostic frames | 0 / 0 / 0 | 0 / 0 / 0 |
| Retained shot pictures / decision frame reports | 952 / 763 | 1,012 / 755 |
| Diagnostic attempts matched to one session | 4 of 4 | 5 of 5 |
| Maximum anchor lateness, ms | 0.0428 | 0.0299 |
| Prediction submissions / accepted | 41 / 39 | 28 / 26 |
| Retained frame age p95 / p99, ms | 3.7381 / 10.1431 | 3.7286 / 9.9858 |
| Retained processing p95 / p99, ms | 12.5007 / 21.0417 | 13.9699 / 21.7818 |
| Stream reports / measured interval, s | 38 / 392 | 49 / 509 |
| Accepted controller writes / rejected across reports | 94,045 / 0 | 122,256 / 0 |
| Median stream fps / RTT, ms | 59.91 / 3 | 59.91 / 3 |
| Longest reported decode gap, ms | 173.99 | 180.26 |
| Input state changes within video | 14,404 | 24,464 |
| Sample to sent timestamp for state changes p95 / p99, ms | 0.1188 / 1.1029 | 0.1091 / 0.2074 |

The frame index includes the last frame at the manifest duration. FFprobe independently confirmed both game counts and the nine clip counts. Each controller log also had one initial state preceding video time zero. State changes omit unchanged sends and cover more processing than the transport handoff alone. The direct transport snapshots contain nine and eleven disjoint 256-write summaries respectively. They supply neither every send nor the raw distribution needed to compute session-wide handoff p99.

The read-only database audit found zero gap records and zero detailed stream rows. The import ledger still matched all 7,655 baseline lines. Both new runs had recording enabled, no retained detailed stream history and less than ten minutes each. They supply useful observations for [the paired replay](AccessRelay-Database-Gameplay-Replay.md#theater-pair) and no matched live pair. The private aggregate reports are `.verification/database-final/live/theater-1230-complete-1.json` and `theater-1230-complete-2.json`. Use the adjacent `observe.py` with the matching recording and diagnostic folders and `--whole` to include the final frame.

## Remaining acceptance checks

**30 December Dashboard retry.** The isolated database-off control reached a host window at 1,783 ms and timed out before Dashboard content. The report recorded one Studio process, zero browser children, no content timestamp, exit code zero and no remaining processes. The run stopped at the control. A separate composition test created the WebView2 environment with a new Windows temporary profile, then failed to create the composition controller with `0x8000FFFF`. No paired startup or memory result can be inferred. The private report is under `.verification/database-final/startup/dashboard-1230-first/`.

- **7.2, integrated Dashboard.** In database-off verification, Studio timed out before Dashboard content with zero browser children observed. Two staged trials showed the same issue. A separate trace found that the WinUI control returned no CoreWebView2 after initialization, before navigation. The installed loader located runtime 159.0.4402.78. A standalone windowed controller succeeded, while a separate composition-controller probe returned `0x8000FFFF`. The normal interactive session was not tested. No timeout counted as readiness. The 20 full Studio pairs still require a successful database-off Dashboard launch. Standalone rendering excludes Studio startup, its services and native memory.
- **2.6 and 7.4, live Xbox performance.** The [replay record](AccessRelay-Database-Gameplay-Replay.md) separates controller, SQLite and recording work from live capture, inference and network delays. The remaining evidence requires three matched ten-minute telemetry-off/on pairs with recording off and three with recording on. This totals 120 minutes of active gameplay with real decisions and at least 10,000 sends per arm. Capture frame age, vision processing, non-overlapping handoff p95/p99, deadlines, CPU, allocation, ten-minute private commit, queue health, checkpoints and growth. Compare against [the agreed limits](AccessRelay-Database-Phase0-Codex.md). The Open Court Athletics window and two Theater recordings all have recording enabled and detailed stream history off. No matched live pair is complete.

## Reproduction and recovery

The following checks run from the project root using PowerShell 7. Use a separate quiet window for each benchmark. The scripts use temporary data and require the local development dependencies. Keep raw result files and snapshots private.

```powershell
pwsh -NoProfile -File AccessRelayStudio-Source/scripts/Publish-Beta.ps1 -VerifyLocal
pwsh -NoProfile -File scripts/Measure-HistoryScale.ps1 -Snapshot .verification/database-final/before/ShotFeedbackHistory.jsonl
pwsh -NoProfile -File scripts/Measure-HistoryStartup.ps1 -Surface Native
pwsh -NoProfile -File scripts/Measure-HistoryStartup.ps1 -Surface Dashboard
pwsh -NoProfile -File scripts/Measure-HistoryWebView.ps1
node scripts/measure-database-dashboard.cjs
```

Local evidence is under `.verification/database-final/`. The initial publish, final verification and add-on checks are in `local-build.log`, `verify-local.log` and `plugins.log`. Final host checks are in `delivery/`. The scale output is in `scale-delivery.log`, and startup results are under `startup/`. The [recovery report](AccessRelay-Database-Recovery-Codex.md) identifies the previous payload and rollback procedure. Before restoring an active database, preserve its current database, WAL, SHM and pending journal together and use a verified SQLite backup as described in the [Studio operations guide](AccessRelayStudio-Source/docs/development/database-integration.md). The pre-update source snapshot cannot recover events recorded after cutover.
