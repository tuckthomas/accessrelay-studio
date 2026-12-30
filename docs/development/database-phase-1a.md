# Phase 1A · SQLite service and host SDK

29 December 2026 · Codex · Contract revision 3 · Studio base `262b5e7` plus local changes · Marketplace `6017457` unchanged

**Historical handoff, completed.** Phase 1B delivered the add-on mapping. Codex owns 1C onward. See the [integration and recovery record](database-integration.md) for the staged host and open gates. The original SDK is described in the [plugin instructions](../extensions/installed-game-plugins.md#optional-history-runtime-contract-34) and [C# types](../../src/AccessRelayStudio/Core/HistoryContract.cs). UI API 1 is unchanged.

## Implementation checklist

- [x] **1.1** Package Microsoft.Data.Sqlite.Core 10.0.10 and SQLitePCLRaw.bundle_e_sqlite3 2.1.11 in the Windows host. Validate the managed and native files at publish. Check the application ID and schema version before upgrading. Hold an exclusive per-store writer lease, migrate in one transaction, use WAL with FULL synchronization, and enable foreign keys per connection. Publish optional runtime contract 34.
- [x] **1.2** Queue offers without waiting for capacity. One background worker commits up to 64 events per transaction. Short indexed reads use separate read-only connections. Track clock anchors, context changes, session boundaries and interrupted runs. Bound lock retries and limit the asynchronous shutdown wait to two seconds after producers stop.
- [x] **1.3** Reserve 256 slots for attempts, reviews, changes and lifecycle events, plus 128 for samples. Take priority events first. Within each batch keep the latest sample per owner, table and ID. Count every coalesced or refused sample and record losses. Preserve recoverable priority events and test failure handling.

## Operational boundaries

The default store is `%LOCALAPPDATA%\AccessRelayStudio\Data\AccessRelay.db`.
A verification data root redirects the store under its own `Data` folder.
Setting `ACCESSRELAY_HISTORY=0` before launch disables the service and leaves
the plugin context on its unavailable fallback. The host exposes memory-only
`vision.status.history` counters for committed sequence, backlog, rejected events,
dropped samples, lost events, conflicts, failed writes, retries, gaps, latest
failure and pending recovery.

A queued event becomes durable at commit. On a persistent write failure the
worker closes admission, discards and counts remaining samples, flushes the
redacted priority batch to a temporary file and renames it to
`AccessRelay.db.pending`. The next writer replays that batch before accepting
new events. It removes the file only after commit. An interrupted run leaves
a durable marker. The next launch records a gap of unknown size even when
the disk could not hold a recovery file. A crash before commit can lose
in-memory work. A clean stop clears the marker and runs a passive checkpoint.

The service records live session boundaries observed by the desktop. The
plugin supplies mode classification in later integration. The connection ID
remains null until stream instrumentation supplies it. The current feedback
file and profile formats are unchanged. Typed history queries, import, export,
source reconciliation and the cutover switch belong to 1C. The pending batch
covers storage failures during 1A and is separate from the import checkpoint.

## Verification evidence

Two runs of the [packaged verifier](../../src/AccessRelayStudio.HistoryVerification/Program.cs)
passed **41 of 41 checks each**. It loads the staged Studio and Engine assemblies
directly, resolves the managed provider from the same folder and checks the
loaded native module path. Every database is disposable. The child processes
run the packaged storage code without launching the desktop UI.

| Check | Observed result |
|---|---|
| Provider and schema | SQLite 3.49.1 loaded from the publish directory. New schema 1, WAL, FULL, foreign keys and read-only readers verified. |
| Process and upgrade isolation | A second process received `locked`. Exit during migration left version 0 with no partial tables. Reopening succeeded. Version 999 was refused with the database bytes unchanged. |
| SDK and identity | Disabled context, undeclared tables, host-only roles, retired channels, owner scope, redaction, payload limit, duplicate and conflicting offers passed. An existing runtime 33 package loaded and shared the updated contract in the separate loader test. |
| Session lifecycle | Changes in generation or mode split sessions. Returning to the original context created a new ID. Invalid references left a counted gap and subsequent valid rows committed. Pending sessions replayed with their linked events. |
| Contention and controller replay | With the writer blocked, 10,000 offers took 2.32 ms and 2.96 ms in aggregate. Both runs recorded 4,744 refused priority events and 4,998 dropped or coalesced samples. The controller deadline, cancellation and release fixture passed while both queues were saturated. |
| Shutdown and retry | With a held lock, shutdown returned in 1,091 ms and 1,099 ms. A persistent lock during normal operation exhausted two retries. Restarts recovered priority events exactly once. |
| Storage faults | Read-only storage refused writes. Lowering SQLite's page limit produced `SQLITE_FULL` without filling the drive. With a blocked journal, loss was counted and the next launch detected the gap. |
| Abrupt process exit | The committed event survived. The in-memory event did not. Startup reported an interrupted run with no invented loss count. |
| Regression | The core verification run reported 52 passes. The existing plugin loader test, source and published ownership checks, generated token check and whitespace check passed. |

These are synthetic storage and controller tests. The two aggregate offer
measurements do not measure individual latency percentiles. Matched live
gameplay, startup and memory comparisons remain separate. Studio stayed open.
The Release package was staged only. The read-only `-VerifyLocal` check reported
that the installation is behind the working tree. Local delivery requires the
publisher's shutdown step and was deferred. No installed add-on or saved
history was migrated.

## Reproduction

Run from the Studio checkout in PowerShell with the Windows build prerequisites,
current media-engine DLL and cached package feed. The stage flag keeps the
publish separate from the installed beta. Supply the existing runtime 33
package manifest as `$manifest` for the last loader test.

```powershell
$package = Join-Path (Get-Location) 'artifacts/History1A/package'
$flags = @('-m:1', '-nr:false', '-p:BuildInParallel=false', '-p:UseSharedCompilation=false',
    '-p:NuGetAudit=false', "-p:RestoreSources=$env:USERPROFILE\.nuget\packages")
dotnet publish src/AccessRelayStudio/AccessRelayStudio.csproj -c Release @flags `
    -p:StudioLocalStage=true -p:ContinuousIntegrationBuild=true -p:SkipRustMediaEngine=true `
    -p:PublishReadyToRun=false -o $package
dotnet build src/AccessRelayStudio.HistoryVerification/AccessRelay.HistoryVerification.csproj -c Release @flags
dotnet src/AccessRelayStudio.HistoryVerification/bin/Release/net10.0-windows10.0.26100.0/AccessRelay.HistoryVerification.dll $package
dotnet build src/AccessRelayStudio/Verification/Verification.csproj -c Release @flags
$verification = 'src/AccessRelayStudio/Verification/bin/Release/net10.0/Verification.dll'
dotnet $verification
dotnet $verification --installed-plugin $manifest artifacts/History1A/legacy
python tools/architecture/check_game_ownership.py --published $package
node tools/ui/generate-tokens.mjs --check
git diff --check
pwsh -NoProfile -File ./scripts/Publish-Beta.ps1 -VerifyLocal
```

Local evidence under `artifacts/History1A/` includes `publish.log`,
`verify-build.log`, `review.log`, `repeat.log`, `core.log`, `legacy.log` and
`local-check.log`. The build directory and disposable databases stay out of Git.

## Changed paths

| Area | Files under the Studio checkout |
|---|---|
| Projects | `src/AccessRelayStudio.Engine/AccessRelayStudio.Engine.csproj`, `src/AccessRelayStudio/AccessRelayStudio.csproj` |
| Shared SDK and lifecycle under `src/AccessRelayStudio/Core/` | `HistoryContract.cs`, `HistorySessions.cs`, `PluginHistoryChannel.cs`, `InstalledGamePlugins.cs`, `GamePackManifest.cs`, `VisionGamePlugin.cs`, `ControllerOutputArbiter.cs` |
| Host under `src/AccessRelayStudio/` | `StudioRuntime.cs`, `DesktopWindow.xaml.cs`, `Desktop/DesktopHistoryDatabase.cs`, `Desktop/DesktopHistoryStore.cs`, `Desktop/DesktopVisionService.cs` |
| Tests under `src/AccessRelayStudio.HistoryVerification/` | `AccessRelay.HistoryVerification.csproj`, `Program.cs` |
| Documentation | `docs/extensions/installed-game-plugins.md`, `docs/development/database-phase-1a.md` |
