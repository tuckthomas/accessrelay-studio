# Local history integration and recovery

29 December 2026 · Contract revision 3 · SQLite schema 3 · Runtime contract 34 · UI API 1

**Source and isolated verification only.** The enrolled Local installation and profiles remain separate. Studio base `262b5e7` and Marketplace base `6017457` both include working-tree changes. Those base revisions alone cannot reproduce this candidate. The project-root checklist records the remaining live and delivery work.

## Storage and controls

- Studio owns `%LOCALAPPDATA%\AccessRelayStudio\Data\AccessRelay.db`. Isolated runs use the configured data root's `Data` directory. The desktop owns one writer lease and the SQLite provider. Readers use short transactions on separate read-only connections. The writer uses WAL, full synchronization and foreign keys.
- During normal operation SQLite supplies saved history and receives new events. The existing `ShotFeedbackHistory.jsonl` is a read-only import source during successful operation. A disabled or unavailable writer falls back to a bounded background append queue for feedback. The next successful import reconciles additions. The original file alone cannot reconstruct SQLite-only events.
- The importer records byte offsets, a prefix digest, source line numbers and outcomes. A changed prefix or an extended unterminated line triggers re-evaluation. The first accepted event wins. Duplicates, conflicting payloads, malformed lines, oversized records and unresolved links stay countable. A review never increments the attempt count. Missing keys use content-based IDs. Missing modes stay unknown.
- Settings → Diagnostics → Gameplay history shows storage, save backlog, drops, gaps, failures, recovery and import exceptions. **Save database backup** creates a standalone checked SQLite backup. **Open history folder** locates backups and the `Exports` subfolder. Dashboard export writes the complete matching JSONL projection. Treat exports, backups, logs and media as private.
- Clearing an add-on requires its name and current event count to match the confirmation. A changed count, active session or pending recovery prevents the operation. Clearing removes its events, calibration records, links and recommendation preferences. Tombstones stop cleared IDs from being imported again. Other add-ons, recordings, original files, exports, existing backups and current timing settings stay in place. Restoring an older backup also restores its earlier clear state.
- Detailed stream collection defaults off and requires diagnostic consent. Defaults retain detail for 30 days, events for 90 and summaries for 365. The 128 MiB budget applies to measured payload and projection bytes. Indexes and the WAL add overhead. Review the expiry preview before clearing. Revoking diagnostic consent removes measurements. Turning off just collection stops new sampling.
- Media, raw frame traces, models, profiles and the move journal remain files. [Recording and training catalog](database-catalog.md) covers verification, recovery, exclusions and benchmark scope. An index entry cannot authorize deletion of media.
- Recommendations start in observation mode. Automatic application and rollback need distinct opt-ins. The host checks active scope, saved profile revision, comparable completed sessions, idle state, a 24-hour automatic cooldown and a 2 ms change limit. Manual undo verifies the saved revision and touches only the affected correction. Missing verified game build or model identity leaves the historical analysis descriptive. The existing live Auto-Tune path remains separate.

## Host contract

The displayed add-on determines the request owner. The host binds parameters and rejects undeclared fields, stale cursors and foreign detail or evidence. Only an existing linked row can open evidence. The add-on SDK exposes typed events and named operations. It supplies no SQL interface. Installed native code remains trusted code.

`historyPage`, `historyAggregate`, `historyDetail`, `historyEvidence` and session context reads run without a foreground interruption or full application redraw. A page returns at most 500 results. Cursors preserve a sequence watermark and sort by timestamp then sequence. Use the same `where` and optional `sessionFilter` for page, aggregate and export. Session filters allow exact game, game build, host build, plugin version, model hash, settings key and profile revision. Sessions missing that evidence do not match. `historyExport` streams the result to a temporary file and finalizes it on success.

The 1B handoff decisions are implemented in the host. Schema serialization omits unset rule values. The live host supplies the save outcome. Rollback uses the recorded adjustment method. Explicit repeated saves produce audit rows even when the proposed and applied values coincide. The session gets its mode from the add-on. Raw OCR text is excluded from storage and projections.

## Cutover and fallback

1. Before a future authorized update, preserve the installed application and matching add-ons, source history, profile files, recordings and any existing database backup. Check available disk space for the database, WAL, backup and offline restore. Keep a complete pre-update copy.
2. Use matched Studio and Marketplace packages. The old Studio cannot load the new runtime 34 add-ons. The isolated package tests used a disposable add-on library. The release path requires the enrolled publisher and a coordinated update after permission to stop Studio.
3. The default launch uses SQLite. `ACCESSRELAY_HISTORY=0` disables it without opening its directory. `ACCESSRELAY_HISTORY=compare` is a temporary diagnostic launch that mirrors feedback to the source file and suppresses database reads from the UI. Remove the override for normal operation. No persistent environment override has been set.
4. Allow import to finish, compare counts and keys against the source snapshot, check unknown values and exceptions, and create a verified backup. The last recoverable point for a standalone restore is the latest committed event in that backup. A newer intact store may contain later commits.
5. For fallback, preserve the current database and sidecars before switching versions. With the updated host, use the off switch for new feedback if required. A previous host also needs its compatible add-on set. Never force a newer database through an older schema or rebuild solely from legacy JSONL. Preserve newer data separately for reconciliation.

