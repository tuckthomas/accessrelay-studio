# Studio launch, input and idle work

December 16, 2026 · [Checklist](../plans/in-progress/studio-performance-and-xbox-labs-benchmarks.md) · [Run manifest](2026-12-16-studio-optimization-measurements.csv) · [Idle samples](2026-12-16-studio-optimization-idle.csv) · [Build identities](2026-12-16-studio-optimization-builds.csv) · [Page visits](2026-12-16-studio-optimization-pages.csv)

## Decision

Keep full Studio as the default. The [current installation](#installed-build-after-playback-and-marketplace-changes)
includes the [upgrade fix](#upgrade-fix-installed-december-16) and has rollback copies. The optional native player Home saves more memory, but it has not been
qualified with a signed-in account, physical input or live console. A launch
measurement ends at a verified keyboard focus change. It says nothing about
time to playable video.

The [Xbox pilot](2026-12-16-studio-xbox-pilot.md) measured **Insiders Build**,
Microsoft.GamingApp 2701.1001.45.0, External Delta main-1.0.2612.1413. The
separate XBOX Labs Build was unselected and remains deferred by the owner.
The registered package still matched the pilot when checked again today.
No channel or account settings were changed in the optimization trials.

## Full Studio against the installed release

Runs 25–36 were six alternating AB/BA blocks with 15 versions and three
controller profiles. All twelve accepted Tab from Workspace to Controller,
showed the focus outline and closed cleanly. The first installed observation
was slow after a long gap. It remains in the sample. The comparison used the
`home` build before adding the optional entry point and final viewer cleanup.

| Metric | Installed beta.53 median (p95) | Full Home median (p95) | Median paired saving | 95% bootstrap interval |
| --- | ---: | ---: | ---: | ---: |
| Interaction | 6,197.68 (9,606.50) ms | 2,100.06 (2,254.55) ms | 4,103.48 ms · 66.35% | 4,066.94–5,877.24 ms |
| Last process exit | 8,524.30 (8,649.37) ms | 538.34 (544.23) ms | 7,995.30 ms · 93.73% | 7,955.05–8,061.67 ms |

Installed interaction ranged from 6,175.37 to 9,606.50 ms and Home from
2,073.34 to 2,254.55 ms. Exit ranged from 8,473.04 to 8,649.37 ms and
511.41 to 544.23 ms respectively. Paired medians use within-block differences
and 5,000 bootstrap draws. Percentages use the matched control in each block.
The first installed run warrants caution with this small sample.

The earlier Xbox fresh-host median was 3,753 ms (p95 4,160, n=3) with one
existing package helper. Resuming the resident app took 2,763 ms (p95 2,916,
n=3). Its visible idle used 317.96 MB and 0.3979% CPU in one trial. These
are same-machine comparisons across sessions. There are no matched Xbox
confidence intervals, no cold trials after Windows restarts and no Labs data.

## Final Release, 30 warm trials per entry point

The two flags select the same `optimized` executable. In 30 alternating pairs
(runs 45–104) all 60 keyboard checks passed. All 210 full Studio processes
and all 30 native hosts exited with code zero. There were no surviving
children at the five-second check. The release layout and assembly boundaries
passed. The native path started no browser. Its verification label explained
that the signed-in console path was disabled.

| Entry and metric | Median | p95 | Range | Failures |
| --- | ---: | ---: | ---: | ---: |
| Full Studio to input | 2,138.27 ms | 2,210.33 ms | 2,082.27–2,311.05 ms | 0/30 |
| Native Home to input | 1,277.80 ms | 1,346.07 ms | 1,209.92–1,463.59 ms | 0/30 |
| Full Studio close | 536.20 ms | 560.59 ms | 517.19–1,027.28 ms | 0/30 |
| Native Home close | 193.95 ms | 210.24 ms | 169.34–211.65 ms | 0/30 |

The native host saved a median paired 860.22 ms at launch (40.13%, 95%
interval 821.88–875.07 ms) and 346.76 ms at close (64.33%, 336.02–352.46
ms). Full Studio required a visible focus ring on Controller. Native Home
checked a keyboard focus change from Open Studio to Stop All. Both missed the
400 ms warm goal. Native Home met the 250 ms close target. The worst full
exit was retained. None of these trials had a connected controller.

## Visible idle, five pairs

Runs 107–116 used the same executable, fixture, monitor preference and
alternating block design. All ten valid traces covered the baseline and 120
intervals after a 60-second settle. Every process exited. Intervals below
are bootstrapped across pairs of runs, never across seconds within a run.

| Metric | Median | p95 | Range | Failures |
| --- | ---: | ---: | ---: | ---: |
| Full private working set | 157.90 MB | 161.12 MB | 156.79–161.12 MB | 0/5 |
| Native private working set | 41.54 MB | 41.77 MB | 40.94–41.77 MB | 0/5 |
| Full CPU | 0.2336% | 0.2628% | 0.2270–0.2628% | 0/5 |
| Native CPU | 0.0090% | 0.0187% | 0.0033–0.0187% | 0/5 |

Relative to full Studio, native Home saved a median paired 116.27 MB
(73.63%, 95% interval 115.02–120.18 MB) and 0.2180 percentage points of CPU
(96.04%, 0.2149–0.2555 points). Only native Home met the 50 MB and 0.1%
thresholds. Against the separate Xbox pilot, full Studio's median was 43%
quicker to interactive Home, with 50% less idle memory and 41% less CPU.
Even the highest observed full idle CPU was below that one Xbox observation.
The different account state and Xbox's resident helpers limit extrapolation.

Empty and one-version fixtures also reached keyboard interaction and exited
cleanly in diagnostic runs 105 and 106. The one-version fixture migrated its
existing WebView preferences, adding 2,047 ms to the first visit. The old
origin can incur its previous delay during that one-time transfer.

## What changed

| Diagnostic | Evidence and change |
| --- | --- |
| Web navigation | Trace 1 took 2,052 ms from Navigate to NavigationCompleted. Run 3 took 63 ms after changing the mapped hostname. [Microsoft documents the delay for .local](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2.setvirtualhostnametofoldermapping?view=webview2-dotnet-1.0.2277.86). The isolated legacy cache passed migration in run 10. |
| Validation | Run 12 read 407 assets, 575,211,245 bytes, in 1,004 ms. Run 20 discovered all 15 manifests and validated 28 assets, 38,379,044 bytes, in 181 ms. Fourteen versions remained inert until requested. Missing, changed and pinned resources are covered by engine checks. |
| First screen | Run 23 initialized the voice service in 1 ms versus 220 ms in 20. The initial bridge post fell from 112,568 bytes in 16 to 5,316 bytes in 23. The bundled entry went from 533.12 kB to 400.54 kB. First use includes the editor module and relevant device or history checks. |
| Resource meters | Runs 4–6 and 13–14 are 30-second probes. Disabling just the animated meter transition sharply reduced renderer and GPU activity. All scored default trials kept monitoring enabled. |
| Disconnected input | The worker releases the 4 ms timer when idle and waits for device notifications. Three simulated attach/detach cycles passed. Full idle CPU was 0.2856% in run 17, 0.2303% in 24 and 0.2246% in 43. These were distinct builds. |
| Browser stability | Previously all four dumps implicated the same RTSS hook. The existing WebView2-specific exclusion remained in effect. No new Crashpad reports appeared. The original reports were retained. |

## Optional Home and the editor

The same WinUI host owns the console connection, player, input and output.
Open Studio creates the embedded browser once. Switching back keeps that
browser for the next visit. The single-process approach avoids passing
credentials, video frames or input to a second owner. It does not recover the
initial one-process footprint after the first editor visit. The optional
surface uses the existing WinUI controls. The [separate Win32 experiment](#win32-launch-experiment)
tested the cost of a chooser. A complete Native AOT player remains untested.

In walk 44, opening the editor cost 1,584 ms on the first visit and 40 ms
on return. First Controller use took 1,676 ms including checking the older
packages and enabling the viewer's Reset button. Live Gameplay took 406 ms,
Model Training 181 ms, Voice 795 ms, Add-Ons 337 ms with the Marketplace
refresh forced offline, and Settings 237 ms. The walkthrough used the
bundled local UI and never selected a console, audio device or virtual output.
These are UIA observations at up to 50 ms intervals plus observer overhead.
Switching into an individual add-on was not part of this test.

The host started the editor at 1,336 handles, reached 1,699 during rapid page
switching and fell to 1,345 after 15 seconds. All 20 Controller visits reached
an enabled model control. The earlier walk 41 only detected the iframe.
Comparing their visit durations directly would confound the readiness change.

[Microsoft's AOT limits](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/)
exclude dynamic assembly loading. The current editor verifies assemblies,
calls `LoadFromStream`, resolves the configured factory by reflection and
constructs it dynamically. The player shares this host. A feature-equivalent
AOT comparison would need a separate non-plugin frontend with a tested
session handoff. Additional review would cover WinRT credential access,
WinUI activation, controller and GStreamer interop, JSON metadata, trimming
and a clean-machine deployment. No AOT speedup is attributed to this build.

## Attempts retained for diagnosis

- Run 7 timed out on Home. An overly strict WebView event-sender identity
  check dropped requests in the initial overlap experiment. The corrected
  handler captures the registered core, verifies the page origin and
  excludes retired browser instances. The startup and exit checks then passed.
- Run 9 overlapped build activity. It is diagnostic only.
- Runs 39 and 40 reached Controller but the walkthrough observer stopped
  when the foreground changed. UIA now checks ownership of the host and
  navigation root for each targeted Invoke. Keyboard timing still requires
  the foreground and rejects interrupted input.
- Warm tests use external measurements. A short probe, failure, trace,
  first run or page walk never substitutes for a valid scored idle interval.

## Remote Play evidence

Keep the current GStreamer transport. The idle native host had one process,
160 loaded modules and no matching WebView, GStreamer, ONNX, CUDA or GameInput
module in pilot 42. The activation trace contained no extension activation.
Transport replacement would not address the measured cost of opening Home.

The verification executable initially lacked the app-local GStreamer runtime.
Its four media commands failed before playback. Both loopbacks then passed
with the installed runtime selected. The first reconnect attempt presented
video but had no matching decoder timestamps in the one-second sample.
The verifier now continues pulling for up to four additional one-second
intervals only if decode time is absent. It still requires a measured pair,
positive frame rate, audio, jitter, packet counters and a live renderer. This
was a test change. The packaged repeat passed without any extra intervals,
so the intermittent missing timestamp is not proven eliminated.

A separate copy of the runtime is present under the side-by-side build's
`RemotePlay/GStreamer`. All 1,271 copied file hashes matched. With the
verification executable pointed at that folder, `--direct-stream`,
`--xbox-webrtc-loopback`, its `--cpu-color` variant and
`--xbox-player-reconnect` all returned zero. Both 320 × 180 loopbacks used
`d3d12h264dec` and D3D12 memory. The second player presented 1,393 frames
and reported zero render drops over more than a minute. Account and console
service checks used fixtures. No live Xbox session was started.

The synthetic 2560 × 1440 H.264 conversion benchmark returned zero with the
installed runtime. Three passes per path gave 630 timed frames per path.
It measures local publication latency, excluding input, network and display.

| Conversion | Frames received | Decoder output to mapped CPU pixels, median / p95 | Through publication, median / p95 |
| --- | ---: | ---: | ---: |
| CPU | 720/720 | 9.38 / 10.43 ms | 11.02 / 12.59 ms |
| D3D12 | 719/720 | 3.46 / 4.62 ms | 4.97 / 6.33 ms |

The first GPU pass received 239 of 240 frames. Across the matched image, mean
absolute RGB difference was 2.009/255, maximum 57/255, and 38.521% of channels
differed by more than two. Alpha matched. Keep CPU conversion available for
model and color-sensitive workflows. Check real workloads before choosing a
different default. Live frame timing, OCR, training and controller latency
are outside this synthetic comparison.

```powershell
$env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = (Resolve-Path './artifacts/benchmarks/optimized/RemotePlay/GStreamer').Path
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --direct-stream
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --xbox-webrtc-loopback
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --xbox-webrtc-loopback --cpu-color
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --xbox-player-reconnect
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --xbox-color-benchmark
```

## Interrupted switching run

Run 117 cycled through Home, the editor and the 3D viewer. The operator
closed the window on request after about 31 minutes. The harness recorded
`early-exit` for that deliberate close. It is excluded from crash and
completion counts. The [resource samples](2026-12-16-studio-optimization-switching.csv)
show median process counts of seven and median private commit of 703.66,
703.65 and 707.64 MB across the first three ten-minute blocks after warmup.
These are partial observations. No one-hour qualification was completed.

## Opt-in reporting build

The side-by-side folder `artifacts/benchmarks/optimized` now contains the
`reporting` build in the [manifest](2026-12-16-studio-optimization-builds.csv).
The earlier host and UI are saved separately under `before-reporting`.
All scored trials above used the earlier assemblies. Run 118 checked the new
package with 15 packs. Interaction took 2,348 ms and shutdown took 567 ms.
All seven processes exited with code zero. This one observation does not
establish a new median or idle CPU result.

[Diagnostic reports](../../docs/development/desktop-architecture.md#diagnostic-reports)
are available in Settings and on the native recovery screen. The release
contains the locally supplied support address. The tracked source, evidence and
test fixtures omit it. Email requires an explicit action for every draft.
There is no automatic transmission. The tests checked the decoded draft
against the exact reviewed JSON with a synthetic address. No email was sent.

An isolated Windows session confirmed default-off storage, manual sampling,
both saved report controls and file removal on opt-out. A second fixture placed a
regular file at the WebView2 cache path to test startup failure. An intermediate
build that checked the cache after creating the control exited in WinUI.
Moving the check before control creation let Studio show a cache error, a
native report preview and Stop All. After the fixture obstruction was removed,
Retry opened Workspace in the same window. The report contained the category
`cache` and no path. This synthetic case is separate from the four historical
RTSS crashes. No dump is included.

The reporting revision passed 85 Vitest tests, 25 Playwright tests, desktop
evidence checks, assembly boundaries and release layout checks. Repeat with

```powershell
pnpm --dir src/AccessRelayStudio/DesktopUi test
pnpm --dir src/AccessRelayStudio/DesktopUi test:e2e --workers=1
dotnet run --project tools/desktop/Verification/DesktopEvidenceVerification.csproj -c Release
```

## Installation check

On December 16 the original installed session closed normally with exit code
zero. The tested `reporting` application files and clean UI replaced the
previous beta in `AccessRelayStudio-Beta`. The changed files and old UI are
backed up under `artifacts/installed-backups/20261216-1135/previous`. This
is an in-place update. Both versions display 1.9.0-beta.53. The host SHA-256
prefix changed from `64CDF41808ABFCC0` to `EB3AC82F952EA11F`. Both launch
paths matched the reporting executable and assembly. The release checks
passed with 15 installed packs. Voice assets and runtime links were preserved.

A single verification launch through `Run` (install16, run 119) accepted
keyboard input at 2,240 ms and all seven processes exited with code zero.
The desktop shortcut then opened the normal profile. The first report showed
3.68 s to the first interface frame. This uses a different timing endpoint
and profile than the isolated run. The configured email destination was
present, sharing and storage were off, and no draft was created. The application
was left open on Workspace. These checks did not repeat the idle trials.

## First launch and preference migration

The installed reporting assembly matched the tested build through both
launch paths. The normal profile's **First interface frame** reading fell
by 2.03 s between two launches on December 16.

| Local launch | Profile | In-app first interface frame |
| --- | --- | ---: |
| 11:37:07, desktop shortcut | Existing, first launch after update | 3.68 s |
| 11:44:57, Run | Same profile, migration complete | 1.65 s |
| 11:52, Run | Isolated, 15 packs, migration complete | 1.40 s |

These are individual readings from the diagnostics preview. Its timer runs
from diagnostic session creation during window construction to receipt of
`app.firstFrame` after two animation callbacks. The 0.25 s gap between the
last two readings is a single comparison. Run 119's 2.24 s came from a
separate launch of the isolated profile at 11:36:49. Its timer began before
process creation and ended at verified keyboard focus. It cannot describe
the 11:37:07 launch.

[DesktopOrigin](../../src/AccessRelayStudio/Desktop/DesktopOrigin.cs)
checks for `studio-origin-v2` before opening the old `studio.local` page
to import theme and switch navigation preferences. The normal profile
created this marker at 11:37:10 during the slow launch. The isolated
profile had it by 09:12:20. The original desktop launch had no stage trace,
so the attribution rests on the marker, the next reading and the following
controlled reproduction.

### Controlled reproduction

The [eight diagnostic runs](2026-12-16-studio-optimization-startup.csv)
are separate from scored benchmarks. Run 1 seeded a disposable legacy
profile. Runs 2 and 3 used the installed build. The import took 2,044 ms,
then Studio skipped it on relaunch. Keyboard focus arrived at 4,040 ms
and 1,942 ms respectively. Repeating the pair in runs 6 and 7 measured
2,050 ms in the import and 4,037 ms versus 1,835 ms to keyboard focus.
Only the disposable profile's marker was reset for repeat tests.

In run 4, an experimental build served the old page from memory. The
import still took 2,065 ms. In run 5, overriding resolution of just
`studio.local` for one test process reduced the import to 62 ms.
[Microsoft documents delays with .local in WebView2](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2.setvirtualhostnametofoldermapping?view=webview2-dotnet-1.0.3179.45).
The installed build keeps the preference import and ships no
[experimental browser flags](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/webview-features-flags).
Existing profiles can incur the delay once. Run 8 confirmed that the
15-pack profile skipped the import.

Recreate the stage export from the local run files with PowerShell.

```powershell
./tools/desktop/Benchmarks/Summarize.ps1 -Directory artifacts/benchmarks/runs/startup16 -Csv artifacts/benchmarks/startup16-summary.csv -StartupCsv .agents/reports/2026-12-16-studio-optimization-startup.csv
```

The trace's frame column starts at harness launch and uses the timestamp of
`home.frame`. The preview readings above come directly from the app. The
export left trace-only columns empty for untraced run 119, preserved its
2,239.8996 ms keyboard result, and reproduced the original measurement,
idle and page CSV files byte for byte.

## Installed build after playback and Marketplace changes

The final deployment used a clean publish from the same working tree.
Its [manifest](2026-12-16-studio-optimization-builds.csv) label is
`lifecycle`. The earlier label `final` refers to the prior upgrade build
used for the keyboard, presentation and failure tests. The interface bundle
is identical across these two builds. The host, engine, runtime and related
libraries changed. The installed host SHA-256 is
`3B2254F2820F53ACB23897A558DD5B231B05609D88B094A96CEEFED4EC9437E7`.

The previous instance returned zero after a normal close. The deployment
preserved 15 prior code and symbol files in
`artifacts/installed-backups/20261216-1247-lifecycle/previous`. Both
launch paths matched the publish. The desktop shortcut reopened the
normal session. The package check found all 15 packs. No public upload,
account change or change of the default launcher occurred.

### Final installed timings

The [diagnostic timers](2026-12-16-studio-optimization-installed-pairs-startup.csv)
and [12 attempts](2026-12-16-studio-optimization-installed-pairs.csv)
cover the installed `lifecycle` build. Five fresh copies of the synthetic
legacy settings were each launched twice with no installed packs. These
runs were passive and traced. No keys were injected. The default shortcut
session remained open and its existing processes were excluded.

| Stage | Upgrade median (range) | Same profile reopened, median (range) |
| --- | ---: | ---: |
| First frame in Studio diagnostics | 1,424 ms (1,330–1,551) | 1,401 ms (1,338–1,486) |
| Launch to accessible Home | 1,782 ms (1,727–1,819) | 1,746 ms (1,687–1,842) |
| Background preference import | 2,097 ms (2,087–2,121) | Skipped every time |

Every upgrade restored both keys. The median paired difference for the
diagnostic timer was 23 ms. On the separate 15-pack fixture, the full
interface reported 1,518 ms to first frame and took 1,865 ms to accessible
Home. It read 15 manifests and validated 28 assets with no errors, leaving
14 versions for later. The optional native screen took 1,167 ms to
accessible content. These last two observations were single probes.
All 83 test processes returned zero with no survivors. There was no new
Studio or WebView2 application error in the final observation window.
The normal desktop session stayed open. This block does not measure
keyboard interaction, long idle, post-restart performance or playback.

### Playback and add-on checks

The shared [playback owner](../../src/AccessRelayStudio/RemotePlay/XboxPlaybackOwner.cs)
keeps one transport per desktop service. A simulated second start was
rejected before allocation. The six sessions in the ownership test each
neutralized and released once. A stale close could not take down the new
session. The same-console reconnect test restored only deliberately
retained output. Unexpected loss, changing consoles, Stop All and cancelled
startup left no automatic output request. Native Home keeps console names
in memory, shows the last discovery time and checks availability again
before connecting. The test account service covered expired sign-in,
empty results and a busy console. These are fixtures, without a real
account or physical controller.

The independent silent loopback closed the first player and rendered
1,396 frames in the second over more than a minute. The D3D12 renderer
reported zero drops. It decoded 3,271 audio buffers and accepted all 91
synthetic controller writes. Audible output and input latency still need a
paired hardware test.

The Marketplace worker checks the downloaded identity, imports the pack
and rechecks installed bytes. The UI verifies the profile revision and
that output, vision and playback are idle before activating the inventory.
It still performs a full rescan after a Marketplace installation. A changed
resource with its original timestamp was rejected on both deferred use
and reimport. The engine suite passed all 34 checks.

The final release passed the installed 2.1.16 extension, desktop bridge,
gameplay window, packaged workspace and assembly checks. The first workspace
run lacked the render trace option. It recorded zero render events and was
rejected. The verifier now checks that prerequisite before the walk. The
instrumented repeat made 20 viewer visits, opened the offline game in
515 ms and recorded 17 and two commits in separate 15-second periods
with monitoring on and off. The new keyboard test used forced colors,
reduced motion and 2× emulated scale. After an intentional Voice module
failure the emergency control stayed in view, accepted Tab and Enter and
the preview displayed its unavailable-system-action notice. The separate
native recovery check exercised real Stop All in isolated data.

## Upgrade fix installed December 16

The earlier 3.68 s desktop report included the first move from the old
origin. This update moves that read behind the first usable frame. It uses
one hidden, non-focusable WebView with the same profile, an inert local
page and no command bridge. The foreground view never navigates to
`studio.local`. It checks and writes missing keys in one browser turn. A
new setting takes precedence. An active scanner or open switch editor
keeps its current choices. During the first upgrade the theme or inactive
scanner settings can update a couple of seconds after Home appears.
There is no change to host resolution, browser flags or system settings.

[All 28 attempts](2026-12-16-studio-optimization-upgrade.csv) are diagnostic,
including initial fixture preparation. The old installed build and the
first fix shared the same disposable cache and old settings in runs 6–7.
Time to keyboard focus fell from 3,932 to 1,959 ms. Both reads still took
about 2.1 s. On the updated build the focus change preceded completion.
Runs 4 and 12 closed while reading. The completion marker remained absent,
and runs 5 and 13 retried. The original user cache was never reset.

The revised trace records the same first-frame timer shown in the app.
Blank diagnostic fields indicate earlier builds without that event or a
different entry point. Runs 26–28 used the Run junction with the
first upgrade host and the offline-capable UI.

| Run | Scenario | Diagnostic first frame | External keyboard focus | Background import | Process exit |
| --- | --- | ---: | ---: | ---: | ---: |
| 26 | First legacy upgrade | 1,452 ms | 2,073 ms | 2,106 ms, both keys copied | 542 ms |
| 27 | Same profile reopened | 1,401 ms | 1,971 ms | Skipped | 588 ms |
| 28 | 15 installed packs, isolated profile | 1,492 ms | 1,922 ms | Skipped | 590 ms |

All 22 processes across these three attempts returned zero and none
remained at the five-second recheck. These are single observations.
The earlier 30-run and five-idle results belong to their original build.
Run 15 was excluded because seven new processes of ambiguous ownership
appeared during a separate integration test. The one-pack repeat passed.
The revised full and native paths both passed with empty, one-pack and
15-pack profiles. Native Home ignores the pack inventory until the editor
opens. Its single test process exited each time.

The first installed host with the background fix had SHA-256
`C8DA32CD64728F3461677DC2139D2A0FADB5A369D5A0D7D13DD336D875815151`.
The installer copied the tested host and bundled interface after a normal
close, verified both launch paths, then reopened the desktop shortcut. The
old session was closed through Windows. Its attached handle did not yield
a verified success code on the first attempt. The old hash was still
present at that point. No new application error or WebView crash report
was observed. The final UI replacement used another normal close.
Rollback copies are in `artifacts/installed-backups/20261216-1211-upgrade-complete/previous`
and `artifacts/installed-backups/20261216-1218-offline/previous`.
The former contains the pre-fix host and matching UI. The latter contains
the UI before the offline change. Installed packs, models, account data,
recordings, the private reporting destination and user preferences were
excluded from the deployment payload.

For the [rollback rehearsal](2026-12-16-studio-optimization-rollback.csv),
a disposable release directory combined the unchanged runtime with the first
backup's host, PRI, symbols and UI. It ran the already migrated synthetic
profile, then the installed build ran the same profile through the Run path.
The controller profile and marker stayed byte-identical. Both reached
accessible Home. Seven processes per run returned zero, with no survivors.
This covers local rollback of code and settings only. The account, Xbox
channel, recordings and live play were excluded.

A [short follow-up probe](2026-12-16-studio-optimization-final-probe.csv)
on the final installed full interface with the 15-pack fixture recorded
163.70 MB private working set, 0.358% CPU and a 520 ms close. All seven
processes exited cleanly. The shorter sampling period and single run make
it ineligible for the five-pair idle comparison. The
[build hashes](2026-12-16-studio-optimization-builds.csv) distinguish the
final host, UI and experimental chooser builds from earlier versions.

### Repeated first-upgrade check

Five independent copies of the same closed, synthetic old profile went
through the installed Run path. These used the old dark theme and two
keyboard switch settings, with no packs. Each upgrade was followed by a
reopen of that copy. The passive observer waited for the marker without
interacting with the desktop. No browser debugging was active.

| Metric | First upgrade, median (range) | Reopen, median (range) |
| --- | ---: | ---: |
| In-app first frame | 1,408 ms (1,324–1,631) | 1,369 ms (1,313–1,506) |
| Launch to accessible Home | 1,824 ms (1,746–2,056) | 1,724 ms (1,676–1,761) |
| Background preference lookup | 2,100 ms (2,093–2,111) | Skipped on all five |

Every upgrade copied both keys. The median of the five within-pair
differences on the in-app timer was 16 ms. The order was fixed by design
and the sample is small. The data rule out a consistent two-second wait
in these fixtures. They do not establish a universal launch time.
[Diagnostic stages](2026-12-16-studio-optimization-passive-pairs-startup.csv)
and [all ten trials](2026-12-16-studio-optimization-passive-pairs.csv)
show 75 zero exits and no survivors.

[Five earlier keyboard attempts](2026-12-16-studio-optimization-pairs.csv)
did not pass the observer's focus and input checks. No keys were sent.
[Their traces](2026-12-16-studio-optimization-pairs-startup.csv) show four
cancelled imports and one close before an import started. They are excluded
from the paired comparison. Keyboard timing remains in runs 26–28 above.

### Release packaging

The desktop project checks for the preference page before building. The
Windows build workflow checks that the release contains the inert page
and both import listeners. The chooser is built and inspected outside
the upload directory. Local verification passed on a clean publish and
the installed host. The old reporting interface failed the new check as
expected. The fresh host, engine, runtime and sampled UI hashes matched the
installed release. CI itself was not triggered. The local contact override
is private and excluded from source control.

## Recovery and startup cancellation

The [seven-attempt record](2026-12-16-studio-optimization-recovery.csv)
uses the installed executable with offline fixtures. These are failure
tests. They do not belong in any normal startup sample.

The first fixture had malformed controller and desktop preference files.
A test file blocked the WebView2 cache. On three consecutive attempts
the native shell identified the unavailable cache, exposed the report
control and acknowledged **Stop all processing**. The third retry opened
Home after the observer moved the test obstruction aside. Both malformed
files remained unchanged. An independent damaged-profile bridge check on
the matching Release found the profile warning, monitoring disabled and
both scripts and output off before and after Stop All.

The other six attempts used all 15 packs and sent two close requests per
launch. Three stopped at first window visibility before service startup
(120–146 ms to exit). The other three closed while WebView2 was initializing
(459–517 ms). Each trace recorded one accepted close and no first frame.
All 28 processes across the seven attempts returned zero. None remained at
the five-second recheck. These checks cover a WebView2 cache failure on an
installed runtime. They leave a machine missing the runtime, active
recordings and live playback to separate qualification.
[Repeat the checks](../../tools/desktop/Benchmarks/README.md#failure-and-cancellation-checks).

## Packaged workspaces

The offline Add-Ons page uses the active, validated local plug-in descriptors
when the catalog has no matching entry. It retains the existing module hash
and resource checks. On an isolated 2.1.16 profile the installed game opened
while catalog requests were forced offline. A unit test also checked
the pending catalog and successful refresh with no duplicate card.

[Workspace verifier](../../tools/desktop/Verify-DesktopWorkspaces.cjs)
ran with a local verification-only developer connection. These observations
are for diagnosis. An instrumented page reload requested five resources,
including one 401,836-byte entry script, and reached populated Home in 178 ms.
No editor, viewer or game module loaded before navigation. V8 reported
17.11 ms of ParseProgram events and 9.18 ms of ParseFunction events across
the trace. Durations can overlap. This is a reload in an initialized engine.
The initial imports include React, navigation, common controls, announcements,
the scanner, Home, recovery controls and the registry.

| First visit | Time to observed control or ready state |
| --- | ---: |
| Add-Ons | 233 ms |
| Installed NBA 2K27 workspace | 473 ms |
| Live Gameplay | 240 ms |
| Model Training | 61 ms |
| Voice | 250 ms |
| Settings | 220 ms |
| Return to Workspace | 44 ms |

Controller was opened by Tab and Enter with forced colors and reduced
motion. Walk 44 above contains its separately measured first-use cost.
On [20 further controller visits](2026-12-16-studio-optimization-renderer.csv)
the model's reset button appeared and the scene frame was removed on each
return. After garbage collection the main renderer had one frame, one
document, 342 event listeners and 423 nodes at all five checkpoints.
Used heap increased from 5,949,664 to 6,413,140 bytes. The
[whole tree](2026-12-16-studio-optimization-viewer.csv) stayed at eight
processes. Handles peaked at 4,828 and ended at 4,726, versus 4,522 in
the first sample. Dedicated GPU memory fell from its 190.04 MB peak to
111.53 MB and private commit settled around 808 MB after a 910 MB peak.
Short tests cannot exclude slower growth or distinguish all retained caches.

Two [15.006-second Home samples](2026-12-16-studio-optimization-bridge.csv)
matched the native trace to browser deliveries. Monitoring on produced 15
status updates and two snapshots, with 17 shell commits. Monitoring off
produced just two recovery snapshots and two commits. Normalized rates were
68 and 8 posts/min, 519,272 and 74,218 UTF-8 bytes/min, and 1,359,680 and
210,156 allocated bytes/min around successful posts. Neither quiet period
had commands. The full interactive trace included 71 responses, 6,478
serialized bytes and 106,920 allocated bytes. These counts exclude work
before serialization and suppressed sends. They do not replace CPU trials.

The native desktop bridge test now exercises migration from legacy actions
and recordings to Lua, a failed edit, snapshots after a missed presentation
update, invalid navigation and retry. The separate gameplay test verified a
single restricted detached player, synthetic capture in the background,
reattachment, stop and shutdown. Both used a disposable profile with account
access disabled. A separate upgrade test restored theme, scan interval,
debounce and keyboard bindings. It verified that a change made during
migration persisted and unrelated local storage was excluded.

The final UI passed 90 unit tests and 26 Playwright cases. Engine, assembly
boundaries, desktop evidence, direct-stream simulation, package layout,
and the installed extension checks passed. Full and preferred activation
agreed on a missing factory, incompatible contract and missing assembly.
The repeated standalone GameInput probe saw **zero** pads. Explicitly
creating and releasing the unused API still cost 8,010 ms for redist and
8,004 ms for inbox. Normal no-device launches skip that creation. There
is no evidence here for a connected-controller shutdown fix.

Reproduce the exports and use the [integration notes](../../tools/desktop/Benchmarks/README.md)
for the individual fixtures.

```powershell
./tools/desktop/Benchmarks/Summarize.ps1 -Directory artifacts/benchmarks/runs/upgrade16 -Csv artifacts/benchmarks/upgrade-summary16.csv -StartupCsv .agents/reports/2026-12-16-studio-optimization-upgrade.csv
pnpm --dir src/AccessRelayStudio/DesktopUi test
pnpm --dir src/AccessRelayStudio/DesktopUi test:e2e --workers=1
```

## Window transitions

[Presentation samples](2026-12-16-studio-optimization-presentation.csv)
are from the installed build using the verification option and two empty
profiles. Each mode settled for roughly two seconds and was sampled seven
times, approximately one second apart. These are short, ordered probes.
They cannot establish a new idle score, a comparison with Xbox or the
isolated effect of resource monitoring.

| Window state | Processes | Monitoring on, MB / CPU | Monitoring off, MB / CPU |
| --- | ---: | ---: | ---: |
| Visible | 7 | 147.42 / 0.506% | 137.91 / 0.408% |
| Minimized | 7 | 153.07 / 0.016% | 137.11 / 0.032% |
| Restored | 7 | 156.32 / 0.458% | 139.97 / 0.158% |
| Detached player | 8 | 189.44 / 0.269% | 180.20 / 0.473% |
| Returned to Workspace | 7 | 172.50 / 0.285% | 165.61 / 0.016% |

The original observer could not find the player through the top-level
accessibility tree. Its attempt remains in the export with all scores
blank. The revised observer located the exact owned player window by caption
and host identity, closed that window only, and checked the editor had
reattached. Both repeats passed, the extra process left, and the full trees
exited with no survivors. The main browser remained allocated. The player
was empty here. Synthetic live frames and reattachment are covered separately
in the gameplay-window test.

The host batches service status and suppresses unchanged Home messages.
The minimized phase quiets the main surface. This follows the intent of
[Microsoft's WebView2 performance guidance](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/performance).
The desktop does not suspend a browser while it may be hosting an active
session. Use `--presentation --trace` and the summarizer's
`-PresentationCsv` option to repeat.

## Win32 launch experiment

[LaunchChooser](../../tools/desktop/LaunchChooser) is a separate experiment
using a standard Windows [task dialog](https://learn.microsoft.com/en-us/windows/win32/api/commctrl/nf-commctrl-taskdialogindirect)
with two command links and Close. Choosing an entry starts the adjacent
regular host with the corresponding option, then the chooser exits. The
application still owns credentials, plug-ins, WebView2, connection and playback.
The chooser never loads a game module or a player. The installed shortcut
continues to launch the full host directly.

Both self-contained x64 builds used the same C# source, manifest, SDK,
controls and parent payload. The [13-attempt manifest](2026-12-16-studio-optimization-chooser.csv)
includes one successful keyboard pilot, three foreground interruptions and
one rejected key attempt. For the final comparison the observer looked for
the same accessible content without sending keys. All eight attempts in
four AB/BA pairs had one process, zero exit code and zero survivors.

| Measured stage | .NET Release median (p95) | Native AOT median (p95) |
| --- | ---: | ---: |
| Visible window | 362 (371) ms | 348 (350) ms |
| Accessible content | 492 (498) ms | 477 (494) ms |
| Peak private working set during startup | 6.60 (6.70) MB | 2.97 (3.18) MB |
| Accepted close through exit | 70 (86) ms | 78 (86) ms |
| Self-contained output excluding symbols | 80.37 MB, 191 files | 1.73 MB, 1 file |

The content medians differ by less than the observer's 25 ms poll interval.
The smaller footprint is real for this chooser. It does not demonstrate a
faster interactive Studio or native player, or measure the cost of opening
the selected path. The comparison is too small for a release claim.
Retain the current single-host design. Adding a selection step for everyone
would defer, and still require, the selected application's startup.

Both publishes completed without warnings. The launcher uses packed Win32
structures, a common-controls v6 manifest, a failure dialog and process start.
It needs no reflection, credentials, COM services, JSON or dynamic assemblies.
The host still needs all of those. AOT testing here cannot qualify first
connection, a clean PC, sign-in, accessibility hardware or a feature-equivalent
AOT player. See the [reproduction commands](../../tools/desktop/Benchmarks/README.md#win32-launch-experiment).

## Scope and reproduction

Machine and channel details are in the Xbox pilot. Windows 11 26300.9974, Ryzen
7 3800X with 16 logical processors, RTX 2070, 2560 × 1440 at 164 Hz. The
original running Studio and all pre-existing unrelated processes were
excluded. The desktop remained interactive, with development activity between
trials. No builds or test suites ran during scored startup blocks. First
launches in new publish directories, probes, traces, walks and idle runs
have separate scenario names. A first launch in a new folder is not a
post-reboot measurement.

Checks used .NET SDK 10.0.303, PowerShell 7.6.9, Node 25.2.1 and pnpm
11.25.0. Vitest passed 81 tests in 12 files. Portable verification passed 34
checks. All 24 Playwright tests passed using the local design preview in
Edge, including keyboard setup, focus trapping and restoration, switch
scanning and draft preservation. Windows simulated input, accessibility,
co-pilot, voice, resource
monitor, recording, checked extension loading and metadata checks passed.

The original baseline executable identifies commit `ed32b6fa29d00f60bc759358be4e7f58635194df`.
The optimized builds use `0f02d3c16b80c4d266d0d6b99cff85875c00a3b0` plus the
local working changes, including the more recent card contrast styling in
that base revision. No implementation commit was created. The build manifest
identifies assemblies and assets independently of the shared product version.
[Benchmark commands](../../tools/desktop/Benchmarks/README.md) cover the Release
publish, the isolated fixture, keyboard checks, module inventory and warm/idle
commands. The optional player flag uses the same binary. Automatic Marketplace
refresh is suppressed in verification mode. The existing signed-in experience,
optional CUDA, training and neural voice runtimes and hardware workloads need
separate qualification.

CPU is the summed process CPU delta divided by elapsed time and 16. Memory
is the simultaneous tree private working set in decimal MB. Each idle trial
settles for 60 seconds and measures 120 one-second intervals. Transient
helpers enter lifetime accounting once seen. Processes born and gone between
polls can be missed. Every clean exit requires a zero exit status and a
five-second recheck after host exit.

```powershell
$dir = 'artifacts/benchmarks/runs/perf16'
$base = '.agents/reports/2026-12-16-studio-optimization'
./tools/desktop/Benchmarks/Summarize.ps1 -Directory $dir -Csv "$base-measurements.csv" -IdleCsv "$base-idle.csv" -PagesCsv "$base-pages.csv"
./tools/desktop/Benchmarks/Compare.ps1 -Csv "$base-measurements.csv" -Scenario paired -Control installed -Candidate home
./tools/desktop/Benchmarks/Compare.ps1 -Csv "$base-measurements.csv" -Scenario warm-qualification -Control optimized -Candidate native
./tools/desktop/Benchmarks/Compare.ps1 -Csv "$base-measurements.csv" -Scenario idle-qualification -Control optimized -Candidate native
foreach ($app in 'Studio','Native') {
    ./tools/desktop/Benchmarks/Verify-Cycles.ps1 -Directory $dir -Scenario warm-qualification -App $app -Expected 30 -RequireKeyboard
}
./tools/desktop/Benchmarks/Test-Release.ps1 -Directory artifacts/benchmarks/optimized -ExpectedPacks 15
```
