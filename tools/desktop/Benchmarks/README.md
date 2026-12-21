# Windows desktop pilot

For first launches or Xbox Labs, use the [manual measurement kit](MeasurementKit.md).
Its passive-only build has no keyboard or pointer test mode. The older developer
workloads below include input and require a dedicated test desktop.

Run from the repo root in an interactive Windows x64 session with .NET 10 and
PowerShell 7.5 or newer. Keep the foreground clear. The Studio observer clicks
the verified Dashboard button, restores the pointer if it has not moved, sends
Tab, checks keyboard focus and samples a pixel on the Controller focus outline.
Interrupted focus or missing content invalidates the interaction. A resident
process prevents a clean shutdown result. The observer requests an ordinary
close only on a measured host. It never confirms discard or terminates a process.

## Synthetic game fixtures

For the add-on handoff, bridge, minimal-install, HD playback and rollback scenarios, use the selected package’s trusted desktop tests in [Marketplace](https://github.com/tuckthomas/accessrelay-marketplace). Set `$env:ACCESSRELAY_GAME_FIXTURE` to the absolute path of its `game-fixture.json`. The fixture supplies a game ID, synthetic profile, expected saved fields and animation prefix. For the add-on handoff set `$addonTest` to the trusted `Verify-GameAddon.cjs` from the same test directory. Studio tests never locate or execute verification scripts in installed packages.

## Studio

Prepare a new isolated directory. Use a trusted local Studio distribution and
copy only the desired controller profiles and packs. Do not publish the fixture.
This example assumes the installed folder is adjacent to the source checkout.

```powershell
$release = '../AccessRelayStudio/Run'
$fixture = 'artifacts/benchmarks/fixtures/all15'
$profiles = Join-Path $fixture 'ControllerProfiles'
if (Test-Path -LiteralPath $fixture) { throw 'Pick a fresh fixture for setup.' }
New-Item -ItemType Directory -Path $profiles | Out-Null
Copy-Item -LiteralPath "$release/InstalledPacks" -Destination "$fixture/GamePacks" -Recurse
Get-ChildItem "$env:LOCALAPPDATA/AccessRelayStudio/Profiles" -File |
  Where-Object Name -Match '^[a-f0-9]{32}\.json$|^active-macro-profile\.txt$|^stick-deadzones\.json$' |
  Copy-Item -Destination $profiles
dotnet build tools/desktop/Benchmarks -c Release
$bench = './tools/desktop/Benchmarks/bin/Release/net10.0-windows10.0.26100.0/DesktopBenchmarks.exe'
$installed = @('--studio', "$release/AccessRelayStudio.exe", '--fixture', $fixture, '--profile', 'all15', '--label', 'installed')
& $bench @installed --scenario fixture-setup --order 0
& $bench @installed --scenario warm-pilot --order 1
& $bench @installed --scenario passive-idle --order 2 --idle
```

Use the same fixture for the remaining warm launches. The first run creates the
browser cache. Keep its result separate. Verification mode suppresses Marketplace
refresh. Each invocation starts a fresh process and waits five seconds after host
exit, including after a successful close. Stop and inspect failures before the
next run. Keep the PC awake. Use `--idle` for passive observation of populated
Home with no synthetic input, a 60 second settle and 120 one-second intervals.
Use `--batch dec16` to group a session in a subdirectory under `runs`. Use
`--content-only` for close cycles without keyboard input. Studio `--no-uia`
skips accessibility entirely, keeps the browser alive ten seconds, then closes
normally. Neither short mode produces an interactive startup score.
`--trace` switches to direct process creation and writes fixed stage names,
durations and counts to a new JSONL file on instrumented builds. Exclude traces
from timing comparisons. Never set a debugging port for performance runs.

For a shutdown block, run the same binary with `--scenario close-cycles`
and `--content-only` across 30 consecutive launches, keeping orders unique.
Check the records after the block.

```powershell
./tools/desktop/Benchmarks/Verify-Cycles.ps1 -Directory artifacts/benchmarks/runs/dec16
```

The checker rejects partial blocks, missing browser lifetimes, early browser
loss, unsuccessful exits, incorrectly timed shutdown and incomplete residual
checks. Review the fixture's Crashpad reports separately. Never publish those
files. The [December 16 report](../../../.agents/reports/2026-12-16-studio-xbox-pilot.md)
documents the local overlay conflict and the scope of its correction.

### Observe an already open installation

Leave full Studio visible on Dashboard with one instance running. Use this
separate command for a normal profile after first-run work settles.

```powershell
$live = (Resolve-Path '../AccessRelayStudio/Run/AccessRelayStudio.exe').Path
$active = @(Get-Process -Name AccessRelayStudio)
if ($active.Count -ne 1) { throw 'Check the open Studio window.' }
$image = $active[0].Path
if ((Get-FileHash -LiteralPath $image).Hash -ne (Get-FileHash -LiteralPath $live).Hash) { throw 'Unexpected build.' }
& $bench --observe-installed ($active[0].Id) $image normalexample
if ($LASTEXITCODE) { throw 'Review observation.' }
```

The observer verifies the PID, image, creation time and browser group,
settles for 60 seconds and samples 120 one-second intervals. It never
sends input or closes the app. Summarize this batch separately. A complete
measurement has outcome `observed-open`. It has no launch or exit score.
Check foreground coverage before comparing it to foreground trials.

## Matched pairs

Use one scenario per experiment. Alternate AB, BA, AB with consecutive order
numbers across the two labels, adjusting the executable and label arguments.
Publish each Release into a fresh directory. Record binary hashes if two labels
share the same informational version. Keep both members of a failed pair in the
manifest. Example analysis for the [December pilot](../../../.agents/reports/2026-12-15-studio-performance-pilot.md)
is below.

```powershell
./tools/desktop/Benchmarks/Summarize.ps1
./tools/desktop/Benchmarks/Compare.ps1 -Scenario matched -Control installed -Candidate single-scan
./tools/desktop/Benchmarks/Compare.ps1 -Scenario input -Control single-scan -Candidate on-demand
dotnet run --project src/AccessRelayStudio/Input/Probe -c Release -- --lifecycle-json artifacts/benchmarks/probe-new.json
```

Run JSON and diagnostic JSONL files live under `artifacts/benchmarks/runs/`.
Summary CSVs exclude process IDs, raw paths and fixture contents. The idle CSV
starts with a baseline at time zero. CPU is the difference in summed 100 ns CPU
ticks divided by elapsed time and logical processor count. Process handles retain
CPU contributions after exit. Private working set and private commit come from
[PROCESS_MEMORY_COUNTERS_EX2](https://learn.microsoft.com/en-us/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex2).
The summaries use the usual median and nearest-rank p95. The comparison script
resamples complete pairs 5,000 times with a fixed seed. Positive values are
savings. Small pilots give coarse intervals.

To break down Studio launches, pass `-StartupCsv <path>` to `Summarize.ps1`.
The harness starts just before process creation. It records the first content
observation and the first verified keyboard focus change separately. With a
matching trace, `LaunchToFrameSignalMs` is the UTC difference between launch
and the first `home.frame` event. The diagnostics preview starts later, during
window construction, and ends at `app.firstFrame`. Compare like timers and
profiles. Report old-profile upgrades separately from subsequent launches.
`PreferenceMigrationMs` is the duration of `webview.preferences`. A blank
field means no observation, including when tracing was off or the step was
skipped. It does not represent a measured zero. `InAppFirstFrameMs` is the
exact diagnostic timer on builds with the `desktop.firstFrame` trace event.
`--verify-upgrade` requires a traced full Studio launch and waits for the
marker after measuring focus. With `--content-only` it waits after finding
the workspace, sends no keys and leaves the focus time blank. For paired
trials, copy a closed, seeded synthetic legacy profile to a new directory
per pair. Observe first upgrade and then reopen the same copy. Keep failed
keyboard attempts in their own batch. Check `MigrationOutcome` and `SettingsCopied`
to distinguish an applied import, a cancelled attempt and a prior upgrade.

### Failure and cancellation checks

Use the same isolated Studio command with a distinct batch, label and
scenario. Add one of these options and `--trace`. Exclude the trials from
launch comparisons. None of them requests controller output or starts a
stream.

- `--recover-cache` creates a new subdirectory under the specified fixture.
  It writes malformed controller and preferences files and obstructs the
  test WebCache with a file. Windows UI Automation checks the error,
  report control and Stop All result on three successive failures. The
  last retry runs after the obstruction is renamed within that subdirectory.
  Home must open and the original malformed files must be preserved.
- `--close-startup` requests close twice on the owned window as soon as it
  appears. `--close-on-browser` does so when the first owned browser is seen.
  Check for one accepted close, no first frame, zero exit codes and no
  processes remaining after five seconds. Inspect the order of the trace
  events before attributing a run to a particular initialization stage.

To verify the paused state separately, create a new verification profile with
a single `{` character in both `Preferences/desktop-preferences.json` and
`ControllerProfiles/<32 hexadecimal digits>.json`. Add `--damaged` to the
bridge command below for only that profile. It checks the load warning,
monitoring, scripts and controller output and returns before the editing tests.

### Packaged integration checks

For the integration checks, launch an isolated Release with
`--ui-verification-data <temporary-folder> --ui-offline --ui-debug-port <port>`.
Use a fresh directory with one installed 2.1.16 pack under GamePacks for
the bridge and offline tests. Only run against that host's own loopback
listener. Close it after each test. Never use this configuration on normal
profiles. These are development checks and cannot contribute launch scores.

```powershell
node tools/desktop/Verify-DesktopBridge.cjs --endpoint $endpoint --data-root $fixture --source-helper $helper
node tools/desktop/Verify-GameplayWindow.cjs --endpoint $endpoint --source-helper $helper
node tools/desktop/Verify-DesktopWorkspaces.cjs --endpoint $endpoint --data-root $fixture
node tools/desktop/Verify-Upgrade.cjs --endpoint $endpoint --data-root $fixture --mode $mode
```

Use WindowsVerification.exe for the synthetic source. With an absolute
unused `ACCESSRELAY_BENCHMARK_TRACE` file on the verification process,
`--traffic` adds two 15-second render samples to the workspaces check.
For Upgrade, seed a fresh profile with `--mode seed` on the old build.
Close it, then run `restore` followed by `warm` on separate new-build launches.
Repeat from a fresh seed with `edit` followed by `keep` to test user changes.
The observer only checks the two synthetic values and an unrelated canary.

To check keyboard switches and recovery, use an ordinary Release
directory containing a single Voice module. The command makes a
disposable program copy, withholds the module there, verifies native
Stop All, then restores it for Retry. WebView2 emulates forced colors,
reduced motion and 2× scale. The Windows desktop settings stay unchanged.

```powershell
./tools/desktop/Verify-WorkspaceRecovery.ps1 -Publication ./AccessRelayStudio-Beta
```

For an offline report upgrade, pass the directories of two trusted
Studio builds using the same native Windows App Runtime. The verifier
uses their storage code and a synthetic
profile in its own temporary directory. It saves a performance sample
and an interface failure, compares the encoded reports after upgrade,
simulates a playback failure and verifies that opt-out deletes both
reports even if a late sample arrives. The test never opens a mail app.

```powershell
dotnet run --project tools/desktop/Verification -c Release -- --report-upgrade $previous $current
```

## Xbox and limitations

Before activation, run `& $bench --check-xbox 2701.1001.45.0` with the
version you actually verified in Windows. This reads the registered
application manifest without launching Xbox. Check the Insider group
and in-app version separately. The ordinary path accepts the observed
XboxPcApp and XboxPcAppCE hosts and stops on any other executable.
The separate Labs path requires explicit selection, an independently
verified group and a recognized preview host. Recheck new variants
before updating these guards.

Check the current PC Gaming selection in Insider Hub and the in-app About screen
before supplying `--channel`. The recorded channel is operator supplied. The
launcher checks the package version and uses the registered Start app identity.
See the [December 16 pilot](../../../.agents/reports/2026-12-16-studio-xbox-pilot.md)
for the selection, in-app build, calibration failures and measurement limits.

```powershell
$xbox = @('--xbox', '2701.1001.45.0', '--channel', 'insiders', '--label', 'insiders',
    '--profile', 'returning', '--content', 'Featured', '--from', 'Home', '--to', 'Library',
    '--batch', 'example')
& $bench @xbox --scenario fresh-host --order 1
# Use the following only when ordinary close has left a hidden Xbox host.
& $bench @xbox --scenario resume --order 2 --resume
& $bench @xbox --scenario resume-idle --order 3 --resume --idle
./tools/desktop/Benchmarks/Summarize.ps1 -Directory artifacts/benchmarks/runs/example
```

Keep the Xbox window in front. The observer waits for a populated heading,
selects Home via accessibility and sends Tab. It sends a second Tab only if
Home still has focus after 350 ms. Both keys and the delay are included.
The endpoint requires keyboard focus on the visible Library control. Use only
public navigation labels. There is no pixel check for the Xbox focus outline.

A fresh activation requires no existing host. `--resume` requires one hidden
host and may close it back to the tray. The observer counts pre-existing
package helpers, descendants and short-lived activation proxies. Inspect
residuals, ambiguous ownership, timeouts and nonzero process exit codes.
`LastNewExitAfterMs` measures the last successful exit among newly created
processes only. A resident package never gets a `ShutdownMs`. The tool exits
nonzero on residency even if `InteractiveVerified` or `IdleVerified` is true.
Use separate scenarios for these outcomes. Record and restore the original
tray setting when measuring close with minimize-to-tray off.

The tool polls for children and pins their handles. Processes born and gone
between snapshots can be missed. Inspect unexpected processes, exit codes and
any ambiguous or unreadable PIDs. Window visibility does not prove lack of
occlusion. The idle CSV records whether the measured window itself held
foreground at baseline and at each one-second endpoint. The run summary
counts foreground endpoints out of 120. Blank means unavailable on an
earlier observer. This records no details of other windows. Inspect the
counts before comparing runs. No focus is requested by the sampler.
First visible, visible content, focus and exit are separate observations.
Close starts at WM_CLOSE, with a 30 second host timeout. An early host
exit is a failed launch. The observer reads its pinned process handles and
checks for survivors for five more seconds. The close fields stay blank.
`HostExitMs` starts at launch. `HostExitedAfterMs` starts at the close request.
`RecheckedAfterHostExit` identifies runs with a five-second recheck.
Older early failures lack this evidence. Verification has no
unsaved-work prompts in the idle scenario. The initial pilot did not measure
GPU resources or streaming. Use the separate checks below. The harness never
requests a reboot, interacts with a tray menu or changes a channel.

## Matched installed Xbox Insiders and Studio

Use this series only after **Insiders Build** has been independently
confirmed on this PC. Check the package version again in the app.
Record the current tray preference. A fresh-host series requires
minimize-to-tray off and both hosts closed through their normal controls.
Restore the original preference and window state afterwards. The scripts
do not change these settings, sign in, enroll or update either app.

```powershell
$tools = './tools/desktop/Benchmarks'
$trial = @{InsidersVersion=$confirmedVersion; Candidate=$candidateExe; Control=$shippingExe}
& "$tools/Measure-InsidersComparison.ps1" @trial -Scenario warm -Blocks 30 -Batch direct
& "$tools/Measure-InsidersComparison.ps1" @trial -Scenario idle -Blocks 5 -Batch visible
```

Use the same initial activation for both products. For each launch, bring
only that product's unique new window to the front once. A warm block
alternates one new Xbox host and full Studio. The Xbox profile is the
returning Home account. Studio uses the isolated 15-pack profile and the
foreground check below. Idle blocks rotate Xbox before or after one
three-build Studio block. Each program gets the same 60 s to settle
and 120 s of observation. A pre-existing Xbox tray or background helper
can remain only if already present at launch. Any missing foreground
action, ownership issue or unexpected exit stops the series for review.

For a series without interruptions use the following reports. After an
interruption retain all attempts. Investigate each one, and for a lost
activation before a key, repeat the entire block with a new batch name
and `-FirstBlock`. Never filter out product failures.

```powershell
$raw = 'artifacts/benchmarks/runs'
$dest = 'artifacts/benchmarks'
& "$tools/Summarize.ps1" -Directory "$raw/direct" -Csv "$dest/direct.csv"
& "$tools/Verify-Cycles.ps1" -Directory "$raw/direct" -Scenario warm -Label full -Expected 30 -RequireKeyboard
& "$tools/Compare-Insiders.ps1" -Scenario warm -Blocks 30 -InsidersVersion $confirmedVersion -XboxCsv "$dest/direct.csv" -StudioCsv "$dest/direct.csv"
& "$tools/Summarize.ps1" -Directory "$raw/visible" -Csv "$dest/insiders.csv" -IdleCsv "$dest/insiders-seconds.csv"
$trios = 1..5 | ForEach-Object { "$raw/visible-studio-$_" }
& "$tools/Export-StudioMatrix.ps1" -Directory $trios -Prefix "$dest/studio" -Blocks 5
& "$tools/Verify-Idle.ps1" -Runs "$dest/studio-runs.csv" -Samples "$dest/studio-idle.csv" -RequireForeground
& "$tools/Verify-Idle.ps1" -Runs "$dest/insiders.csv" -Samples "$dest/insiders-seconds.csv" -RequireForeground
& "$tools/Compare-Insiders.ps1" -Scenario idle -Blocks 5 -InsidersVersion $confirmedVersion -XboxCsv "$dest/insiders.csv" -StudioCsv "$dest/studio-runs.csv"
```

Use `Verify-Idle.ps1` to recalculate CPU and private-memory totals from
the published samples, with the time-zero baseline excluded from memory
medians. `-RequireForeground` checks all 120 measured points. Omit the
switch when inspecting historical records without foreground observations.
Keep an otherwise visible run with missing focus evidence separate.

To attribute CPU after validating the intervals, keep the matching
local run files. These two commands export the approved numeric totals.

```powershell
& "$tools/Get-IdleAttribution.ps1" -Directory $trios -Runs "$dest/studio-runs.csv" |
    Export-Csv -LiteralPath "$dest/studio-cpu.csv" -NoTypeInformation
& "$tools/Get-IdleAttribution.ps1" -Directory "$raw/visible" -Runs "$dest/insiders.csv" |
    Export-Csv -LiteralPath "$dest/insiders-cpu.csv" -NoTypeInformation
```

The host, all owned `msedgewebview2.exe` processes and the remaining
helpers must add up to the original CPU ticks, including processes that
exited during observation. `WebView2SharePct` is the browser share of
the application's CPU time. The other CPU percentages use total machine
capacity. The host can include framework, application and browser work.
These process boundaries do not isolate the cost of WinUI.

A positive difference means Studio used less of the measured resource
or took less time. Use percentage points for CPU and bytes for memory.
`LastNewExitAfterMs` is relative to the close request and excludes
pre-existing processes. The separate `ShutdownMs` field stays empty
when the complete package has not exited.

## Matched Studio releases and profiles

Use prepared copies of the same controller profiles in the three fixture
folders (`empty`, `one` and `all15`). Record the hashes of the managed code,
entry assets and viewer before and after a series. Close Studio normally
before starting. The matrix driver refuses to close an existing session.
It uses all six build orders over six blocks with `-IncludeNative` and
alternating pairs otherwise. Each batch must be new. The first failing
attempt stops the batch and remains in the run directory.

```powershell
$tools = './tools/desktop/Benchmarks'
$matrix = @{Control=$shippingExe; Candidate=$candidateExe; IncludeNative=$true; Profile='all15'}
& "$tools/Measure-StudioMatrix.ps1" @matrix -Scenario setup -Blocks 1 -Batch preflight
& "$tools/Measure-StudioMatrix.ps1" @matrix -Scenario warm -Blocks 30 -Batch warm30
& "$tools/Measure-StudioMatrix.ps1" @matrix -Scenario idle -Blocks 5 -Batch idle5
$dir = 'artifacts/benchmarks/runs/warm30'
$csv = 'artifacts/benchmarks/warm30.csv'
& "$tools/Summarize.ps1" -Directory $dir -Csv $csv
& "$tools/Verify-Cycles.ps1" -Directory $dir -Scenario warm -Label full -RequireKeyboard
& "$tools/Compare.ps1" -Scenario warm -Csv $csv -Control shipping -Candidate full -BlockSize 3
```

Repeat with the other profile names and unique batches. The `content`
scenario is explicitly passive and verifies accessible content only.
Use it separately if the desktop cannot grant foreground focus. A
`trace` batch is also passive and includes in-process phases. `setup`,
`trace` and `probe` are excluded from the scored warm and idle groups.
Keep all three labels in the input CSV when comparing any two rows of a
three-build block. The comparison resamples whole blocks.

For an attended warm keyboard comparison, `-WaitForForeground` permits
up to three seconds for the first foreground grant after both controls
become accessible. The observer checks for 150 ms of stable foreground,
including time already observed while Home loads. Bring only the unique
Studio verification window from the expected path to the front. Apply the same
procedure to every label. The observer does not activate windows. It
checks ownership and foreground again before mouse or keyboard input.
`ForegroundWaitMs` measures the initial wait. It remains in the timed
result. Blank means the optional check was never reached. Record the
activation method and treat an interruption as an incomplete block.

If a run loses foreground focus, preserve that batch including the failure.
Resume the rotation in a fresh batch from the **beginning** of the interrupted
block. For example, with seven complete blocks and an interruption in the
eighth, use `-FirstBlock 8 -Blocks 23` to finish a 30-block series. Keep the
same binary hashes, display conditions and fixtures. Report all attempts and
exclude the interrupted block as a unit from paired estimates. Never replace
a slow result or omit a product failure from the failure rate.

Run the three-build audit outside the timed series. Pass **every** batch
for the profile, including interrupted ones, and the total number of
complete blocks expected. With no interruption pass one directory.

```powershell
$dirs = @('artifacts/benchmarks/runs/warm30', 'artifacts/benchmarks/runs/warmRetry')
& "$tools/Export-StudioMatrix.ps1" -Directory $dirs -Prefix 'artifacts/benchmarks/warm' -Blocks 30
& "$tools/Export-StudioMatrix.ps1" -Directory 'artifacts/benchmarks/runs/idle5' -Prefix 'artifacts/benchmarks/visible' -Blocks 5
```

The attempts file links each ID to its batch, block and selection. Only a
guarded interruption before sending a key can be excluded automatically.
For a confirmed early crash, review the local event and build identity.
Include every batch and pass the exact failed ID to `-ReviewedEarlyExit`.
For a dispatched key that did not produce the expected focus change,
use `-ReviewedFocusFailure` with the exact reviewed attempt ID. The audit
requires a populated window, one key, no successful interaction, clean
exits and a five-second recheck. Keep this in the failure count.
This permits a complete replacement block for timing only. It never
changes the observed outcome. Report product failure rates over all
attempts as well as the distributions for complete blocks.
The audit checks the rotation, build labels, exits and five-second
residual recheck. It writes the selected runs, per-build summaries,
exit totals, paired estimates and, for idle runs, the interval data.
Use the same prefix for one series only. Check binary hashes separately.
A version string alone may be shared by distinct local builds.

## Launch manifest

Create the index after exporting the sanitized CSVs. The input list must
contain the attempt and selected-run tables for each complete Studio
matrix. For example, to index the December 15 and 16 qualification files
from the repository root, use the following PowerShell commands.

```powershell
$tables = Get-ChildItem -LiteralPath .agents/reports -File |
    Where-Object Name -match '^2026-12-(15|16)-studio-.*\.csv$'
$manifest = ./tools/desktop/Benchmarks/Get-RunManifest.ps1 -Table $tables.FullName
$manifest | Export-Csv -NoTypeInformation -LiteralPath .agents/reports/2026-12-16-studio-qualification-manifest.csv
```

`SourceTable` and the one-based `DataRow` locate each launch, excluding
the header. `Projection` points to a second representation of the same
attempt, for example a selected result in a matrix. This is a single
launch even if it appears in both files. The index checks identity,
order, build, outcome and matching selections. It skips its own output,
per-second samples and aggregates.

Only tables with the observer's run ID, UTC time and outcome enter the
index. A blank field means the source did not supply it. Use `Selected`
only for the matched Studio matrices. Other tests, including keyboard
setup, recovery and helper timeout checks, use their own criteria.
A listed attempt does not necessarily contribute to a reported median.

## Cold starts after manual restarts

Run `./tools/desktop/Benchmarks/Measure-Cold.ps1 -CheckOnly` to check the
last boot and known blockers. Prepare binaries and populated fixtures *before*
restarting. Match the delay after sign-in and the power and display state.
Record the first launch after a full Windows restart. Sign-out, Fast Startup,
sleep and app restarts do not qualify. Check that neither product ran at
sign-in or earlier in the boot. The guard cannot detect unlogged launches
that already exited.

The wrapper cross-checks [Windows start event 12](https://learn.microsoft.com/troubleshoot/windows-server/performance/troubleshoot-unexpected-reboots-system-event-logs)
against the OS boot time, rejects open hosts and other results from this boot,
and reserves the boot with an exclusive file under `artifacts/benchmarks/boots`.
Use a single checkout on the same PC. A failed run also consumes that boot.
No timers, scheduled launches or changes to user settings are required.

```powershell
# One invocation per restart. Rotate builds in balanced blocks. Supply a unique order.
./tools/desktop/Benchmarks/Measure-Cold.ps1 -Studio "$release/AccessRelayStudio.exe" -Fixture $fixture -Profile all15 -Label full -Order 1 -FirstLaunch
./tools/desktop/Benchmarks/Summarize-Cold.ps1 -Batch cold
```

For the native launch, supply `-NativeHome`. For a previously confirmed Xbox
channel supply `-Xbox` with its exact version, `-Channel`, `-Content`, `-From`
and `-To` instead of a Studio executable and fixture. Investigate a version
change before resuming. Labs requires `-ConfirmedLabsGroup` and `-LabsRevision`.
The package and actual executable must match. No script enrolls or switches channels.
These measurements record visible Home and enabled controls through UI Automation.
Keep them separate from the historical keyboard trials.

## Optimized Studio and optional player Home

Publish to a new folder. Do not point a test publish at the installed Run
directory. The viewer entry must be rebuilt after origin or scene changes.

```powershell
pnpm --dir src/AccessRelayStudio/Viewer build
./scripts/Build-DesktopUi.ps1
dotnet publish src/AccessRelayStudio/AccessRelayStudio.csproj -c Release -o artifacts/benchmarks/optimized
dotnet build tools/desktop/Benchmarks -c Release
./tools/desktop/Benchmarks/Test-Release.ps1 -Directory artifacts/benchmarks/optimized
$bench = './tools/desktop/Benchmarks/bin/Release/net10.0-windows10.0.26100.0/DesktopBenchmarks.exe'
$common = @('--studio','artifacts/benchmarks/optimized/AccessRelayStudio.exe','--fixture',
            'artifacts/benchmarks/fixtures/all15','--profile','all15','--batch','example')
& $bench @common --label optimized --scenario warm --order 1
& $bench @common --label native --scenario warm --order 2 --native-home
& $bench @common --label native --scenario idle --order 3 --native-home --idle
& $bench @common --label optimized --scenario idle --order 4 --idle
& $bench @common --label optimized --scenario walk --order 5 --native-home --pages
```

Use AB then BA order across blocks and a new order number for every attempt.
The two labels can use the same executable. Recheck the content and focus
targets when the UI changes. Stay on one display, avoid input during launches
and keep verification in the foreground. Inspect each observed failure before
continuing. Never count interrupted focus, unmatched pairs or a first publish
launch as clean warm evidence. Compare launch and shutdown independently.

- `--native-home` checks the native **Xbox Remote Play** heading and Tab from
  **Open Studio** to **Stop All**. Its window belongs to the host. The observer
  records module filenames locally and rejects an unexpected browser before
  the editor opens. Account actions are disabled on this verification surface.
- `--probe` settles for ten seconds and collects 30 one-second intervals.
  Its summary columns are separate from `--idle` (60 s + 120 intervals).
- `--pages` is a functional check. It asks the verification-only Marketplace
  refresh to report offline, invokes navigation controls in the owned UIA
  tree and checks visible destinations. Controller readiness requires its
  iframe and enabled Reset control. It repeats the Controller cycle 20 times,
  returns to player Home if selected, reopens Studio and records settled
  handles and threads after 15 seconds. It does not connect to a console.
- `--presentation` samples visible, minimized, restored, detached and returned
  states in an isolated Studio window. It uses two seconds to settle and six
  one-second intervals per state. Try separate empty fixtures with
  `resourceMonitoringEnabled` set to true or false in
  `Preferences/desktop-preferences.json`. Neither recording nor output starts.
- Add `--gpu-samples` to an isolated passive measurement to collect
  attributed dedicated and shared video memory. The workload driver also
  captures per-engine utilization. Missing counters remain unscored.
- For GPU sampling during a short viewer walk run
  `Watch-Soak.ps1 -HostId $verificationProcessId -Executable $exe -Csv $newFile -Minutes 1`
  in a second shell. The watcher stops with the test process. Supply only the unique
  benchmark host. The script checks the path and verification argument, then
  samples its tree and Windows GPU process counters. Missing counters remain
  blank. Keep the walk, soak and diagnostic traces outside startup statistics.
- Check runtime identity with the SHA-256 of the host, runtime, engine and
  web bundles. Different local candidates can share the same product version.
  The installed build and the isolated candidate differ in their treatment
  of settings and Marketplace launch work. Run both in the same verification
  configuration for a paired comparison.

## Win32 launch experiment

Publish the same project twice to fresh child folders of the isolated release.
The chooser has buttons for the full workspace and the existing native player
Home. It forwards the verification fixture and exits after a selection.
`--chooser --content-only` observes the dialog without opening either destination.
Report these results separately from player and editor launch scores.

```powershell
$release = (Resolve-Path 'artifacts/benchmarks/candidate').Path
dotnet publish tools/desktop/LaunchChooser -c Release -r win-x64 --self-contained true -p:PublishAot=false -o "$release/jit"
dotnet publish tools/desktop/LaunchChooser -c Release -r win-x64 --self-contained true -p:PublishAot=true -o "$release/aot"
$order = 0
foreach ($kind in 'jit','aot','aot','jit','jit','aot','aot','jit') {
  $order++
  & $bench --studio "$release/$kind/AccessRelayChooser.exe" --chooser --content-only --fixture $fixture --profile empty --label $kind --order $order --scenario chooser-content --batch chooser
  if ($LASTEXITCODE) { throw "Inspect launch $order before continuing." }
}
```

## Offline player and controller qualification

Use 64-bit Windows, the packaged MSVC GStreamer runtime, a working D3D12
decoder and `nvh264enc` for the HD workloads. Build the desktop UI and
observer first. Run from the repository root. Restore the verification
project dependencies as usual. Use a new directory for each series.

```powershell
$local = Join-Path $env:TEMP ("AccessRelay-Local-" + [guid]::NewGuid())
$gst = (Resolve-Path "$release/RemotePlay/GStreamer").Path
$tools = './tools/desktop/Benchmarks'
$w = 'src/AccessRelayStudio/WindowsVerification'
dotnet build "$w/WindowsVerification.csproj" -c Release
$helper = (Resolve-Path "$w/bin/Release/net10.0-windows10.0.26100.0/WindowsVerification.exe").Path
dotnet publish src/AccessRelayStudio/AccessRelayStudio.csproj -c Release -p:StudioPlaybackFixture=true -o "$local/Run"
$hostFile = "$local/Run/AccessRelayStudio.exe"
./tools/desktop/Verify-PlayerHandoff.ps1 -Studio $hostFile -GStreamerRoot $gst
./tools/desktop/Verify-PlayerHandoff.ps1 -Studio $hostFile -GStreamerRoot $gst -Cases models,addon -GamePacks "$release/InstalledPacks" -GameAddonTest $addonTest
& "$tools/Measure-Playback.ps1" -Studio $hostFile -GStreamerRoot $gst -Batch hdexample -Seconds 600 -Pairs 3
& "$tools/Summarize-Playback.ps1" -Directory artifacts/benchmarks/runs/hdexample -Prefix "$local/hd" -Pairs 3
& "$tools/Measure-Scheduling.ps1" -SourceHelper $helper -GStreamerRoot $gst -Directory "$local/schedule" -Prefix "$local/control" -Pairs 3
```

For the player overlay, run the fixture from an isolated profile. Leave
its windows alone during scripted input. The overlay case checks native
caption hit targets, maximize and restore, and the return from full screen
to both maximized and resized windows. The optional observer saves BMPs
of the synthetic player only, including the narrow, maximized and full-screen
states. Omit `-FrameObserver` to skip images. The buttons case simulates
foreground and background states and supplies controller samples to the
real runtime. The separate `controller` case needs a physical gamepad.
It checks detection with controller output still off.

On a Windows 11 desktop with Explorer, the optional `taskbar` case briefly
shows the two fixture buttons. It checks their separate shell identities,
independent minimize and restore, full screen, closing and reconnecting.
The fixture windows stay transparent. The test reads the two buttons
through UI Automation and sends commands only to the fixture windows.

```powershell
./tools/desktop/Verify-PlayerHandoff.ps1 -Studio $hostFile -GStreamerRoot $gst -Cases taskbar
./tools/desktop/Verify-PlayerHandoff.ps1 -Studio $hostFile -GStreamerRoot $gst -Cases overlay,buttons -FrameObserver $helper
./tools/desktop/Verify-PlayerHandoff.ps1 -Studio $hostFile -GStreamerRoot $gst -Cases controller
$env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = $gst
& $helper --direct-stream
& $helper --xbox-webrtc-loopback --watch-only
```

The watch-only test spends 75 seconds receiving audio and video without
attaching a controller or sending input. It then checks the Guide wire
report with and without output attached, followed by normal input routing.
It uses local peers and does not test the home console's timeout policy.

Use `-Cases models,addon` to test a source change during a slow model scan,
the add-on console picker, game profiles, capture, diagnostic recording
and Stop during profile changes. Pass a trusted local installation to
`-GamePacks`. The test copies all matching add-on versions to a disposable directory,
loads native add-on code and verifies the active manifest and UI. The
offline peer supplies synthetic sound and video. Drop its feed during a
second recording, check for a finalized clip and an unarmed reconnect,
then verify the reviewed report survives Stop All and clears on opt-out.
The picker case also fails the final release request with retention off.
It checks that a manual preview still identifies the original media error.
Controller output stays off.

Use `-Cases remember,picker,handoff` to focus on saved selection and
recovery. The first case connects the second synthetic console in the
editor, restarts into Player Home in a different order and tests removal.
The second holds the list, cancels it, tests failure and an empty result,
then waits out the 30-second freshness window before removing the selection.
Both interfaces must keep Connect disabled during a delayed player release.
The response trials expect exactly one automatic list lookup before
Connect. For native Home, `ListMs` measures that request from the trace.

Synthetic peers only gather loopback candidates. The checks reject
non-loopback addresses before exchange. For a fast repeat-connection
test, set `$env:GSTREAMER_1_0_ROOT_MSVC_X86_64` to the local runtime in
the test process and run `& $helper --xbox-player-reconnect --rapid`.
Omit `--rapid` to check a sustained second connection. The installed
Remote Play client still uses the actual network to reach a console.

For attended checks append `-Cases focused` or `-Cases owner` to
`Verify-PlayerHandoff.ps1`. Activate the requested verification player or
native Home within 90 seconds. The driver waits for stable foreground
ownership and sends F9 only to the verified keyboard recipient in that
window. It fails if Home has no focused control or an active stream
survives. The unattended suite tests the player key handler and menu,
the editor button and the editor keyboard shortcut separately.

The fixture build uses synthetic sign-in and media with verification-only
switches. **Keep it out of Run and production packages.** Publish a separate
normal Release without the property and check it with `Test-Release.ps1`.
The fixture flag, sender, response driver, audio hooks and media asset must
be absent from the product. Do not redirect any driver to a real account,
browser session, console, input device or recording.

`Measure-Playback` alternates automatic and forced CPU conversion. It expects
an isolated copy of the installed 2.1.16 add-on in
`artifacts/benchmarks/fixtures/one/GamePacks`. The paired check requires
six hundred seconds and 601 consecutive observations per session. It
starts capture after 120 seconds, records between seconds 390 and 400,
detaches at 492, returns at 552 and checks Stop All. Add `-Outage` to
a **separate** short batch (`-Seconds 35 -Pairs 1`) to drop the local sender
while signaling remains available and check explicit reconnect. Never mix
interruption and steady-state trials in the same summary.

Both WebRTC peers and the encoder run on this PC. Report CPU and GPU costs
as totals for that workload. `FirstRenderedMs` comes from a positive renderer
counter relative to receiver creation. Polling, decoder callbacks, a Windows
composition timestamp and an actual display refresh are different clocks
or observation points. Count video render drops, replaced observations,
recording drops and packet loss separately. The last audio and video RTP
timestamps alone cannot establish perceived A/V sync.

For at least two complete pairs, the playback summary also writes
`-pairs.csv`. Positive differences mean automatic conversion used less
of the measured resource or took less time. Each phase contributes one
median per trial. For a p95 field this is the median of the reported
rolling p95s. The same 5,000 paired resamples as startup give approximate
95% intervals. Three pairs have very low resolution. The thousands of
frames within a session do not increase the number of independent trials.

The scheduling test uses the same HD source without an on-screen player.
It pumps actual decoded frames, submits a fixed synthetic forecast with
a simulated input device and verifies the peer received down, up and neutral.
It reports 30 actions per fresh process, local handoff latency and scheduler
lock waits. Wait statistics use at most the last 256 samples per path.
Treat these as runtime checks only. They do not measure game performance,
physical controller latency, inference accuracy or speaker output.

## Timing and external observation

Publish the two minimal players to sibling directories. Keep both
publications outside the product and inspect all trimming and interop
warnings. Use matching media, runtime and display settings.

```powershell
foreach ($mode in 'jit','aot') {
  $flag = ($mode -eq 'aot').ToString().ToLowerInvariant()
  dotnet publish tools/desktop/PlayerExperiment/PlayerExperiment.csproj -c Release -r win-x64 -p:PublishAot=$flag -o "$local/$mode" --artifacts-path "$local/obj-$mode"
}
./tools/desktop/PlayerExperiment/Measure.ps1 -Directory $local -GStreamerRoot $gst -Csv "$local/player.csv" -Pairs 30
& "$tools/Measure-Response.ps1" -Studio $hostFile -SourceHelper $helper -GStreamerRoot $gst -Directory "$local/shell" -TimingOnly -Pairs 6
& "$tools/Measure-Response.ps1" -Studio $hostFile -SourceHelper $helper -GStreamerRoot $gst -Directory "$local/response" -PlayerDirectory $local -Modes full,native,jit,aot
& "$tools/Summarize-Response.ps1" -Directory "$local/response" -Prefix "$local/cues"
```

The timing-only path and the minimal player launch test use the same
320 × 180 IDR loop and Opus silence. Full Studio uses the isolated editor
bridge. Native Home uses the UI Automation provider. Launch-to-render
includes those different drivers. Compare receiver phases separately.
`HomeSignalMs` is the first desktop frame event for full Studio and
completion of the native Home setup for the native path. Neither signal
simulates the keyboard. The opt-in host trace and driver share a performance
counter. Measure first discovery through list availability, and the host
Connect command through the first positive render check. The native path
does an extra availability check before the host command. Its cost is
included in launch-to-render. All audio milestones refer to decoded data.

The response test uses an HD sender, a fake controller connection and a
silent audio sink. Thirty synthetic Down inputs toggle a dim two-state
selection and generate short audio cues at the sender. A separate process
uses Windows Graphics Capture on the verified player window. It checks a
9 × 9 center patch, saving only frame numbers, timestamps and the selection.
The output includes the last prior state, first changed state, observed
frame rate, gaps, skipped observations, dispatch and peer receipt. Use the
observer on the measurement machine. All timestamps use the same performance
counter. The exported frame table uses the first dispatch as time zero.
Retain the signed receipt minus compositor difference. The compositor
timestamp can be ahead of receipt. Require strict monotonicity within
each series and verify each observed state falls after its peer input
and before the next action. Audio timing ends at Opus decode. The two signals measure the
software path up to decode and composition. Physical input-to-light and
speaker sync remain unmeasured.

## Recording integrity and rollback

Use two normal Release builds with the same supported add-on ABI and an
untouched synthetic recording fixture created by the HD driver. The rollback
driver visits the previous build, candidate, previous build and candidate
against one new verification profile. Use trusted local builds. Before each
visit a separate verifier compares the account storage labels in the two
desktop assemblies. It loads the selected runtime with the same synthetic
account record in memory. The test uses an HTTP handler that rejects all
requests and never instantiates the Windows credential store. Keep all
original recordings local.

```powershell
$recording = Join-Path $env:TEMP 'AccessRelay-HdPlayback/hdexample/1-auto'
./tools/desktop/Verify-PlaybackRollback.ps1 -Previous $previousExe -Candidate $candidateExe -RecordingFixture $recording -SourceHelper $helper
. "$tools/Assert-DiagnosticFrames.ps1"
Get-ChildItem -LiteralPath "$recording/VisionDiagnostics" -Recurse -File -Filter diagnostic.json |
  ForEach-Object { Assert-DiagnosticFrames $_.FullName }
```

`Assert-DiagnosticFrames` checks finalization, counts, unique filenames,
compressed bytes and the decompressed size of every stored image. Export only the fixed numeric
fields in the summary scripts. Inspect every omission or interrupted run.
Keep raw traces, process inventories, screenshots, profiles, debugger
addresses, credentials, recordings and crash dumps out of reports.

## First-frame and shared-profile shutdown

Use the trusted production release built from this checkout. The script
creates offline profiles in a fresh evidence root, pins Studio and WebView2
processes by identity and sends normal close only to its verification
windows. It saves `results.csv`, `helpers.csv` and private traces there.
Run from the source root. Keep these stress cases out of timing batches.

```powershell
$check = './tools/desktop/Benchmarks/Verify-ConcurrentStartup.ps1'
& $check -Studio $candidateExe -Pairs 10
& $check -Studio $candidateExe -Single -ReuseProfile -Pairs 6
& $check -Studio $candidateExe -SharedProfile -Pairs 2
$ages = @(0,800,1200,1600,800,1600,0,1200,1200,0,1600,800,1600,1200,800,0)
& $check -Studio $candidateExe -Single -Pairs $ages.Count -FrameAgeMs $ages
& $check -Studio $candidateExe -Single -ReuseProfile -BrowserFallback -Pairs 3
```

The first case opens independent windows together. The second reuses
one profile across launches. The third waits until the first window has
a usable editor, opens another on the same cache, then checks that closing
the first leaves the other responsive. Shared helpers count against the
last client. The fourth series varies the earliest close request relative to
`desktop.firstFrame` in fresh profiles. Zero requests close once the harness
has identified the browser. Record the actual age from `desktop.close.accepted`
minus `desktop.firstFrame` on the monotonic clock. All delays inside Studio
count toward shutdown, including any time before the controller closes.
The last command simulates an unavailable process snapshot and requires
an SDK exit notification. This switch works only with tracing and an
isolated verification profile. Confirm that `NewProfileWait` occurs only
on the first, immediately closed visit and that later visits skip it.

For an older verification build without the startup dispatch
and release markers use `-Prior`. The five-second check still applies.
An additional wait captures actual late exits without clearing failures.
