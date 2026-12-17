# Studio stability and Xbox Insiders pilot

December 16, 2026 · [Checklist](../plans/in-progress/studio-performance-and-xbox-labs-benchmarks.md) · [Attempts](2026-12-16-studio-xbox-measurements.csv) · [Idle samples](2026-12-16-studio-xbox-idle.csv)

## Which Xbox app ran

On this PC, Xbox Insider Hub 1.3001.6.0 showed **Insiders Build** selected under
PC Gaming → Manage. **XBOX Labs Build** was a separate, unselected choice.
Microsoft.GamingApp 2701.1001.45.0 started XboxPcAppCE.exe from the registered
Start app identity. Gaming Services was 39.120.8001.0. No group change, Store
update, reinstall or enrollment action was performed. Keep Labs pending.
Settings → System → About confirmed **External Delta** and **main-1.0.2612.1413**.
New app experience was on, launch at sign-in off (startup task state 0),
and minimize-to-tray on. No device, account or friend identifiers are retained
in the report.

Windows 11 26300.9974, RTX 2070 driver 32.0.16.1088, 2560 × 1440 at 164 Hz,
AMD Ryzen High Performance, 2.5 Gbps Ethernet, 16 logical processors. The
original long-running instance of Studio remained open and excluded throughout.

The first Xbox opening was for inspection. The account was already signed in.
One XboxPcAppFT helper was present before launch. Ordinary close left the host,
tray, crash handler and WebView2 tree running. Count pre-existing package
processes in the simultaneous totals. Exclude shared Gaming Services and
XboxService. Retain a 30-second close timeout even if the window disappears.
A complete interaction or idle interval can be reported independently of close.
The raw records retain process lifetimes. The CSVs omit process IDs and user data.

## Xbox Insiders with a fresh host

With minimize-to-tray temporarily off, the host exited and only the original
XboxPcAppFT remained. Its private working set stays in the total. The test
brought each new Xbox window to the foreground with Windows desktop automation
before keyboard navigation. Activation time and both Tabs are included. The
clock started immediately before the registered Start app launch request.

| Fresh host phase, runs 18–20 | Median | p95 | Range |
| --- | ---: | ---: | ---: |
| Window visible | 608 ms | 628 ms | 594–628 ms |
| Featured exposed | 2,960 ms | 3,266 ms | 2,909–3,266 ms |
| Keyboard verified | **3,753 ms** | **4,160 ms** | 3,697–4,160 ms |
| Sampled peak private working set | 372.31 MB | 379.17 MB | 370.80–379.17 MB |
| Close to hidden | 25.42 ms | 26.03 ms | 24.67–26.03 ms |
| Close to host exit | 2,241 ms | 2,259 ms | 2,240–2,259 ms |
| Close to last new process exit | **2,297 ms** | **2,301 ms** | 2,278–2,301 ms |

All three interactions passed and all newly started processes exited with code
zero. There were no unreadable or ambiguous processes. The package remained
resident in 3/3 cases because the pre-existing helper persisted. Full-package
shutdown, cold starts after reboot and the explicit tray Quit command remain
unmeasured. Minimize-to-tray was restored, the startup switches rechecked and
the app closed to its tray. Enrollment stayed on Insiders.

Run 15 was lost before JSON serialization when the observer tried to read an
exit code from a packaged process it had attached to by PID. It is counted as
a failed attempt here and has no fabricated CSV row. The observer now reads
the exit code from its pinned process handle. In 16 and 17 the Xbox window
was in the background. The input guard prevented interaction in both cases.

## What crashed in Studio

Local CDB exception contexts from all four December 15 minidumps show access
violation `0xC0000005` in RivaTuner Statistics Server 7.3.3.26004. The failing
thread ran through `RTSSHooks64!RTSSCBTProc` during `CreateWindowExW`. Three
stacks return to RTSSHooks64+0x31c7, the fourth to +0x31dd. The browser in
**all four dumps** was WebView2 **159.0.4402.55**, superseding the earlier
158.0.4370.61 inventory as evidence of the actual faulting runtime. No dump
left the machine. See the [earlier pilot](2026-12-15-studio-performance-pilot.md)
for the failed attempts.

RTSS already disabled application detection for msedge.exe. Its SDK reported
level 1 for msedgewebview2.exe. With Windows elevation the built-in 29-byte
Edge template was copied to a previously absent
`Profiles\msedgewebview2.exe.cfg` in the RTSS installation. The SDK then
reported level 0 for WebView2, 0 for Edge and 1 globally. The change applies
to all apps using that executable. It leaves game profiles and Windows security
settings alone. To revert, remove just the added profile in RTSS and re-open
affected apps. No release changes RTSS settings automatically.

A new browser still mapped the hook DLL during initialization. Detection level
and mapped modules are different observations. Verify by counting actual exits
and fresh dumps. Do not mask a browser crash with a retry or a successful host
exit. Microsoft's [WebView2 troubleshooting guidance](https://learn.microsoft.com/en-us/deployedge/webview2-security-tools)
also identifies third-party DLLs as a cause of browser instability.
## Xbox Insiders with ordinary close

