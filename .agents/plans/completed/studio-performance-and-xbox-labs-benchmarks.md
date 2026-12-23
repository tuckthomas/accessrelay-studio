# Faster Studio startup, native Remote Play and Xbox Labs benchmarks

**Completed · December 15–22, 2026 · Windows x64**

**Closed December 22.** The remaining hardware, live session and Xbox Labs checks
are deferred to manual testing. The owner reports testing Studio personally.
Items marked **Deferred to manual testing** have no recorded evidence in this
plan, and no Xbox Labs comparison was measured.

**December 17.** The [accessibility and performance report](../../reports/2026-12-17-studio-access-and-performance.md)
records the current changes, package contents and outstanding evidence.
Studio `81aff41` adds [assistive input changes](../../../docs/controller/assistive-input.md)
and [offline Windows setup](../../../docs/setup/windows-setup.md). The [measurement kit](../../../tools/desktop/Benchmarks/MeasurementKit.md)
collects passive first launches and paired Xbox Labs results. There are no
eligible cold launches or Labs results yet. Physical input, spoken Narrator
and a separate clean Windows installation remain open. Earlier measurements
below belong to the builds identified with them.

**Installed December 16 at 20:32 Eastern.** The desktop shortcut and Run
junction use [Studio q16](../../reports/2026-12-16-studio-qualification.md#installed-remote-play-reporting-update)
and [NBA 2.1.17](../../reports/2026-12-16-studio-qualification.md#installed-studio-and-nba-add-on).
On a simulated interruption during recording, the add-on finalized the
recording and preserved the profile. The new [diagnostic report](../../reports/2026-12-16-studio-qualification.md#remote-play-interruptions-in-reports)
identifies a playback failure separately from an interface failure.
[Application and add-on checks](#functional-checks-for-studio-and-the-installed-nba-add-on)
cover capture, controller safety, model discovery, training and profile changes.
The installed q15 native player selected a console automatically on the live
account. The add-on recovered from a failed lookup with a simulated account.
The earlier live disconnect still needs a real-world retest.
All 16 package versions are present. The prior [q14 release](../../reports/2026-12-16-studio-qualification.md#console-recall-release)
introduced automatic discovery and saved selection. The comparison below
measured [q13](../../reports/2026-12-16-studio-qualification.md#current-installation-and-comparison).

The [qualification log](../../reports/2026-12-16-studio-qualification.md)
started with 43 open tasks. Of the 20 remaining, nine depend on Labs
or an Xbox channel change. Three cover paused cold or tray measurements.
Seven require physical equipment, Windows settings, a second system or
live sessions. The last item is closing the plan after acceptance.
The local controller, recording, playback,
reconnect, accessibility-event, package, upgrade and rollback tests are
documented there. A slow WebView2 shutdown remains measurable on immediate
close. In [30 paired launches](../../reports/2026-12-16-studio-qualification.md#paired-launches-with-installed-xbox),
full Studio reached keyboard focus in 1.97 s median and Xbox Insiders
in 4.20 s. Xbox showed its first window sooner.
[Five matched idle blocks](../../reports/2026-12-16-studio-qualification.md#five-matched-idle-blocks)
measured 0.0684% CPU and 143.20 MB for full Studio, compared with
0.5160% and 335.28 MB for Xbox Insiders.

| Remaining work | What is needed |
| --- | --- |
| Sections 1–3 | Cold trials require fresh Windows starts. Labs trials require an independently confirmed preview installation. The Xbox tray menu was inaccessible. |
| Sections 4–6 | Physical wired, wireless and paired controllers, including removal during initialization |
| Sections 7–8 | Live reconnect, second account session, physical input, speakers and a separate SDK-free Windows installation. Automatic discovery passed on the installed native player. |
| Section 9 | Packaged switch controls and recovery passed with emulation. Physical assistive technology, spoken Narrator and system display settings remain open. Channel rollback depends on a future Labs change. |

Tests that missed a target remain recorded. The check on a measurement
means the observation was made. It does not certify a release.

Make AccessRelay Studio open faster and use less idle memory than the Xbox Labs
PC app on the same computer. Preserve responsive controller input, reliable
streaming and the existing Marketplace add-ons. A returning player should be able
to select a console and start playing without first loading the editor.

Start with a measured improvement to the current C# application. Compare it with
a native home screen that can run without WebView2. Decide how much to migrate
from those results. Keep the installed Studio release available during testing.

**First working session.** Build the measurement tool in section 3 and run the
pilot against the installed apps before changing the Xbox channel. Follow
section 2 to measure Labs. Use the first Studio traces to reproduce the shutdown
delay and remove the duplicate pack scan. Benchmark those changes individually
before comparing UI designs. Save the longer qualification runs for finalists.

**Session log · December 15.** The owner is handling Insider enrollment. Leave
Labs, the Store, account prompts and channel changes alone. The installed Xbox
package changed from the inventory below to `2701.1001.45.0` at 20:38 local
time. Channel unknown. Do not attribute measurements to the previous package.
Studio is already open. Keep that instance running and exclude its entire tree.
Use the installed beta.53 executable, an isolated copy of all 15 versions and
the three controller profiles. Check the populated **Your workspace** view,
then verify keyboard focus moves from **Workspace** to **Controller** with Tab.
Keep onboarding, pilot and full idle observations separate.

- [x] Confirm beta.53, build an isolated populated fixture, and calibrate
  Studio Home with external Windows UI Automation. The accessibility provider
  is on the owned WebView2 child. Two content timeouts and two focus-routing
  failures preceded the successful calibration. Keep all five outside the pilot.
- [x] Run three warm Studio launches. All reached interactive Home, but the
  third lost WebView2 during close. Retain that failure and repeat after
  removing direct UI Automation focus on the browser child.
- [x] Repeat the keyboard pilot without direct browser focus. Include browser
  exit codes and reject helper loss even when the main window survives.
  Matched runs 12–17 verify both keyboard focus and the visible focus ring.
  All six launches and closes passed. The single scan reduced the warm median
  by 755 ms. Keep this small comparison separate from release qualification.
- [x] Finish one 60 + 120 second visible idle run. Exclude the first attempt
  (browser exited unexpectedly at 8.25 seconds, before settling completed).
  The passive rerun kept seven processes present at all 120 sampling points.
  Median private working set 239,663,104 bytes, CPU 0.9587% of 16 logical CPUs.
- [x] Trace two beta.53 scans of 407 assets (575,211,245 bytes per scan) and
  one full scan in the isolated single-scan build. Verify the installed
  2.1.16 extension, historical profiles and failure diagnostics.
- [x] Reproduce the stall with no gamepad. In the diagnostic build, callback
  unregistration took 0.24 ms and GameInput release took 8,005.80 ms. The
  standalone probe measured 8,003 ms for redist and 8,009 ms for inbox.
- [x] Test the no-gamepad change separately against the one-scan build.
  In runs 19–24 the median close fell from 8,499 to 546 ms. The 250 ms
  budget still fails. Creation with an attached controller stays eager.
- [x] Record a separate combined-candidate idle run. Median 234,244,096
  private working-set bytes, 0.9417% CPU. Both idle budgets still fail.
- [x] Check empty and 2.1.16-only fixtures separately. Verify all 38 attempt
  records, the 12 matched launches and 240 valid one-second idle intervals.
- [x] Investigate four WebView2 failures outside the matched trials. Runs
  26 and 28 returned `0xC0000005` during close with no packs on the combined
  and installed builds. Both repeats passed. December 16 dump analysis
  found the same RTSS window hook on the failing thread of all four dumps.
- [x] **Deferred to manual testing.** Validate first connection after launch, removal, queued initialization
  during shutdown, reconnect and co-pilot on hardware. The player detected
  a real USB controller during playback at 22:29 Eastern. Physical removal,
  a second controller and the wireless path remain open.
- [x] Diagnose the slow final release when GameInput actually has to run.
  The [dedicated-thread probe](../../reports/2026-12-16-studio-qualification.md#native-ownership-experiment)
  isolated the wait to native final Release, even after a 15 s hold.
  The host stays responsive while it awaits cleanup. Windows still
  takes about eight seconds on this machine when the reader is required.

See the [pilot report and sanitized measurements](../../reports/2026-12-15-studio-performance-pilot.md).

**Session log · December 16.** The owner wants the installed Xbox pilot and
is deferring only the experimental Labs build. Keep enrollment unchanged.

- [x] Check PC Gaming in Xbox Insider Hub. Manage shows **Insiders Build**
  selected for **This PC** and **XBOX Labs Build** unselected. The installed
  Microsoft.GamingApp package is `2701.1001.45.0`. About confirms
  **External Delta**, app version `main-1.0.2612.1413`. New app experience
  was on and launch at sign-in off. Label this run Insiders.
- [x] Confirm Xbox loads populated Home and ordinary close keeps the host,
  WebView2, tray and background helper resident. Separate resume from launch.
- [x] Run a passive Insiders Home idle test (07). All 120 samples had 11
  processes. Median private working set 317,960,192 bytes, CPU 0.3979%.
  Window hidden after 28 ms, host still resident after 30 seconds.
- [x] Run the installed Insiders pilot with ordinary close-to-tray enabled.
  Runs 09–11 all moved keyboard focus from Home to Library. Median resume
  2,763 ms, p95 2,916 ms. All three kept 11 processes resident at 30 seconds.
  [December 16 results](../../reports/2026-12-16-studio-xbox-pilot.md).
- [x] Run three fresh Xbox host launches (18–20) with minimize-to-tray off.
  Median interactive 3,753 ms, p95 4,160 ms. All new processes exited in
  2,297 ms median. The pre-existing XboxPcAppFT stayed resident. Restore
  minimize-to-tray and confirm the original settings and hidden Xbox window.
- [x] Recheck package and residency before extending the Insiders sample.
  At 16:38 Eastern the package was 2701.1001.45.0. Its host had exited.
  XboxPcAppFT and XboxPcTray were still present. Keep this state distinct
  from a hidden host and a complete package exit.
- [x] **Deferred to manual testing.** Test explicit tray Quit separately from close with minimize-to-tray off.
  The Windows automation surface exposed no targetable tray or Xbox menu.
  The 17:32 [tray check](../../reports/2026-12-16-studio-qualification-tray-runs.csv)
  confirmed 11 processes still present at timeout. The profile menu
  had no Quit command. The 18:56 check again found a live tray
  process with no addressable notification area. An ordinary close
  cannot stand in for this test.
- [x] Compare all four WebView2 159.0.4402.55 dumps locally. Each exception
  was in `RTSSHooks64.dll` under `RTSSCBTProc` during window creation.
- [x] Apply the RivaTuner Edge exclusion to WebView2 only. Confirm detection
  level 0 for `msedgewebview2.exe` and unchanged global level 1 via the SDK.
- [x] Repeat without UI Automation. Installed empty (12) and candidate
  with all 15 versions (13) both survived ten seconds after the browser
  appeared and closed with seven zero exit codes and no residual processes.
- [x] Verify 30 consecutive candidate close cycles (21–50). Alternate
  empty and populated Home. All 210 processes exited with code zero,
  no residual PIDs at five seconds and no new Crashpad reports.
- [x] Repeat six matched keyboard launches (51–56). Installed Studio took
  6,184 ms to interaction and 8,522 ms to exit. The candidate took 5,352 ms
  and 485 ms respectively. All six passed the visible focus and exit checks.
- [x] Retest installed Studio visible idle (57). Median private working set
  236,668,928 bytes, CPU 0.9618%. An eighth short-lived process between
  samples was included in CPU accounting. All eight exited cleanly.
- [x] Repeat candidate idle (58). Median private working set 233,621,504
  bytes, CPU 0.8935%, all eight observed processes exited cleanly.
- [x] Check all 45 Studio attempts after the profile change. All 45 hosts
  and 272 WebView2 processes exited with code zero. No new dumps appeared.
  Two focus interruptions were kept out of keyboard scores.
- [x] Run the diagnostics before and after removing the extra initial
  snapshot. Verify first input, status updates and the periodic refresh.
  The Release builds and all 79 UI tests passed.

**Optimization follow-up · December 16.** Compare with the verified
Insiders build while Labs is deferred. Keep the installed release available.

- [x] Attribute CPU in a 36 s diagnostic sample of populated Studio. Renderer
  0.44%, GPU process 0.28%, host 0.20%, browser 0.02% of machine capacity.
- [x] Isolate local navigation, inventory, bridge and Home rendering costs.
  Local navigation fell from 2,052 ms to 63 ms in the warm diagnostic pair.
  With the meter animation removed, the first 30 s probe measured 0.4329%
  with monitoring enabled. Keep short probes separate from 120 s samples.
- [x] Test waking the disconnected controller worker on device changes and
  suppress duplicate Home status. Three simulated attach/detach cycles
  passed. Run 17 measured 0.2856% visible CPU after 60 s settling, with
  monitoring enabled, versus Xbox at 0.3979%. Hardware checks remain open.
- [x] Exercise the preferred-version scan with 15 installs, an older pin,
  cancellation, a corrupted historical asset with identical timestamp and
  length, and fallback after deleting the newest version's resource.
- [x] Reduce the initial message from 112 KB to 5,316 bytes while keeping
  active setup, status, switch controls and Stop All. First two warm runs
  1,994 / 1,953 ms, CPU 0.2303% with monitoring on in run 24.
- [x] Verify an interrupted workspace request, retry, stale state and Stop
  All in Vitest. The 80 tests passed. Release publish had no warnings.
- [x] Compare full Studio against the installed release in six alternating
  blocks (25–36). All 12 passed. Median paired savings 4,103 ms to input
  and 7,995 ms to close. No hardware or channel changes.
- [x] Test the optional native Home separately. The isolated WinUI build
  used 41.29 MB and 0.0187% CPU in run 42. One process, no WebView2.
- [x] Walk the bundled editors with a simulated offline Marketplace. In
  run 41 first opening Studio took 935 ms. Visit Controller 20 times and
  return to native Home. Host handles rose during rapid switching.
- [x] Stop the viewer animation when the pose settles and release the WebGL
  resources on page exit. In run 44 all 20 visits reached an enabled Reset
  view control. Host handles started at 1,336, peaked at 1,699 and settled
  at 1,345 after 15 seconds. Track sustained use separately.
- [x] Publish the side-by-side optimized Release, copy all 15 verified fixture
  packs and pass the package layout and assembly boundary checks.
  All 81 UI tests, 34 engine checks and Windows simulated device checks passed.

**Upgrade and qualification follow-up · December 16.**

- [x] Move the old-origin lookup off the desktop startup path. Run it after
  the first interface frame in an invisible view without the command bridge.
  A fixture with a dark theme and two-switch setup accepted input before
  the lookup finished. Closing during import left the marker absent and the
  next launch retried it successfully.
- [x] Verify both settings in the running UI, preserve newer selections, and
  compare upgrade, next launch, interruption and retry with the same observer.
- [x] Install and verify the completed upgrade fix on the normal launch path.
  Runs 26–28 used the first upgraded host and the current UI. First frame and keyboard focus
  took 1,452 and 2,073 ms while restoring both preferences, 1,401 and
  1,971 ms on reopening and 1,492 and 1,922 ms with 15 packs.
  [All attempts](../../reports/2026-12-16-studio-optimization-upgrade.csv).
- [x] Verify the same first-frame timer over five separate upgrade and
  reopen pairs. All five restored both values. Median 1,408 ms on upgrade
  and 1,369 ms on reopen. [Trials and exclusions](../../reports/2026-12-16-studio-optimization-pilot.md#repeated-first-upgrade-check).
- [x] Exercise the revised full and native paths with zero, one and 15 packs
  in runs 14–20. Preserve the ownership conflict in 15 and its clean repeat.
- [x] Restore access to validated installed add-ons without a live catalog.
  Exercise the actual game page, including loading and retry. The packaged
  NBA 2K27 page opened without the catalog. The retry check used a failed
  descriptor in Vitest. [Workspace evidence](../../reports/2026-12-16-studio-optimization-pilot.md#packaged-workspaces).

- [x] Install the playback and Marketplace changes after normal close,
  match both launch paths to the clean publish, and reopen Studio.
  Repeat five upgrades and five reopens plus both 15-pack entry points.
  All [12 trials](../../reports/2026-12-16-studio-optimization-installed-pairs.csv)
  passed. The [trace](../../reports/2026-12-16-studio-optimization-installed-pairs-startup.csv)
  shows both settings copied each time. No helper remained.

## 1. Define a win

### 1.1 Set targets before collecting comparative results

The following numbers are proposed engineering targets. Apply them to the default
shipping experience with a returning user. Show full Studio, a standalone player
prototype and first-time setup in separate rows throughout the comparison.

| Metric | Proposed target | Measurement |
| --- | ---: | --- |
| Cold launch | < 1,000 ms | Median launch to interactive home on the first app launch after restart |
| Warm launch | < 400 ms | Median launch to interactive home with the app fully exited and caches retained |
| Visible idle memory | < 50 MB | Median of per-run private working sets across all app-owned processes, below 50,000,000 bytes |
| Visible idle CPU | < 0.1% | Median of per-run CPU usage as a percentage of total machine capacity |
| Clean shutdown | < 250 ms | Median accepted close to last app-owned process exit with no work to save |
| Orphaned processes | 0 | No surviving app-owned helpers five seconds after the host exits |

- [x] Score each target independently. Report the median, 95th percentile (p95),
  range, sample count and failure count alongside each result.
- [x] **Deferred to manual testing.** Compare cold launch, warm launch and idle memory directly with the measured
  Xbox Labs build. Require lower medians with a clear margin over measurement
  uncertainty for each claimed win. Report ties and regressions explicitly.
- [x] Before a release claim, confirm that p95 startup and failure rates have
  not worsened against shipping Studio. Retest a candidate with a faster median
  but slower long-tail launches. Report device-specific conclusions.
  The [30 populated blocks](../../reports/2026-12-16-studio-qualification.md#keyboard-readiness-on-the-installed-release)
  measured warm p95 of 6,576 ms original, 2,227 ms installed full and
  1,449 ms native. Each full editor had one activation interruption
  before input. No product failure in 90 scored launches. Cold and
  real playback tests remain separate release gates.
- [x] Require live playback, accessibility, controller and plugin checks in
  sections 8–9 before recommending a new default. A faster launcher alone
  qualifies only for a launcher comparison. This gate is in force. The live
  acceptance checks below are still open. Keep full Studio as the default.

### 1.2 Carry forward the evidence and its limits

- [x] Identify the starting build as Studio `1.9.0-beta.53` at
  `ed32b6fa29d00f60bc759358be4e7f58635194df` with NBA 2K27 `2.1.16`.
- [x] Observe one long-running Studio session using 47.9 MiB of private working
  set in the host and 155.6 MiB across six WebView2 processes, 203.5 MiB total.
  This sample establishes where to investigate. Re-measure after clean launches.
- [x] Trace two full pack scans before browser initialization. The 15 installed
  NBA versions declared 407 assets totaling 548.6 MiB per pass. Both passes
  covered about 1.07 GiB combined. Reusing one pass would avoid about 549 MiB
  of hashing on this installation.
- [x] Time the compiled loader with warm caches. Three pairs of full scans took
  1,708–1,730 ms. Validating only 2.1.16 took 57–59 ms. These measurements cover
  loader work alone. Some profiles can require older packs.
- [x] Test four ordinary closes in isolated verification sessions. Studio exited
  after 8.48, 8.25, 8.27 and 8.26 seconds. All six browser processes exited in
  each run. UI thread samples at 1.1 and 5.2 seconds in the fourth run showed
  `GameInputBackground.Dispose → Release → Marshal.Release`. The native cause
  and behavior during streaming still need investigation.
- [x] Reproduce these observations with the repeatable harness in section 3.
  Keep historical observations separate from results produced by that harness.

## 2. Install and measure the actual Xbox Labs preview

### 2.1 Capture the starting configuration

- [x] Record the local inventory on December 15. Windows 11 Pro build 26300,
  Ryzen 7 3800X, RTX 2070, driver 32.0.16.1088, Xbox package
  `Microsoft.GamingApp 2612.1001.23.0` and Gaming Services `39.120.8001.0`.
  Xbox Insider Hub was absent from the app inventory. Preview status is unverified.
- [x] Record the Xbox package, in-app build, sign-in setting and PC Gaming
  group. See December 16 above. The package remained at 2701.1001.45.0.
- [x] [Check the Store queue](../../reports/2026-12-16-studio-qualification.md#installed-xbox-before-the-paired-runs).
  At 17:35 Eastern Xbox was under Recent updates with **Open** and no
  visible active download. Recheck immediately before any future group change.
  About now reports External Delta `main-1.0.2612.1520` under the same
  2701.1001.45.0 package. Do not pool the earlier 1413 pilot.
- [x] Record the OS revision, RAM, storage, display resolution, refresh rate,
  scaling, power mode, network type, controller connection, audio endpoint,
  WebView2 version and competing workloads. Recheck each after any update.
- [x] Capture installed Xbox and shipping Studio pilot results under their
  actual build identities before any channel change. The original group is
  PC Gaming → Manage → Insiders Build. Launch at sign-in stays off. Minimize
  to tray was on and was restored after the fresh-host pilot.

### 2.2 Enroll and confirm the competitor build

- [x] Add a [passive paired recorder](../../../tools/desktop/Benchmarks/Measure-LabsComparison.ps1)
  and [paired report](../../../tools/desktop/Benchmarks/Compare-Labs.ps1). Keep the
  package, in-app revision, registered executable, observed image, helper
  residency, Studio fingerprint and measurement method separate across batches.

- [x] **Deferred to manual testing.** Follow [Microsoft's Xbox Labs instructions](https://labs.xbox.com/xbox-pc-app/).
  Install Xbox Insider Hub from Microsoft Store and use the test account.
  Complete the Insider terms and account prompts with the account owner.
  - [x] **Deferred to manual testing.** Open **Previews → PC Gaming → Manage**. Record the prior group,
    select **Xbox Labs**, save and wait for enrollment to finish.
  - [x] **Deferred to manual testing.** Open **Microsoft Store → Downloads → Check for updates**. Update the
    Xbox PC app. Record any other component changes that could affect the test.
  - [x] **Deferred to manual testing.** Relaunch the Xbox app. Verify the active group and package version
    against the pre-update record. Save redacted evidence of the active preview.
  - [x] If the group is unavailable or the package transition cannot be
    confirmed, mark the Labs comparison pending. Continue Studio measurements
    and retain the installed Xbox result under its verified label.
- [x] **Deferred to manual testing.** Measure first-run setup separately. Complete sign-in, dismiss tutorials
  and wait for downloads, sync and library indexing to settle before repeat runs.
- [x] Record [Microsoft's published benchmark](https://labs.xbox.com/xbox-pc-app/)
  as context. It reports 1.7 seconds to Home on an ASUS ROG Ally X20 and up to
  70% less memory relative to the November build. Measure absolute memory locally.
- [x] At the end, record the selected channel. If returning to the standard
  release, follow the documented switch back to **PC Gaming**, uninstall and
  reinstall the Xbox PC app through the Store, then verify the package, account
  access and library. Preserve installed games and the original settings.
  [Visual verification at 15:38 Eastern](../../reports/2026-12-16-studio-qualification.md#xbox-channel-at-the-end-of-the-comparison)
  showed **Insiders Build · This PC** with package 2701.1001.45.0.
  Insider Hub showed the same group at 18:52, after all five blocks.
  About still reported External Delta 1520 at 18:53. No group change
  was made, so channel restoration and reinstallation do not apply.

## 3. Build a reproducible comparison

### 3.1 Use the same external clock for both products

- [x] Add a Windows measurement tool under `tools/desktop/`. Save raw results
  under the ignored `artifacts/benchmarks/` directory. Give each run a unique
  ID, UTC timestamp, build, channel, profile, scenario, run order and outcome.
- [x] Start a monotonic timer immediately before Windows receives the launch
  request. Include activation through the normal shortcut. Record process start,
  first visible window, first meaningful content and verified interaction.
  - [x] Define interactive Home as a populated primary view that accepts a
    keyboard navigation action and visibly changes focus. Pick equivalent
    controls in advance. Record the action and observable success for each app.
  - [x] Use the same external accessibility observer or screen recording for
    both apps. Calibrate observation overhead and resolution. Review a sample
    frame by frame. Keep Studio's internal timing events for diagnosis.
    [Two isolated runs](../../reports/2026-12-16-studio-qualification.md#observer-calibration)
    verified 60 focus changes across 185 frames. Neither run is scored.
  - [x] Time opening Live Gameplay separately. In a [packaged offline visit](../../reports/2026-12-16-studio-qualification.md#packaged-editor-and-active-close)
    the Detach control appeared in 126 ms on the one-pack fixture.
    This measures the workspace only.
  - [x] Measure [live native console discovery](../../reports/2026-12-16-studio-qualification.md#actual-account-access-across-versions).
    Both installed q13 visits returned an awake, selectable console
    within 2,055 and 1,955 ms of Refresh. Record manual action time
    separately within launch-to-list measurements.
  - [x] Measure [first video and decoded audio on the live console](../../reports/2026-12-16-studio-qualification.md#first-live-playback-on-q13).
    With the console awake, q13 first presented at 15,508 ms and decoded
    audio at 15,467 ms from the start of the Connect action.
  - [x] **Deferred to manual testing.** Time audible playback and first responsive input on hardware. Include
    launch to playable session to expose deferred work.
- [x] Track the process tree from launch through exit using process IDs and
  creation times. Account for packaged activation, processes started by brokers,
  WebView2 groups, detached windows, the player and any optional host.
  - [x] Capture pre-existing processes. Report shared Windows or Gaming Services
    separately. Flag ambiguous ownership. Keep every private helper in the total.
  - [x] During each sample, sum private working-set bytes across owned processes.
    Report private committed bytes and GPU memory separately. Record startup
    peak, steady state, minimized usage and memory after returning from play.
    [63 adapter readings](../../reports/2026-12-16-studio-qualification.md#process-and-gpu-memory)
    supplement the idle samples and post-playback measurements.
  - [x] For visible idle, return to Home, allow 60 seconds to settle, then sample
    once per second for 120 seconds. Use the median of simultaneous totals.
    Derive CPU usage from summed process CPU time divided by elapsed time and
    logical processor count. Account for short-lived processes.
  - [x] Track close request, any confirmation, window disappearance, host exit
    and final helper exit. Recheck ownership five seconds later. Record a tray
    process or suspended package as resident. Count a host that hangs past the
    timeout as a failed close even if its window has disappeared.
    [Both close behaviors](../../reports/2026-12-16-studio-qualification.md#installed-xbox-before-the-paired-runs)
    are recorded. See the separate open **explicit tray Quit** task in the
    December 16 log. No ordinary close qualifies as Quit.

### 3.2 Run the comparison in stages

- [x] First run a three-launch pilot per installed build to verify all markers. Set a
  30-second timeout for an idle close and retain diagnostics on failure.
- [x] Complete 30 warm launches for each path in the optimized Release,
  runs 45–104. Check 60 focus changes, all 240 process exits, and no
  residuals after five seconds. Absolute costs and paired intervals are in the
  [optimization report](../../reports/2026-12-16-studio-optimization-pilot.md).
- [x] Complete 5 matched idle trials per path. Runs 107–116 covered 1,200
  one-second intervals. Full Studio used 157.90 MB and 0.2336% CPU. Native
  Home used 41.54 MB and 0.0090% CPU. Check the paired intervals in the
  report. Both paths beat the installed Xbox pilot on this fixture.
- [x] Separate passive setup and [keyboard calibration](../../reports/2026-12-16-studio-qualification.md#installed-measurement-procedure)
  from the installed comparison. Retain the 16 calibration attempts and
  check that a lost foreground grant cannot be counted as a successful
  key press. Verify that the audit rejects skipped and duplicate trials.
- [x] Complete 30 warm launches for each Studio finalist and the original.
  The [populated audit](../../reports/2026-12-16-studio-qualification-warm-attempts.csv)
  recorded two interruptions before input, 90 scored attempts and
  [450 clean exits](../../reports/2026-12-16-studio-qualification-warm-exit.csv).
  The empty fixture also passed its six complete three-build blocks.
  Count the original beta.53 [one-pack XAML failure](../../reports/2026-12-16-studio-qualification.md#one-pack-failure-on-the-original-distribution)
  in the launch failure rate. It occurred before any key. The original
  observer missed the final exit and recheck. Retain both as unknown.
  A [q13 follow-up](../../reports/2026-12-16-studio-qualification.md#installed-q13-and-original-startup-follow-up)
  retained 66 attempts, 20 complete blocks, two interruptions before key
  dispatch and one original-build interaction failure. All 330 processes
  exited cleanly. This follow-up stopped during block 21.
- [x] **Deferred to manual testing.** Collect at least 20 cold launches per finalist. Expand the sample if
  variability makes the result inconclusive. Use a matched subset of
  at least five launches per build for long idle sampling.
  The [Studio matrix driver](../../../tools/desktop/Benchmarks/Measure-StudioMatrix.ps1)
  rotates the preserved original, full Studio and native Home. It stops on
  an error and separates interactive, passive, idle and diagnostic runs.
  For the installed candidate use 30 complete populated blocks, five
  60 + 120 second idle blocks and six warm blocks for each smaller
  fixture. Retain interruptions, with the preceding incomplete block
  excluded from paired differences. A passive Home reading cannot replace
  the keyboard result or a cold trial.
- [x] For warm Studio trials, verify full process exit, wait the same interval
  and relaunch. [Check every process again at five seconds](../../reports/2026-12-16-studio-qualification-warm-exit.csv).
  Measure [resuming a resident Xbox app](../../reports/2026-12-16-studio-xbox-pilot.md)
  separately. A new Xbox host with a pre-existing helper is a third case.
- [x] Link each first-launch attempt to a unique boot receipt. Report
  missing and failed trials in the [first-launch summary](../../../tools/desktop/Benchmarks/Summarize-Cold.ps1).
  The accessible-control timestamp is separate from verified keyboard input.
- [x] **Deferred to manual testing.** Use one candidate per fresh Windows restart for each cold trial. Keep
  normal disk caches and user data.
  The [cold launch guard](../../../tools/desktop/Benchmarks/Measure-Cold.ps1)
  rejected this Windows session because it already contains benchmark runs
  and open apps. The last Windows start was November 13. No restarts were
  requested and no warm launches were reclassified.
- [x] Extend the Insiders pilot on this installation with [30 fresh-host
  pairs against full Studio](../../reports/2026-12-16-studio-qualification.md#paired-launches-with-installed-xbox).
  Xbox showed the window first. Studio reached populated Home in 1,807 ms
  median and accepted a key in 1,966 ms. Xbox took 3,303 and 4,203 ms.
  All 539 new processes exited. One pre-existing Xbox helper remained.
- [x] Rotate Xbox before and after Studio across five idle blocks. Count
  resident helpers and restore the tray setting. Keep an Xbox package
  with pre-existing helpers out of full-exit scores.
  [All 20 visits](../../reports/2026-12-16-studio-qualification.md#five-matched-idle-blocks)
  passed, with 2,400 foreground intervals. All 86 Studio processes
  and 60 new Xbox processes exited cleanly. The previously running
  XboxPcAppFT stayed resident. The tray option is on again.
  [After restoration](../../reports/2026-12-16-studio-qualification.md#xbox-settings-after-the-series),
  Xbox hid in 18 ms and retained 11 processes at 30 seconds.
  The startup toggle remained off.
- [x] Alternate or randomize build order in matched blocks. Keep power, display,
  account state, connectivity, library state and background activity comparable.
  Log updates, network failures and interruptions. Keep failed attempts in the
  report and explain each excluded observation.
- [x] Compare shipping Studio, installed full Studio and native Home with no
  packs, only NBA 2K27 2.1.16 and all 15 versions. Use the populated
  profile for the headline result. The [profile comparison](../../reports/2026-12-16-studio-qualification.md#effect-of-pack-count)
  covered 129 attempts, 126 scored launches and 630 clean process exits.
  Median full Studio readiness was 1,880, 1,902 and 1,978 ms respectively.
- [x] **Deferred to manual testing.** Add verified Labs to the comparison with installed Xbox and the
  three Studio variants when the owner elects to change channel.
- [x] Use `--ui-verification-data` with a separate test directory for repeatable
  fixtures. Recheck finalists in normal release mode. The
  [verification configuration](../../../src/AccessRelayStudio/Desktop/DesktopEnvironment.cs)
  redirects data and the host skips Marketplace refresh during verification.
  Full Studio was retained as the default and reopened through the normal
  desktop shortcut. The player and chooser remain experiments.
- [x] Report absolute values, paired differences and percentage savings relative
  to the named comparator. Estimate 95% intervals by resampling matched blocks.
  Treat improvements inside timing resolution or intervals crossing zero as
  inconclusive. Keep cold, warm, first-run and resumed sessions separate.

## 4. Diagnose and reduce the eight-second shutdown delay

### 4.1 Isolate the blocking call

- [x] Add opt-in duration and thread markers around
  [CloseAsync](../../../src/AccessRelayStudio/DesktopWindow.xaml.cs),
  [StudioRuntime.Dispose](../../../src/AccessRelayStudio/StudioRuntime.cs) and
  [GameInputBackground.Dispose](../../../src/AccessRelayStudio/Input/GameInputBackground.cs).
  Time service shutdown, polling-thread join, callback unregistration, individual
  device and input releases, WebView2 close and final process exit.
- [x] Extend the existing [input probe](../../../src/AccessRelayStudio/Input/Probe/Program.cs)
  to time create, bind, poll, unbind and dispose without the UI. Compare the
  redistributable and inbox GameInput paths when available. Record the backend
  and runtime version used by Studio in each run.
- [x] Reproduce without a controller. Compare immediate close with a held
  reader. Capture stacks during slow releases and check for an outstanding
  callback, pending worker or owner-thread dependency.
  [Stack captures](../../reports/2026-12-16-studio-qualification.md#controller-shutdown)
  found both exported API paths in GameInputRedist waiting during Release,
  with a dispatcher blocked in COM. No usable physical gamepad was present.
- [x] **Deferred to manual testing.** Repeat with one wired controller, wireless, hot-unplug during close
  and a co-pilot pair. Include both immediate and sustained use.
  Rechecks at 17:52 and [20:16 Eastern](../../reports/2026-12-16-studio-qualification.md#installed-gameplay-recovery-and-physical-input)
  enumerated zero Windows.Gaming.Input gamepads
  and zero raw controllers. At 22:29 the isolated player detected a USB
  Elite Series 2 before controller output was enabled and stopped cleanly.
  GameInputSvc was running and GameInputRedistService remained in
  Stop Pending. No service changes.

### 4.2 Correct ownership and verify termination

- [x] Fix the demonstrated cause. Keep references alive through the last
  callback, stop new reads, neutralize output, drain pending work and release
  each owned resource exactly once. Preserve the native API's thread requirements.
  Opening the unused native reader is eliminated for disconnected, ambiguous
  and valid HID paths. A required reader still waits for Windows Release.
- [x] Keep the UI responsive while shutdown completes. If resource ownership
  moves to a worker, test its entire lifetime there and await completion.
  Never skip cleanup, terminate unrelated browser processes or treat hiding
  the window as success.
  [Both shells](../../reports/2026-12-16-studio-qualification.md#window-responsiveness-and-release)
  answered 37/37 checks during real eight-second releases and exited cleanly.
- [x] Exercise repeated Close and startup cancellation at window visibility
  and during browser initialization. [All six attempts](../../reports/2026-12-16-studio-optimization-pilot.md#recovery-and-startup-cancellation)
  accepted shutdown once, with no surviving processes.
  The [published q13 retest](../../reports/2026-12-16-studio-qualification.md#cancelling-startup-in-the-published-build)
  passed all six again. Cancellation took 152–241 ms at window visibility
  and 570–637 ms with the browser initializing. No first-use wait ran.
- [x] Test an immediate close on fresh, reused and shared browser profiles.
  The [stress test](../../reports/2026-12-16-studio-qualification.md#early-close-and-simultaneous-launch)
  found late runtime exits and a wait on a second client. Check both the
  five-second residual count and total close time. Some quick exits still
  exceed five seconds even after restoring profile ownership.
- [x] Isolate the six-second delay on fresh profiles. Compare 60 early
  requests and 16 [interleaved request times](../../reports/2026-12-16-studio-qualification.md#immediate-close-on-a-new-profile).
  Five of eight closes under 820 ms were slow. All eight requested
  after 1.2 s finished within 1.12 s. Include any mitigation in exit time.
- [x] Check why the installed host outlived its browser by 639 ms median.
  Compare an explicit wait on the browser processes with the SDK event.
  Retest the last helper, shared windows, interrupted startup, normal
  launch and active sessions before changing the installation.
  The [passive comparison](../../reports/2026-12-16-studio-qualification.md#installed-versus-direct-wait)
  found no measurable improvement from waiting on both signals.
  [Separating the worker signal from UI resumption](../../reports/2026-12-16-studio-qualification.md#separating-worker-and-ui-timing)
  found delays of up to 381 ms on five reopens. Subscribing to the SDK
  only for fallback reduced that gap to 1–10 ms in eight reopens.
  In q13, 19 of 20 fresh profiles closed within 2.08 s, one took 7.98 s.
  All 120 helpers exited. The first two shared windows closed in 257
  and 238 ms without disrupting the second window.
  A [matched shader cache test](../../reports/2026-12-16-studio-qualification.md#testing-a-possible-shader-cache-delay)
  reproduced the long wait on five of six fresh profiles in each
  condition. Keep GPU behavior unchanged.
  [Ten passive pairs](../../reports/2026-12-16-studio-qualification.md#current-installation-and-comparison)
  cut median exit from 1,081 to 731 ms. Paired savings were 308 ms,
  95% interval 54–412 ms. Both failed the 250 ms target. Cancellation,
  active-session, shared profile and real account checks passed.
  In the [installed keyboard runs](../../reports/2026-12-16-studio-qualification.md#shutdown-by-process),
  the median wait from last browser exit to host exit was 212 ms.
  The last browser alone took at least 592 ms after Close.
- [x] Repeat Close with a detached player, active streaming, voice, recording,
  unsaved changes, rejected discard and retry.
  Verify cancellation leaves the session usable and accepted close saves data.
  [Two sessions](../../reports/2026-12-16-studio-qualification.md#closing-an-active-desktop-session)
  exercised real WM_CLOSE with unsaved edits, a detached window capture,
  silent voice playback and diagnostic recording. All 51 images were intact.
  The [q13 retest](../../reports/2026-12-16-studio-qualification.md#packaged-editor-and-active-close)
  verified 51 more. Both accepted closes completed in under a second.
  [Direct local WebRTC](../../reports/2026-12-16-studio-qualification.md#active-webrtc-and-first-use-after-shutdown)
  also passed the sequence in two launches, with 36 more verified images.
- [x] Run 30 ordinary open/close cycles without streaming or attached pads.
  Median 483 ms, p95 611 ms, worst 2,225 ms, zero residuals. None met 250 ms.
  Verify with `tools/desktop/Benchmarks/Verify-Cycles.ps1`.
- [x] Confirm a fresh launch can reclaim input, audio and the player after use.
  Check user prompts and final file writes separately from the idle close.
  The second process acquired a new native input reader, silent voice
  preview and WebRTC player. Actual controller attachment is covered in 4.1.

## 5. Reduce startup work in the existing application

### 5.1 Validate each required package once

- [x] Instrument [GamePackLibrary](../../../src/AccessRelayStudio/Core/GamePackLibrary.cs)
  with counts for discovered versions, manifests read, asset bytes hashed,
  validation failures and elapsed time. Separate profile migration and assembly
  loading from file validation.
- [x] Replace the duplicate scans in
  [InstalledGamePlugins.Reload](../../../src/AccessRelayStudio/Core/InstalledGamePlugins.cs)
  and [DesktopControllerService](../../../src/AccessRelayStudio/Desktop/DesktopControllerService.cs)
  with a shared, immutable inventory for each refresh. First demonstrate identical
  package selections, diagnostics and profile behavior with one full scan.
- [x] Then separate cheap manifest discovery from full validation. Group
  compatible packages by game using the existing version ordering. Validate
  the preferred implementation and any exact versions needed by the active
  profile. Defer other versions until requested.
  - [x] Keep metadata from unverified packages inert. Before use, check schema,
    API and contract versions, file boundaries, declared sizes, hashes and Lua
    constraints. Preserve resource checks when serving executable content.
  - [x] Match current selection and error behavior for invalid newest versions,
    incompatible or missing dependencies, failed factories and pinned profiles.
    Keep historical installs and user profiles intact.
    The 2.1.16 extension check compared both scanners on an invalid factory,
    contract and missing assembly, then verified recovery after removal.
  - [x] Rebuild affected entries after import, update or removal. Coalesce
    concurrent requests and reject stale results. Recheck changed files even
    if timestamps match. Keep active sessions on a consistent version.
    [Six pairs](../../reports/2026-12-16-studio-qualification.md#selective-add-on-refresh)
    reduced median validation from 788 to 57 ms. Same-timestamp tampering,
    cancellation, exact pins, live catalog import and removal checks passed.
- [x] Extend `GamePackVerification`, `InstalledPluginVerification` and
  `MarketplaceVerification`. Cover empty, single and 15-version installs,
  an older profile, changed assets, missing files, concurrent refresh and
  an interrupted import. Assert that rejected code never runs.

### 5.2 Make the home screen usable earlier

- [x] Add timings for each service constructor, profile migration, browser
  environment, navigation, initial state transfer, first render and first input
  in [DesktopWindow](../../../src/AccessRelayStudio/DesktopWindow.xaml.cs).
- [x] Start WebView2 initialization on its owning UI thread while independent
  file work runs in the background. Apply results on the correct thread and
  preserve the [WebView2 threading model](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/threading-model).
  Additional controller profile work is in validation. Reads in the prior
  [12 launch traces](../../reports/2026-12-16-studio-qualification-prior-stages.csv)
  were part of a 108–178 ms migration phase. The candidate starts a read-only
  task during construction and checks for concurrent edits before conversion.
- [x] Replace the all-service dependency of `app.bootstrap` and `Snapshot()`
  with a minimal home state and explicit loading, ready, unavailable and retry
  states. Preserve active profile names, status, errors and Stop All.
- [x] Delay audio-device enumeration, capture-source discovery, model discovery
  and editor initialization until first use or an explicit setting requires
  them. Keep assistive input available at launch for users who rely on it.
- [x] Keep Marketplace refresh, full inventory inspection and network requests
  outside the first interaction. Cap background work during connection or live
  play. Cancel stale work on retry, window close and profile changes.
  The [desktop host](../../../src/AccessRelayStudio/DesktopWindow.xaml.cs)
  cancels delayed and active automatic refreshes. Imports scan on a worker
  and recheck revision and idle state before activation. Verify the live
  timing during the controlled playback checks in section 8.
- [x] Exercise offline launch with no gamepad, a corrupt profile, unavailable
  WebView2 storage, close during initialization and repeated Retry. Confirm
  native recovery before React loads, scripts paused and output off.
  [Recovery evidence](../../reports/2026-12-16-studio-optimization-pilot.md#recovery-and-startup-cancellation).
  Verify an absent runtime on the clean machine in section 9.

## 6. Reduce WebView2 work in full Studio

### 6.1 Load each workspace on demand

- [x] Use the production build to record entry JavaScript bytes, parse time,
  requests and first navigation cost. Inspect [App.tsx](../../../src/AccessRelayStudio/DesktopUi/src/App.tsx)
  for imports shared with the home screen.
- [x] Keep Home, navigation, announcements, error recovery and emergency
  controls immediately available. Split Controller, Live Gameplay, Training,
  Voice, Marketplace, Settings and add-on views into on-demand modules.
- [x] Update the [game plugin registry](../../../src/AccessRelayStudio/DesktopUi/src/game-plugins/registry.tsx)
  to import the selected game's UI when needed. Share one React instance and
  keep the existing checked module URLs and host contracts. Cancel stale requests
  and allow retry after a failed import or version change.
- [x] Verify the existing controller viewer stays unloaded until Controller
  opens. On exit, stop animation and release viewer resources. Repeat navigation
  20 times and inspect retained frames, event listeners, GPU memory and handles.
- [x] Test the first visit to every page offline. Preserve keyboard focus,
  switch navigation, loading announcements, drafts and an accessible retry.
  Report first-use delays alongside any improvement to launch time.

### 6.2 Keep idle work proportional to visible activity

- [x] Trace serialized UTF-8 bytes and UI-thread allocations during each
  bridge post. In diagnostic run 14, a 112,232-byte full snapshot followed
  the initial 112,101-byte response by 36 ms.
- [x] Start the five-second clock after a successful bootstrap post. Verify
  with runs 59–61. The prior full refresh at 28.8 ms was absent on short
  retest and the first periodic full snapshot arrived at 5,141 ms. Status
  messages continued throughout.
- [x] Count messages, serialized bytes, allocations and renders per minute for
  the current 250 ms status loop, five-second snapshots and command responses.
  Preserve the existing hidden and minimized checks.
- [x] Send state changes in batches. Deliver disconnects, faults, Stop All
  and recording transitions promptly. Limit high-rate telemetry to visible
  consumers. Keep time-sensitive input and processing on native workers.
  The combined status and urgent command responses are separate. The
  hardware checks remain open under sections 4 and 8.
- [x] Retain a full snapshot for bootstrap, reconnection, missed updates and
  reattachment. Test event ordering, duplicate delivery and switching between the
  main and detached windows. Verify background capture continues when requested.
- [x] Measure visible, minimized, detached and restored sessions with workspace
  monitoring enabled and disabled. Compare with [Microsoft's WebView2 guidance](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/performance).
  Re-run section 3 before attributing any savings to the UI changes.
  [Window transitions](../../reports/2026-12-16-studio-optimization-pilot.md#window-transitions)
  cover both settings and reattachment. Short probes do not support a new idle claim.
- [x] Reconcile the [browser and host totals](../../reports/2026-12-16-studio-qualification.md#browser-and-host-at-idle)
  during the five paired blocks. WebView2 accounted for 53.95% of full
  Studio idle CPU and 85.49 MB. The host alone used 57.82 MB. The
  50 MB target still fails. This comparison cannot isolate WinUI.

## 7. Prototype a native home screen and optional full Studio host

### 7.1 Prove the smallest usable native experience

- [x] Package the native WinUI preview under the `--native-home` flag
  without changing normal launch. Use the same host and connection service,
  postponing WebView2, controller input and plug-in loading on this path.
- [x] Build a selectable prototype in a separate release output. Start with
  C# and a native Windows window. Evaluate standard accessible Win32 controls
  first and use DirectComposition where measured rendering demands it.
  The first comparison uses the existing WinUI window with native controls.
  It avoids adding a second HWND owner or custom drawing for the controls.
  The [standalone Win32 chooser](../../reports/2026-12-16-studio-optimization-pilot.md#win32-launch-experiment)
  is a separate experiment. Keep selection costs separate from the player.
- [x] Provide account state, sign-in, sign-out, console selection, refresh,
  connect, disconnect, reconnect, settings, Stop All and **Open Studio**.
  Implement no-console, offline, expired sign-in, busy console and missing
  media-runtime states with keyboard-accessible recovery.
- [x] Extract the reusable connection lifecycle from
  [DesktopXboxRemotePlay](../../../src/AccessRelayStudio/Desktop/DesktopXboxRemotePlay.cs).
  Preserve the existing [account](../../../src/AccessRelayStudio/RemotePlay/XboxHomeAccount.cs),
  [console discovery](../../../src/AccessRelayStudio/RemotePlay/XboxHomeService.cs)
  and [connection](../../../src/AccessRelayStudio/RemotePlay/XboxRemoteConnection.cs)
  behavior. Keep window ownership and UI prompts in the presentation layer.
  [XboxPlaybackOwner](../../../src/AccessRelayStudio/RemotePlay/XboxPlaybackOwner.cs)
  serializes connection ownership and teardown for both surfaces. The
  dispatcher still creates, presents and destroys the owned player window.
- [x] Discover consoles automatically on entering signed-in Remote Play
  in either interface. Keep Open Studio, cancellation and Stop All available.
  Avoid repeated requests during one check or on ordinary editor startup.
- [x] Remember only the last successful connection across restarts. Match
  against the current account's fresh list. Never start playback or switch to
  another console automatically. Clear the preference on sign-out or expiry.
  [An isolated restart](../../reports/2026-12-16-studio-qualification.md#automatic-console-selection)
  confirmed the editor saved the connected console, ignored a later failed
  connection and selected it after reordering on Player Home.
- [x] Publish the [console recall update](../../reports/2026-12-16-studio-qualification.md#console-recall-release)
  as a normal Release and rehearse restoring the preceding build.
- [x] Verify both pickers with delayed, empty, reordered, missing and failed
  console lists. Confirm delayed release after an interrupted session.
  The [verification builds](../../reports/2026-12-16-studio-qualification.md#console-recall-release)
  exercised stale selection and recovery without connecting to a replacement.
- [x] Install the console recall update and verify both normal launch paths.
- [x] Verify automatic discovery and selection on the live account after
  installation without pressing Refresh. The installed q15 native player
  reported exactly one lookup and a selected console at 20:13 Eastern.
  No button was pressed and playback did not start.
- [x] Let a returning user choose a console while discovery refreshes. If
  showing cached names, label their age, separate accounts, confirm availability
  before connecting and clear state on sign-out. Never cache transfer tokens.
  The [native UI](../../../src/AccessRelayStudio/Desktop/NativeRemoteHome.cs)
  shows the last successful check. Both surfaces keep names in memory and
  save only a digest for a successful connection. The account
  service tests use an isolated HTTP fixture. Hardware validation is separate.
- [x] Exercise native recovery in the isolated fixture. Expired sign-in,
  missing GStreamer, zero consoles, an offline request, cancellation and
  a busy-console response all passed with simulated account and remote
  events. [Normal signed-in discovery](../../reports/2026-12-16-studio-qualification.md#actual-account-access-across-versions)
  also passed with the real account across rollback and reinstall.
- [x] Build the offline Windows x64 setup and share GStreamer discovery
  between setup and Studio. The build did not exercise a clean OS.
- [x] **Deferred to manual testing.** Exercise those recovery states on the native screen with the real account,
  a console and a second signed-in session. Check a missing media runtime
  on the clean installation.
- [x] Log modules and processes at idle. Confirm the native home path can run
  without creating a browser, loading plugin assemblies, starting inference,
  initializing GStreamer or launching device helpers it does not need.

### 7.2 Test what ahead-of-time compilation actually buys

- [x] Compare the same self-contained Win32 chooser with and without AOT.
  Four passive pairs showed no resolvable content-time advantage. AOT reduced
  peak private working set and package size. Keep connection and clean-PC
  testing open. Do not count the chooser as an interactive player.

- [x] Publish the same minimal shell in normal .NET Release and C# Native AOT
  configurations. Hold features, assets and test data constant. Compare startup,
  memory, package size, diagnostics, installation and first connection.
  [30 alternating pairs](../../reports/2026-12-16-studio-qualification.md#native-compilation-experiment)
  passed using the same H.264 / Opus WebRTC loopback peer. The first-video
  confidence interval included zero. Live sign-in stays outside this shell.
- [x] Inventory [reflection, trimming, serialization, COM and Windows interop](../../reports/2026-12-16-studio-qualification.md#what-each-publish-must-keep).
  Review [all 125 initial warnings](../../reports/2026-12-16-studio-qualification.md#warning-review).
  The two minimal builds now publish cleanly.
- [x] **Deferred to manual testing.** Test sign-in, credential access, accessibility and playback on a clean
  Windows machine without a developer SDK. Windows Sandbox was unavailable
  on the test PC and this account could not access Hyper-V guests.
- [x] Isolate full and partial ReadyToRun against the same desktop before
  choosing a publish setting. The [18-pair retest](../../reports/2026-12-16-studio-qualification.md#desktop-precompilation)
  saved 190 ms to accessible Home (95% interval 142–213 ms). The two
  partial options were inconclusive. Keep keyboard timing separate.
- [x] Keep dynamic add-on loading in the regular .NET host.
  [Native AOT limitations](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/)
  conflict with the existing `PluginLoadContext.LoadFromStream` path. Keep
  a normal .NET shell build available if compatibility or savings disappoint.
- [x] Compare against the optimized full Studio build. Isolate the effect of
  avoiding WebView2 from the effect of changing compilation. Record which
  improvements survive opening the editor and starting a stream.
  [Six same-binary shell pairs and 30 compilation pairs](../../reports/2026-12-16-studio-qualification.md#separating-the-editor-from-compilation)
  separated 121.2 MB of paired playback savings on the editor-free path
  from 5.78 MB for AOT alone. Opening the editor brings its six helpers
  back. The optional editor retires after returning to native Home.

### 7.3 Preserve one active session across both interfaces

- [x] Start the existing Studio host only when editing, training, Marketplace,
  voice or plugin functions need it. Reuse the existing [.NET and React plugin
  contracts](../../../docs/extensions/installed-game-plugins.md), Lua profiles and installed
  resources. Do not require a Marketplace republish to open older setups.
- [x] Choose one owner for the Xbox session, player window, input devices and
  output. Keep per-frame data, input sampling and scheduled controller actions
  local to their owner. Prove that opening Studio cannot create a second stream.
  [Simulated sessions](../../../src/AccessRelayStudio/WindowsVerification/XboxHomeServiceChecks.cs)
  rejected the second start before allocation. Stale close, transport loss,
  cancellation and deliberate reconnect were tested. Validate the live path
  during the following handoff test.
- [x] If a second process is needed, define a versioned, user-scoped local
  command channel with bounded messages, cancellation, timeouts and reconnect.
  Exchange only required state. Keep credentials within the account owner.
  Not applicable to this prototype. Player Home and the editor share a
  single desktop host and desktop vision service. No IPC was added.
- [x] Test switching between home and Studio during playback, closing either
  window first, signing out, version mismatch and unexpected host exit.
  Neutralize lost output ownership and prevent automatic re-arming.
  [Local handoff and abrupt loss](../../reports/2026-12-16-studio-qualification.md#loss-of-the-playback-owner)
  passed with the real player and a synthetic account. Six browser helpers
  exited, and the restart required explicit reconnect. Physical testing
  remains separate.
- [x] Include every host in memory and exit measurements. Record the first cost
  of opening full Studio and verify unused helpers exit after returning home.
  The [initial walk](../../reports/2026-12-16-studio-optimization-pilot.md#optional-home-and-the-editor)
  found that the editor remained allocated. An idle editor now closes after a
  five-second grace period on Player Home. The [repeat](../../reports/2026-12-16-studio-qualification-handoff.csv)
  fell from seven processes to one, at 171 MB during local playback.
  Editor re-entry kept the same stream and window.
- [x] Record a decision to keep the optimized host, ship a separate lightweight
  player or adopt native Home by default. Base the choice on measured results,
  accessible feature coverage, deployment complexity and the cost of switching.
  [Keep optimized full Studio as default](../../reports/2026-12-16-studio-optimization-pilot.md#decision).
  Native Home remains an opt-in preview pending live acceptance.

## 8. Prove that faster startup carries through to gameplay

### 8.1 Compare equivalent local-console sessions

- [x] **Deferred to manual testing.** Check whether the verified Xbox Labs build supports the same home-console
  Remote Play flow. If it opens a browser, identify and count that browser
  session separately. If the workload is unavailable, mark the Labs streaming
  comparison unavailable and use shipping Studio as the control. Keep cloud
  gaming in its own category.
- [x] **Deferred to manual testing.** Match console, wired or wireless route, game scene, resolution, refresh
  rate, controller, audio output, player size and power state. Separate
  console wake-up from reconnecting to an already awake console.
  Two home sessions ended after roughly a minute. The new
  [watch-only WebRTC test](../../reports/2026-12-16-studio-qualification.md#watching-without-controller-output)
  passed 75 seconds locally. The live disconnect remains unresolved.
- [x] Restrict the synthetic WebRTC test peers to loopback before gathering
  addresses. Check the actual candidates and Windows Firewall events, keeping
  production Remote Play networking and Windows rules unchanged.
  [Windows recorded no new rules](../../reports/2026-12-16-studio-qualification.md#local-network-prompts-and-player-reconnect)
  during CPU, GPU, reconnect and packaged two-console checks.
- [x] Run at least three paired sessions of ten minutes each. Record the
  negotiated stream format, decoder, time to first presented frame, frame
  pacing, dropped frames, network latency, jitter, packet loss, audio gaps,
  A/V sync, CPU, GPU and peak memory. Flag unavailable metrics explicitly.
  [Three ten-minute pairs](../../reports/2026-12-16-studio-qualification.md#three-paired-1080p60-sessions)
  rendered 216,508 frames. All 51 processes exited and all 3,587 recorded
  images decompressed. The player reported zero render drops and no packet
  loss. The analysis queue replaced 24 observations. There were 12 long
  video callback intervals and six initial audio gaps above 50 ms. Separate
  those from player drops. Real console measurements are separate from
  physical speaker timing.
- [x] Use synchronized external observation for input-to-visible-response
  latency. Repeat the same menu action at least 30 times per build. Record
  capture frame rate and uncertainty. Keep controller dispatch timestamps,
  network round trips and decoded frame age as separate diagnostics.
  [Four local player paths](../../reports/2026-12-16-studio-qualification.md#input-to-the-captured-player-window)
  each completed 30 synthetic selections. All 120 reached the receiving
  peer, changed the captured player and generated a decoded audio cue.
  The 37.8–39.5 ms medians were too close to rank at 56.5–56.9 captured
  frames/s. Physical input-to-light and speaker checks remain separate.
- [x] Prevent stale connected messages when media ends before cleanup.
  Keep Connect disabled until the previous session releases its player.
  Verify the [editor controls](../../../src/AccessRelayStudio/DesktopUi/src/pages/RemotePlayPage.test.tsx)
  through the transition and require an explicit reconnect.
- [x] Resolve the [repeat connection routing failure](../../reports/2026-12-16-studio-qualification.md#local-network-prompts-and-player-reconnect).
  The second video track could be mistaken for audio. Ten rapid new
  sessions and both standard player checks passed with the corrected
  media and video-statistics selection.
- [x] Test minimize, restore, detach, player close, network interruption,
  reconnect and a second connection after shutdown. Check for stale frames,
  silent audio, duplicate windows, retained sessions and stuck input.
  [Two sender interruptions](../../reports/2026-12-16-studio-qualification.md#interrupted-media-and-explicit-reconnect)
  released the old player in 10.56 / 10.41 s, down from 26.69 s. Both
  manually reconnected, showed a fresh shared preview, advanced audio,
  video and capture, then released every session. The local handoff
  tests also covered minimize, restore and a second launch. A physical
  console outage and audible playback remain under the live checks.

### 8.2 Protect Studio-specific workloads

- [x] Run playback alone, then repeat with capture, recording and the installed
  NBA add-on. Verify the profile, controller tuning, calibration data and saved
  clips survive upgrade and rollback. Keep output disabled during passive tests.
  The [four production visits](../../reports/2026-12-16-studio-qualification.md#playback-data-across-upgrade-and-rollback)
  verified all 638 hashes and decoded 598 recorded frames each time.
  These data came from the local HD stream and installed 2.1.16 add-on.
- [x] Compare automatic and CPU conversion under the same settings. Review
  frame freshness, readback, processing time, controller scheduling and dropped
  observations using [runtime profiling](../../../docs/development/runtime-profiling.md).
  Compare only compatible settings and capture contexts.
  [Six HD capture runs and 180 scheduled actions](../../reports/2026-12-16-studio-qualification.md#capture-and-controller-scheduling)
  verified fresh frames and neutral reports. Both modes met every simulated
  deadline. The automatic route used 1.83 percentage points less CPU during
  capture and reduced median paired frame age at forecast by 4.18 ms.
- [x] Keep the existing native [GStreamer integration](../../../src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs)
  as the control. Its initialization occurs on connection. Attribute any delay
  to discovery, signaling, decode, presentation or observation before changing it.
- [x] If a measured bottleneck persists, benchmark a focused improvement or
  alternative component against the same fixtures. Evaluate Rust for a specific
  hot path only where it improves the result. Retain existing virtual device
  helpers and the working transport until an alternative passes equivalent tests.
  [Three 1080p runs](../../reports/2026-12-16-studio-qualification.md#1080p-preview-memory)
  identified preview transfer as a cost. Read-only shared frames reduced
  median capture memory from 848 MB to 660 MB. The first canvas approach
  used more memory and was rejected. Keep the existing media transport.
- [x] Keep CPU conversion available. The synthetic 1440p paired fixture
  measured publication at 11.02 / 12.59 ms CPU and 4.97 / 6.33 ms GPU
  (median / p95). GPU received 719/720 frames. RGB differences and
  hardware deployment limits are in the optimization report.
- [x] Repeat the packaged WebRTC checks with both conversion routes and
  reconnect. The second synthetic player rendered 1,393 frames with
  zero reported drops. A missing paired timestamp in the earlier test
  prompted a bounded extra observation window, not a production change.
- [x] Document any decision to defer a transport replacement. Include measured
  impact, deployment dependencies, hardware fallback, recovery behavior and
  compatibility with CPU observation and optional GPU inference.

### Functional checks for Studio and the installed NBA add-on

**December 16, 19:43 Eastern.** The owner prioritized application and
plugin behavior. Stop further launch and exit timing series. Keep the
existing measurements and continue with actual workflows.

- [x] Verify the installed add-on inventory and the Marketplace package.
  All 15 installed folders are versions of NBA 2K27, up to 2.1.16.
- [x] Compare the active display, runtime and UI with the current package.
  All 29 files match the catalog copy of 2.1.16 byte for byte. The installed
  assembly loaded and the rebuilt UI entry point matched by SHA-256.
- [x] Restore the Studio UI contract used by the installed add-on checks
  and run every controller, shot meter and training interface suite.
  All 93 add-on tests and 101 Studio UI tests passed. The same lazy host
  factory supplies React and shared controls in Studio and in these checks.
- [x] Exercise the shared console picker in the NBA add-on after leaving
  and reopening it. In the offline player fixture, Live Gameplay exhausted
  a failed lookup. Opening the installed NBA UI found the console without
  Refresh and reopening retained it. Only explicit Connect started playback.
- [x] Verify profile selection, edits, duplication and capture changes through
  the installed add-on, including a blocked action during recording. The
  installed 2.1.16 UI created a profile, saved a 51/49 blend, duplicated and
  switched profiles during preview and finalized a synthetic recording.
  Both UI controls and the host rejected conflicting changes. Stop All
  released the sole fixture session and controller output stayed off.
- [x] Verify shot-meter detection, held and tapped controls, feedback,
  saved calibration and neutral output with simulated inputs.
- [x] Check model training, recording ownership, player acquisition and
  offline dataset validation. All 63 Python checks passed with the installed
  training environment, including ONNX export and CPU numerical parity.
  Synthetic Windows tests covered capture, dataset, court, pose and tracking.
  No personal media or physical output was used.
- [x] Prevent automatic practice from arming after a failed or abandoned
  save, from an old result or after the third matching success. Nine
  regression tests failed on the 2.1.16 meter code and passed on the fix.
- [x] Validate Stop during a profile switch or copy. A held model scan
  reproduced a restart after Stop. Both operations now stay stopped while
  preserving the chosen profile and the player connection. A nonexistent
  profile and an empty copy name leave the active preview running.
- [x] Complete the initial model scan when capture changes underneath it.
  The previous build stayed pending after connecting. The new build
  completed without a manual refresh. Model criteria changes still invalidate
  results. All 11 model and image processing verification groups passed.
- [x] Stop a pending preview on navigation, abort profile changes on a failed
  pause and keep generated copy names valid in live and training editors.
- [x] Apply recording status from the latest snapshot. The UI test first
  left a control enabled during recording, then passed after making current
  snapshots take priority over the preceding live status.
- [x] Validate the packaged NBA 2K27 2.1.17 on the desktop host with all 16
  versions present in a disposable library. The newer UI and trainer loaded.
  The test retained a 2.1.16 profile and passed recording and cancellation.
- [x] Resolve verified regressions, retest the actual application and
  packaged add-on, install the resulting release and retain rollback.
  [Full Studio q15 and NBA 2.1.17](../../reports/2026-12-16-studio-qualification.md#installed-studio-and-nba-add-on)
  passed on December 16. The installer verified all 77 desktop files on
  both paths, 30 new package files and 422 untouched add-on files.
- [x] Verify [installed playback controls and profile compatibility](../../reports/2026-12-16-studio-qualification.md#installed-gameplay-recovery-and-physical-input)
  with generated video and isolated data. Capture continued across
  detach and reattach. Stop from the viewer worked. Loading the prior
  profile with installed 2.1.17 preserved its fingerprint.

## 9. Verify, report and roll out

### 9.1 Run software checks against an isolated Release build

- [x] From the repository root on a Windows build machine, run the relevant
  checks from [build CI](../../../.github/workflows/build.yml) and
  [Xbox Remote Play CI](../../../.github/workflows/xbox-remote-play.yml).
  Record the commit, SDK, frontend tool versions, exit codes and failing cases.
  Use a fresh output directory for each candidate.

```powershell
pnpm --dir ./src/AccessRelayStudio/DesktopUi install --frozen-lockfile
pnpm --dir ./src/AccessRelayStudio/DesktopUi test
./scripts/Build-DesktopUi.ps1
dotnet publish ./src/AccessRelayStudio/AccessRelayStudio.csproj -c Release -o ./artifacts/benchmarks/candidate
dotnet run --project ./src/AccessRelayStudio/Verification/Verification.csproj -c Release
dotnet run --project ./src/AccessRelayStudio/WindowsVerification -c Release -- --direct-stream
dotnet run --project ./tools/desktop/Verification/DesktopEvidenceVerification.csproj -c Release
```

- [x] Run native media tests on a machine with the documented
  [Remote Play prerequisites](../../../docs/remote-play/xbox-remote-play.md). Capture
  the decoder, conversion path, received frames, reconnect result and errors.

```powershell
dotnet run --project ./src/AccessRelayStudio/WindowsVerification -c Release -- --xbox-webrtc-loopback
dotnet run --project ./src/AccessRelayStudio/WindowsVerification -c Release -- --xbox-webrtc-loopback --cpu-color
dotnet run --project ./src/AccessRelayStudio/WindowsVerification -c Release -- --xbox-player-reconnect
```

- [x] Run the existing [desktop bridge](../../../tools/desktop/Verify-DesktopBridge.cjs)
  and [gameplay window](../../../tools/desktop/Verify-GameplayWindow.cjs)
  checks with isolated fixtures. Extend them for delayed services, missed
  messages, retry and navigation. Run performance trials without debugging.
  - [x] Run the non-debug synthetic preview, recording, restart and player
    reconnect checks. The debug-enabled integration launch was blocked by
    automatic review on the first attempt. A later synthetic run used a
    new local verification profile and checked the test listener belonged
    to its own WebView2 child. Both JavaScript checks passed. No debug
    session targeted the normal profile or a performance run.
- [x] Add assembly and package layout checks for the shared binary.
  Check the controller models, the mapped origin and migration page,
  lazy editor chunks and all 15 fixture packs. Verify each of the 1,271
  GStreamer files in the local preview against the installed runtime.
- [x] Update boundary and packaging checks for the regular host and optional
  chooser. Check that the inert page and migration listeners ship together.
  Verify that the pre-fix UI fails the [new checks](../../reports/2026-12-16-studio-optimization-pilot.md#release-packaging).
- [x] Verify an install without developer tools, optional runtimes or
  a GPU provider. Check a missing WebView2 runtime separately from an
  inaccessible data folder. Confirm missing optional features offer recovery.
  [Isolated self-contained copy](../../reports/2026-12-16-studio-qualification.md#portable-installation-and-recovery)
  passed with a system-only PATH and no optional inference providers.
  The separate clean-PC acceptance test in section 7.2 stays open.
- [x] Run 26 Playwright cases with the final local preview. Modal focus,
  switch scanning, unsaved drafts, profile controls, co-pilot, dark mode,
  keyboard setup and desktop width checks passed. Keep the packaged
  walkthrough and assistive hardware checks distinct from preview tests.
- [x] Test keyboard focus and Stop All after a failed Voice workspace import in
  the [Edge preview](../../../src/AccessRelayStudio/DesktopUi/e2e/recovery-accessibility.spec.ts).
  Forced colors, reduced motion and a 2× display scale were emulated.
  The preview refused the system action. Native recovery acknowledged Stop
  All on every attempt in the isolated [recovery test](../../reports/2026-12-16-studio-optimization-pilot.md#recovery-and-startup-cancellation).
- [x] Exercise a missing Voice module in a [disposable installed copy](../../reports/2026-12-16-studio-qualification.md#installed-gameplay-recovery-and-physical-input).
  Both step and automatic scanning worked in WebView2 with emulated
  forced colors, reduced motion and 2× scale. Native Stop All remained
  available and Retry opened Voice after the module was restored.
- [x] Update screen reader announcements, switch-only menu dismissal,
  controller one-switch routing, focus tracking, contrast and small-screen reflow.
- [x] **Deferred to manual testing.** Test Narrator, controller navigation, switch scanning, focus, high
  contrast, reduced motion and 200% Windows scaling on hardware.
- [x] Replace the gray Remote Play caption with a collapsible upper-left
  grip over the video. Expand it to streaming options and Xbox Guide.
- [x] Check pointer targets, keyboard and simulated controller navigation,
  and prevent menu inputs from reaching the game. Preserve Stop All and
  window control. [Verification and physical limits](../../reports/2026-12-16-studio-qualification.md#player-overlay)
  distinguish hit tests and automated button activation from manual input.
- [x] Check the rendered overlay in windowed and full-screen playback,
  install it and verify the normal Studio shortcut. Both launch paths
  use the [verified overlay installation](../../reports/2026-12-16-studio-qualification.md#installed-overlay),
  with all 17 installed add-on versions intact.
- [x] Verify Stop All with the real player in focus during an active local
  playback and capture workload. Keep the physical console check in 8.1.
  The player window now has [F9 and a system-menu Stop All command](../../reports/2026-12-16-studio-qualification.md#player-emergency-controls). The
  scoped key message, menu command and editor action stopped a live
  synthetic stream and capture without residual output. A [separate foreground test](../../reports/2026-12-16-studio-qualification.md#foreground-playback-and-keyboard-routing)
  reached the current keyboard recipient in the player. Returning to
  Home initially lost keyboard focus. The fix passed with both Home
  and the player in front. The native error text originally
  failed to notify a screen reader listener. The [announcement retest](../../reports/2026-12-16-studio-qualification.md#native-status-announcements)
  received both expired-account and missing-runtime updates through
  Windows UI Automation. Physical and spoken checks remain open.
- [x] Retire the hour-long transition test at the owner's direction. Use
  opt-in reports and bounded transition checks. Keep the original objective
  here for reference. The planned one-hour session would have repeated editor and player transitions.
  The shorter [viewer check](../../reports/2026-12-16-studio-optimization-viewer.csv)
  records private bytes, GPU resources, threads, handles and process counts.
  Investigate sustained growth before release.
  - [x] Stop run 117 at the user's request after about 31 minutes. Preserve
    [partial switching data](../../reports/2026-12-16-studio-optimization-switching.csv).
    The timed run is retired for this pass. No full-hour result is claimed.

#### User-requested diagnostic reports

- [x] Add Settings and native recovery previews, JSON export and a one-time
  email draft. The original report includes performance and interface
  failure fields. Omit raw logs and user content.
- [x] Reproduce [missing support reports on media loss](../../reports/2026-12-16-studio-qualification.md#remote-play-interruptions-in-reports)
  while recording with NBA 2.1.17. Report the interruption count and a
  fixed category separately from interface failures. Verify the local
  preview, deliberate stop, reconnect, opt-out and version 1 compatibility.
- [x] Verify [loss during cleanup with reporting off](../../reports/2026-12-16-studio-qualification.md#remote-play-interruptions-in-reports).
  A failed release request after the media outage did not hide the
  original failure in the manual preview. No local report was saved.
- [x] Install [Studio q16](../../reports/2026-12-16-studio-qualification.md#installed-remote-play-reporting-update)
  and compare the q15 and installed q16 report stores with synthetic data.
  Retain the earlier performance sample on playback loss and verify
  opt-out. Both release paths matched. The 452 package files were unchanged.
  At 20:36 Eastern the regular desktop shortcut opened the installed
  release without switches, with a responsive window and a WebView2 child.
- [x] Use the owner-provided support inbox until a service exists. Show the
  recipient, ask separately for each draft, and leave Send to the user.
  Optional local storage defaults to off. Turning it off clears both saved
  reports. No background transmission or queue.
- [x] Verify the privacy boundary, opt-out, draft creation, error handling and
  keyboard controls. Record [configuration](../../../docs/development/desktop-architecture.md#diagnostic-reports)
  and [results](../../reports/2026-12-16-studio-optimization-pilot.md#opt-in-reporting-build).
  In the isolated cache failure, check native preview and Stop All, restore the
  cache path, retry and confirm both reports can be cleared. No live mail sent.
- [x] Install the tested reporting build in the active beta directory after
  closing the original session. Verify both the Run junction and desktop
  shortcut, the existing profile, 15 packs and the reporting controls.
  [Installation record](../../reports/2026-12-16-studio-optimization-pilot.md#installation-check).
- [x] Recheck the [installed q11 first-frame timer](../../reports/2026-12-16-studio-qualification.md#installed-upgrade-timing)
  across five upgrade/reopen pairs. Median 1,380 vs 1,401 ms. All
  five imported two settings in the background. None imported twice.
- [x] Repeat on [installed q13](../../reports/2026-12-16-studio-qualification.md#current-upgrade-timing).
  Median diagnostic first frame was 1,394 ms on upgrade and 1,323 ms
  on reopen. The 2,104 ms median background import completed once per
  profile. Both settings survived all five upgrades.
- [x] Investigate the 3.68 s first desktop launch separately from run 119.
  The same in-app timer showed 1.65 s on the next normal launch. Reproduce
  the one-time preference import (2,044 and 2,050 ms) in a disposable profile
  and export trace stages separately from keyboard readiness.
  [Timing evidence](../../reports/2026-12-16-studio-optimization-pilot.md#first-launch-and-preference-migration).

### 9.2 Record results and decide what ships

- [x] Save a [dated report](../../reports/2026-12-16-studio-qualification.md#reading-the-results)
  with the [run manifest](../../reports/2026-12-16-studio-qualification-manifest.csv),
  [reproduction commands](../../../tools/desktop/Benchmarks/README.md),
  sanitized measurements, exclusions and [implementation commits](../../reports/2026-12-16-studio-qualification.md#revision-guide).
  Omit account identifiers, tokens, console names, private network
  addresses and personal recording content. Append new results as each
  remaining experiment finishes.
  - [x] Build the [launch manifest](../../reports/2026-12-16-studio-qualification-manifest.csv)
    from the sanitized attempts. [Verify the published intervals](../../reports/2026-12-16-studio-qualification.md#run-manifest-and-independent-checks)
    and reject missing, duplicate or inconsistent evidence. Retain
    attempts outside the scored data.
  - [x] Save the [pilot report](../../reports/2026-12-15-studio-performance-pilot.md),
    [attempts](../../reports/2026-12-15-studio-measurements.csv) and
    [idle samples](../../reports/2026-12-15-studio-idle.csv). The local builds
    have distinct hashes. Link implementation commits when available.
  - [x] Save the [December 16 comparison](../../reports/2026-12-16-studio-xbox-pilot.md),
    [attempts](../../reports/2026-12-16-studio-xbox-measurements.csv) and
    [idle samples](../../reports/2026-12-16-studio-xbox-idle.csv). The report
    accounts for one Xbox observer error before serialization.
  - [x] Save the [optimization report](../../reports/2026-12-16-studio-optimization-pilot.md),
    [attempts](../../reports/2026-12-16-studio-optimization-measurements.csv),
    [builds](../../reports/2026-12-16-studio-optimization-builds.csv),
    [idle samples](../../reports/2026-12-16-studio-optimization-idle.csv)
    and [page visits](../../reports/2026-12-16-studio-optimization-pages.csv).
- [x] Fill this comparison for each tested machine. Show median and p95 in
  each timing cell. Add units, confidence intervals, run counts and failure
  rates to the report. Split results by profile and build where appropriate.

| Build and confirmed channel | Cold / warm ms | Idle MB / CPU % | Close ms | Launch to playable ms | Evidence |
| --- | --- | --- | --- | --- | --- |
| Xbox before enrollment | Unavailable | Unavailable | Unavailable | Unavailable | 2612.1001.23.0 already replaced before testing |
| Xbox Insiders 2701.1001.45.0, resident | Resume only 2,763 (2,916 p95) | 317.96 / 0.398 | Resident at 30 s | Untested | 3 verified resumes, 1 idle run, no full exits |
| Xbox Insiders 2701.1001.45.0, fresh host | Fresh host 3,753 (4,160 p95) | See resident case | New processes 2,297 (2,301 p95) | Untested | 3 launches, one pre-existing helper still running |
| Xbox Insiders 2701.1001.45.0, in-app 1520 | Fresh host 4,203 (4,970 p95) | 335.28 / 0.5160 | New processes 2,528 (2,644 p95) | Untested | 30 pairs and 5 idles, one pre-existing helper resident |
| Installed full Studio q13 versus Insiders | Untested / 1,966 (2,273 p95) | 143.20 / 0.0684 | 879 (1,057 p95) | Untested | 30 pairs and 5 idles, 250 clean exits |
| Verified Xbox Labs | Pending | Pending | Pending | Pending | Pending |
| Studio beta.53, 15 packs, December 16 | Untested / 6,184 (6,344 p95) | 236.67 / 0.962 | 8,522 (8,540 p95) | Untested | 3 matched launches, 1 valid idle run |
| Reconstructed beta.53, 15 packs | Untested / 6,359 (6,576 p95) | 237.46 / 0.8887 | 8,610 (8,718 p95) | Untested | 30 warm runs against q11, 5 idles against q13, one additional interruption |
| Previous full Studio q11, 15 packs | Untested / 1,978 (2,227 p95) | Unmeasured, superseded | 1,171 (1,302 p95) | Untested | 30 warm runs, one additional interruption |
| Native Home q11, 15 packs | Untested / 1,262 (1,449 p95) | Unmeasured, superseded | 203 (226 p95) | Untested | 30 warm runs, no WebView2 |
| Studio, single scan only | Untested / 5,337 (5,343 p95) | Untested | 8,487 (8,499 p95) | Untested | 3 matched launches |
| Studio, single scan plus deferred GameInput, December 16 | Untested / 5,352 (5,483 p95) | 233.62 / 0.894 | 485 (511 p95) | Untested | 3 matched launches, 1 valid idle run with no gamepad |
| Full Studio, optimized Home | Untested / 2,100 (2,255 p95) | 156.70 / 0.230 | 538 (544 p95) | Untested | 6 pairs and run 24, no gamepad |
| Optimized full Studio | Untested / 2,138 (2,210 p95) | 157.90 / 0.2336 | 536 (561 p95) | Untested | 30 warm runs, 5 idles, no gamepad |
| Native C# home | Untested / 1,278 (1,346 p95) | 41.54 / 0.0090 | 194 (210 p95) | Untested | 30 warm runs, 5 idles, no sign-in or console |
| Win32 chooser, .NET Release | Content only 492 (498 p95) | Startup peak 6.60 MB | 70 (86 p95) | No playback | 4 trials, separate chooser |
| Win32 chooser, Native AOT | Content only 477 (494 p95) | Startup peak 2.97 MB | 78 (86 p95) | No playback | 4 trials, separate chooser |
| .NET Release local player | Window 155 (242 p95) | Window 4.73 MB | 294 (330 p95) | 2,494 (2,634 p95) | 30 local trials, no account |
| Native AOT local player | Window 98 (213 p95) | Window 1.62 MB | 278 (330 p95) | 2,405 (2,544 p95) | 30 local trials, no account |
| Native Home opening Studio | First editor visit 1,584, revisit 40 | Browser stays loaded | See walk 44 | Untested | Single walkthrough, no p95 |
| First installed migration fix | First upgrade 2,073, reopen 1,971 | Short probe only | 542 / 588 | Untested | Runs 26–27, one observation each |
| Prior installed release, 15 packs | Accessible Home 1,865 | Untested | 533 | Untested | Single passive probe, first frame 1,518 |

- [x] Record which targets were met, missed or remain untested. Separate
  absolute goals from wins against Labs. Include the cost of opening the editor,
  all helper processes, sustained playback and any lost functionality.
- [x] Rehearse rollback and reinstallation with the migrated test profile.
  The previous host and UI loaded and both builds preserved the profile
  and version marker. [Exit evidence](../../reports/2026-12-16-studio-optimization-rollback.csv).
- [x] Keep the previous Studio executable selectable beside the new beta.
  Rehearse upgrade, rollback and reinstall with the same test profile,
  add-on, simulated account, calibration and recording. [All four visits](../../reports/2026-12-16-studio-qualification.md#production-rollback-with-shared-browser-handling)
  retained the data. The rollback copy has its own editor and managed
  dependencies. Its optional runtimes are shared.
- [x] Verify actual signed-in account access after rollback. The
  [four real discovery visits](../../reports/2026-12-16-studio-qualification.md#actual-account-access-across-versions)
  found a selectable console before and after the update, on the
  independent retained version and back on the current installation.
- [x] **Deferred to manual testing.** Rehearse restoring the original Xbox channel after an approved
  channel change. The existing Insiders channel was left in place.
- [x] Install the qualified replacement into the active beta after rehearsing
  the rollback. [Verify 77 files through both paths](../../reports/2026-12-16-studio-qualification.md#installed-release-and-shipping-control)
  and retain all 15 installed packs. Confirm the retained executable
  has its old managed files and editor.
  The [second deployment](../../reports/2026-12-16-studio-qualification.md#current-installation-and-comparison)
  upgraded q11 to q13 after a forced rollback rehearsal and
  [four successful profile visits](../../reports/2026-12-16-studio-qualification-rollback-q13.csv).
  All 77 hashes on both paths and the 16 changed originals matched.
- [x] Hold the precompiled build after a [XAML failure and late WebView2 exits](../../reports/2026-12-16-studio-qualification.md#early-close-and-simultaneous-launch).
  Retain the failed attempts and distinguish host failure, nonzero browser
  exit and helpers still present five seconds after closing.
- [x] Roll back the candidate on data loss, unexpected controller output,
  inaccessible emergency controls, unreliable reconnect or persistent process
  leaks. Record the regression, responsible change and retest result.
  [Activation rehearsal](../../reports/2026-12-16-studio-qualification.md#rehearsing-a-rejected-release)
  restored the previous release after the q10 wait for a second editor.
  The corrected q11 target passed both shared-window trials. Verified
  seven launch assets on all four steps and retained the former links.
  Keep this rollback rule in effect if an acceptance test fails.
- [x] Update [desktop architecture](../../../docs/development/desktop-architecture.md),
  Remote Play setup and troubleshooting for the selected design. Document
  support limits and the build-specific benchmark methodology.
- [x] Follow the [plan lifecycle](../README.md). Keep this checklist in progress
  until implementation and acceptance are complete. Preserve full commit IDs,
  hardware evidence, decisions on conditional experiments and the final report
  when moving it to `completed/`.