The queues hold up to 256 durable-priority events and 128 samples, with batches of up to 64. In-memory acceptance is distinct from a commit. The failure journal stores up to 320 retained events with a 64 MiB read limit. A locked or full device can prevent even that journal from being saved. Drops, retries and failures are counted. Interrupted runs leave a gap marker. Startup replays retained events by ID before accepting writes. Keep the database, WAL, SHM, writer lease file and any `.pending` or temporary recovery files together when preserving a failed store.

## Restore drill

From the Studio source root, after building the isolated package and verifier, use a standalone **Save database backup** file and a destination that does not exist.

```powershell
$check = 'src/AccessRelayStudio.HistoryVerification/bin/Release/net10.0-windows10.0.26100.0/AccessRelay.HistoryVerification.dll'
$stage = 'artifacts/History1C/package'
dotnet $check $stage --restore $backup $newFolder
```

The tool checks the application ID, version, integrity and foreign keys, creates a separate SQLite copy, opens it through the host and verifies it again. An existing destination is refused. It never replaces the active store. Inspect the new copy before an offline swap. During authorized maintenance only, stop the writer, preserve the entire former data directory intact, and put the checked database in a fresh data directory. Never mix in sidecars from another database. Retain the previous directory until counts, links and recent events are verified. To undo the swap, return the complete preserved directory while the writer is stopped. Reconcile any later records before discarding either copy. A backup excludes external recordings, settings, exports and uncommitted recovery files.

## Candidate inventory

The cross-repository checklist lists the exact versions and package hashes. Its package paths identify the two manifest arguments below.

| Staged output | SHA-256 |
|---|---|
| AccessRelayStudio.dll | `7D04E0245EB34DCD0B5A0945E2A9262AF33067B809E7D725A8965FDAC3B9252F` |
| AccessRelayStudio.Engine.dll | `F992CA1C7AB306AFEF1EE25D5488B22A79DBFB8CD2301781A5C6BDCC4EC20176` |
| AccessRelayStudio.Runtime.dll | `D9359781A24C05B35FFF40217DE91C35E28396F4CDEE7E50D1F23E7667402114` |
| e_sqlite3.dll | `4DCBB2AD197D893355EFA004257E048F2C850FEB1078158F4BAAB0F7B53AC45F` |
| DesktopUi/index.html | `30EFC77B80D7A4462B8215C43CB2FC1E9273A6FE6CDAAA2659DA8E24AE743A1A` |

Both packages loaded into the disposable host. The schema comparison preserves comparison operands, including nulls, and normalizes unset placeholders on structural rules. Marketplace validation passed all 11 packages. The Studio stage uses the current desktop UI, managed runtime and bundled SQLite libraries. The isolated build skips the Rust rebuild and ReadyToRun compilation. It cannot establish installed shortcut, Local channel, game capture or player behavior.

## Results on 29 December 2026

Two independent populations were checked with the same published host. Both imports stopped at row 117, resumed using the saved source fingerprint and completed two more registration attempts without new rows. The independent TypeScript model checked every ID, disposition, mode, profile, saved instant, session and review link. The totals and ordered last 50 agreed. One extra line arrived in the original file after the saved snapshot was taken. It was counted separately. No saved file was edited by these tests.

| Population | Lines | Attempts | Reviews | Orphans | Unknown mode | Sessions | Graded | Green | Clean |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Synthetic | 5,407 | 5,367 | 40 | 1 | 979 | 222 | 4,908 | 1,225 | 2,941 |
| Saved snapshot | 7,633 | 7,603 | 30 | 0 | 4,433 | 324 | 6,346 | 4,111 | 3,077 |