The marker is the visible **Featured** heading in the signed-in Home view.
Require the public **Home** and **Library** controls, focus Home, then use Tab.
If focus is still on Home after 350 ms, send a second guarded Tab. Require
keyboard focus on the visible Library control with Xbox still in front.
Both keys and the wait are included in all three results. This verifies a
visible control via accessibility. There is no recording of the Xbox focus ring.

| Resume phase, runs 09–11 | Median | p95 | Range |
| --- | ---: | ---: | ---: |
| Window visible | 302 ms | 304 ms | 301–304 ms |
| Featured exposed | 1,903 ms | 2,141 ms | 1,865–2,141 ms |
| Keyboard verified | 2,763 ms | 2,916 ms | 2,677–2,916 ms |
| Sampled peak private working set | 331.93 MB | 332.97 MB | 330.53–332.97 MB |
| Close to hidden | 25.57 ms | 26.18 ms | 24.88–26.18 ms |
| Close to exit | No exits | — | 3/3 hosts resident at 30 s |

At 30 seconds all three had 11 processes left, ten of them pre-existing.
Use nearest-rank p95, equal to the maximum for three runs. These are resumes
and cannot establish a warm-start win over a fresh Studio process.

Run 07 passively settled for 60 seconds, then recorded a baseline and 120
visible one-second intervals with 11 processes. Median private working set
**317,960,192 bytes**, host alone 27,844,608, pre-existing group 130,433,024.
Private commit **1,016,446,976 bytes**. Summed CPU used **0.3979%** of the
machine. The window hid in 28 ms and the host remained resident. Both idle
budgets were missed. This one run provides no between-run uncertainty estimate.

Keep 01, 02, 04–06 and 08 separate as calibration. The first key was rejected
by the original host-only focus guard, a click failed to anchor focus, and
single Tab or Down attempts stayed on Home. The successful calibration in 08
used the foreground child browser and a second Tab. Build and test work was
running during 08. The Xbox host for these resumes was already running when
the RTSS profile changed.


## Retest on the same WebView2 runtime

The active browser was again 159.0.4402.55. All tests used the same isolated
fixtures as December 15. The original four dump files were preserved.
The installed empty run 12 and populated candidate run 13 used no UI Automation.
They survived ten seconds from browser discovery, then closed normally. The
observer declined keyboard input on background Studio windows in 03 and 14.
Both closed cleanly and neither has an interaction score.

Runs 21–50 opened the existing single-scan, deferred-GameInput candidate,
waited for accessible **Your workspace** content, then requested normal close
one second later. The fixture alternated with each launch. No gameplay,
audio session or physical gamepad was active. The process monitor checked
for residual processes five seconds after each host exit.

| Profile | Cycles | Clean process exits | Median close | p95 | Worst | Residuals |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Empty | 15 | 105 | 484 ms | 611 ms | 611 ms | 0 |
| All 15 installed versions | 15 | 105 | 483 ms | 2,225 ms | 2,225 ms | 0 |
| Combined | 30 | 210 | 483 ms | 611 ms | 2,225 ms | 0 |

No browser exited early and no new dump appeared. The 250 ms close target
was missed in all 30 cycles (minimum 425 ms). In 40 the host exited after
169 ms and the last two WebView2 processes exited at 2,173 and 2,225 ms,
both with code zero. Report that tail latency separately from access violations.
The [cycle checker](../../tools/desktop/Benchmarks/Verify-Cycles.ps1) also
rejected a separate test copy with a simulated nonzero browser exit. The
original record remained unchanged. This block checks stability during
startup and close. It does not measure interactive startup or resource
reacquisition after streaming.


## Studio interactive pilot after the profile change

Runs 51–56 alternated installed and candidate in AB, BA, AB order. Both
used the 15-version fixture and three controller profiles with the same
verification mode. Each window was activated after it appeared. The
observer required **Your workspace**, then moved keyboard focus from
Workspace to Controller and checked the visible focus outline. All six
interactions passed. All 42 processes returned zero, with no residuals.

| Phase, median / p95 (range) | Installed beta.53, 51/54/55 | Single scan and deferred GameInput, 52/53/56 |
| --- | ---: | ---: |
| Window visible, ms | 794 / 820 (757–820) | 793 / 852 (759–852) |
| Populated content, ms | 6,063 / 6,211 (5,978–6,211) | 5,212 / 5,366 (5,147–5,366) |
| Interactive, ms | **6,184 / 6,344** (6,104–6,344) | **5,352 / 5,483** (5,272–5,483) |
| Launch peak, MB | 160.90 / 163.82 (156.88–163.82) | 154.47 / 157.42 (152.81–157.42) |
| Last exit, ms | **8,522 / 8,540** (8,499–8,540) | **485 / 511** (484–511) |

Relative to installed Studio the median paired savings were **831 ms
(13.62%)** at launch and **8,014 ms (94.29%)** at close. The 95% intervals
from 5,000 whole-pair resamples (seed 53) were 700–993 and 8,011–8,056 ms.
Three pairs give coarse intervals. The warm 400 ms target and the 250 ms
close target were both missed. The optimized median remained **1.60 s slower**
than the installed Xbox fresh-host pilot. The two applications used different
content, focus markers, background residency and profiles. These observations
do not establish a release comparison or a result against Labs.