- The 16-line import fixture produced nine inserts, one blank, two malformed rows, three duplicates and one conflict. The revision 3 fixture produced 29 inserts, three malformed timestamps and two duplicates in 34 lines. All 24 fallback hashes matched. A fractional representation of a whole receipt linked correctly. The importer resumed a partially written last line.
- The verifier passed 41 writer checks, 20 synthetic and 15 saved import checks, 17 package and recovery checks, 15 settings checks, 18 stream checks and 18 catalog checks. The 924-step replay reproduced the pinned manifest. Tests covered interruption, lock contention, simulated disk exhaustion, an unwritable journal, corrupt and future databases, a missing add-on, replay twice, stale preview refusal and restore into a new directory with an active source WAL.
- Disposable settings replay restored 3.5 ms to the prior 2 ms, retained an unrelated −3.5 ms correction and rejected undo after a later −1 ms edit. A separate SQL query checked the two linked audit entries. The tests exercise the policy, persistence and audit primitives in isolation. No real profile or automatic gameplay change was used.
- Studio passed 52 core checks, 296 UI tests across 38 files and seven headless Chrome layout and accessibility checks. The full UI rerun used two workers, a 60-second test limit and 10-second element lookups after earlier timeouts under load. All 25 UI build files matched the staged files by digest. The Windows decoder and model-selection checks passed. The two isolated installed-extension checks validated the host contract and UI resources.
- See [catalog and transfer verification](database-catalog.md) for the synthetic cross-volume interruption and media checks. The workspace stream report covers the four-hour fixture, gaps and accelerated pairs. A synthetic pressure test cannot close the gameplay gate.

### Last 50 graded attempts

The final benchmark copied the growing source one row later. It tested the largest matching profile and mode, then multiplied event rows tenfold with distinct IDs. The plan used `HistoryByProfileMode` at both sizes. All 130 ordered comparisons per size passed. Each warm series used ten warm-ups followed by 100 timed reads through the store. Twenty fresh-connection reads used an already warm filesystem cache. First-call times include initialization on the first workload. Hardware was AMD64 Family 23 Model 113 with 16 logical processors.

| Feedback rows | First call ms | Warm median / p95 ms | Fresh connection median / p95 ms | DB plus WAL bytes | Process private bytes | Peak working set bytes | Backlog |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 7,634 | 30.077 | 2.745 / 5.641 | 10.198 / 18.712 | 136,799,800 | 40,456,192 | 89,767,936 | 0 |
| 76,340 | 9.318 | 2.312 / 6.163 | 6.600 / 13.220 | 782,446,232 | 46,743,552 | 96,894,976 | 0 |

The 10 ms warm p95 target passed at both sizes. The initial 10× test reached 23.5 ms before connection reuse. A development rerun under concurrent load showed 18.224 ms at 7,612 rows and 4.490 ms at 76,120. A single idle reader now survives between requests. Each call starts a fresh transaction. The final base import took 12.427 seconds in the scale harness. The process memory figures cover only the verification harness. The multiplied database reuses session data and includes a transient WAL. Those numbers do not predict tenfold disk growth in ordinary use.

### Remaining gates

Measure matched gameplay with recording on and off, positive-label accuracy and workload cost, actual startup pairs, cold-cache reads and integrated page rendering. The isolated application package passed the database checks. The enrolled installation remains behind the working tree. Local delivery requires a future authorized shutdown, publisher run, compatible add-ons, verification of the Local channel and shortcuts, and an installed recovery drill. The current state is unsuitable for release sign-off.

## Reproduction

Use the workspace containing both source checkouts and the approved revision 3 fixture. From the Studio checkout, set the declaration and both manifest paths from the workspace checklist and use the guard-only build path. The UI should have been built in staging mode with the current sources.

```powershell
$stage = Join-Path (Get-Location) 'artifacts/History1C/package'
$check = 'src/AccessRelayStudio.HistoryVerification/bin/Release/net10.0-windows10.0.26100.0/AccessRelay.HistoryVerification.dll'
$fixture = '../scripts/database-fixture/data'
$schema = $approvedDeclaration
$packs = @($historyPackage, $eventPackage)
dotnet publish src/AccessRelayStudio/AccessRelayStudio.csproj -c Release -p:StudioLocalStage=true -p:ContinuousIntegrationBuild=true -p:SkipRustMediaEngine=true -p:PublishReadyToRun=false -o $stage
dotnet build src/AccessRelayStudio.HistoryVerification/AccessRelay.HistoryVerification.csproj -c Release -p:StudioPackage=$stage
dotnet $check $stage
dotnet $check $stage --policy
dotnet $check $stage --recovery $fixture $schema @packs
dotnet $check $stage --import $fixture $schema artifacts/History1C/fixture
node ../scripts/reconcile-database-history.mjs "$fixture/shot-feedback-history.jsonl" artifacts/History1C/fixture
dotnet $check $stage --import $fixture $schema artifacts/History1C/saved $sourceSnapshot
node ../scripts/reconcile-database-history.mjs $sourceSnapshot artifacts/History1C/saved
dotnet $check $stage --streams $fixture
dotnet $check $stage --catalog
dotnet $check $stage --scale $sourceSnapshot $schema
python tools/architecture/check_game_ownership.py --published $stage
node tools/ui/generate-tokens.mjs --check
```

Set `$sourceSnapshot` to a private read-only copy of the saved JSONL, outside version control. Keep the intermediate IDs and exports under ignored artifacts. The fixture is synthetic. The independent reference calculation uses the approved TypeScript model, without calling the SQLite implementation.