Verification mode suppresses Marketplace refresh. The existing installed
release was not replaced. SHA-256 of the measured AccessRelayStudio.dll follows.

| Build | SHA-256 |
| --- | --- |
| Installed beta.53 | `64CDF41808ABFCC0370A383E1ABAFF8565EC0CF4EDC91EA2B87985EA6A594AE5` |
| Single scan, deferred GameInput | `46BCBB5A837DB3DE87BAB6BB2E73F6B2090CCCFA756F0100E6794AD52F58D1BB` |
| Diagnostic before refresh change | `BC7C504812E1C9DC91752CA4D5C49DCF4F8D7E028C46C29F6646CBC696DC8CDA` |
| Diagnostic after refresh change | `4B989609D122128F8419DAE58B5C254A3D9A314C4D68DAF8F187797A97FB959C` |

## Visible Home at idle

Each application had 60 seconds to settle followed by 120 one-second
intervals. The measurements use decimal MB, simultaneous private working
sets and summed CPU as a share of all 16 logical processors. CPU uses the
whole time interval. The sampling gaps ranged from 982 to 1,020 ms. There
is one completed run per configuration, so these are descriptive figures.

| Build | Run | Private working set | Host only | Private commit | CPU |
| --- | ---: | ---: | ---: | ---: | ---: |
| Xbox Insiders, resumed | 07 | 317.96 MB | 27.84 MB | 1,016.45 MB | 0.3979% |
| Studio beta.53 | 57 | 236.67 MB | 81.72 MB | 611.72 MB | 0.9618% |
| Studio single scan and deferred GameInput | 58 | 233.62 MB | 78.12 MB | 612.01 MB | 0.8935% |

Seven Studio processes were present at each sample. Each run also saw a
short-lived WebView2 process between samples. All eight exited with code zero.
The diagnostic build and tests completed during the settling period of 57,
before sampling. Xbox was resident during the Studio measurements. Visibility
checks can miss occlusion. The benchmark excludes shared Windows processes
and does not measure GPU memory.

The candidate used 3.05 MB less private working set than installed Studio and
84.34 MB less than Xbox (26.5%). It used 0.496 percentage points more CPU
than Xbox. All three missed 50 MB and 0.1% CPU. The small Studio-to-Studio
difference needs replication. There are no Labs, cold, streaming, or
physical-controller acceptance results in this session.

## Initial state transfer

Diagnostic builds emit fixed labels, byte counts and managed allocation
deltas for serialization and posting on the UI thread. They record the first
populated React commit, a paint opportunity and the first trusted input event.
The latter carries no key or pointer data. A frame callback does not measure
display presentation. These traces are excluded from the external comparison.

| Run | Bootstrap | Additional full snapshot | Status posts | First input after bootstrap |
| --- | ---: | --- | ---: | ---: |
| 59, prior timer | 112,459 B | 112,404 B after 28.8 ms | 5 | 183 ms |
| 60, revised timer | 112,467 B | None before close | 5 | 154 ms |
| 61, revised timer, no UI Automation | 112,469 B | 113,343 B after 5,141 ms | 29 | No input |

The prior startup snapshot in 59 allocated another 265,232 bytes during
serialization and posting. Starting the periodic clock after a successful
bootstrap post removes that duplicate. Explicit updates and the normal status
tick remain active. The two diagnostic builds had different first-launch
costs. Do not infer a wall-clock speedup from these three observations.

## Evidence and reproduction

There were 61 numbered attempts. The [manifest](2026-12-16-studio-xbox-measurements.csv)
contains 60 records. The remaining Xbox observer failure is described under
run 15. All 45 Studio hosts and 272 WebView2 processes exited with zero codes,
no new dumps and no residual processes. Two Studio focus interruptions are
excluded from interaction scoring. These results cover the observed conditions
on this computer and cannot guarantee future overlay compatibility.

Use the [benchmark instructions](../../tools/desktop/Benchmarks/README.md)
from the repository root. Reproduce the analysis with the local ignored records.

```powershell
$tools = './tools/desktop/Benchmarks'
$dir = 'artifacts/benchmarks/runs/dec16'
$csv = 'artifacts/benchmarks/recheck.csv'
& "$tools/Verify-Cycles.ps1" -Directory $dir
& "$tools/Summarize.ps1" -Directory $dir -Csv $csv -IdleCsv 'artifacts/benchmarks/recheck-idle.csv'
& "$tools/Compare.ps1" -Csv $csv -Scenario recheck -Control installed -Candidate on-demand
```

The updated summary also reproduced all 38 outcomes and timing and idle values
from December 15. The Release builds and 79 UI tests passed. The existing
DesktopVoiceService nullable warning and Vite bundle-size warning remain.
The tested local changes are uncommitted on base
`ed32b6fa29d00f60bc759358be4e7f58635194df`.
