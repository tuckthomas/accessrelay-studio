# Studio startup and shutdown pilot

December 15, 2026 · Windows x64 · [In-progress checklist](../plans/in-progress/studio-performance-and-xbox-labs-benchmarks.md)

**Keep the installed release available.** On this PC one validation pass removed
about 0.8 seconds of startup work. Avoiding an unused GameInput instance reduced
the median no-gamepad shutdown to 546 ms. Both timings still miss their targets.
There is no evidence yet for a change of default UI or a comparison with Xbox.

## Installed Xbox could not be used as a control

The earlier inventory recorded Microsoft.GamingApp 2612.1001.23.0. Before the
first benchmark, Windows deployment events recorded a transition through
2701.1001.44.0 to 2701.1001.45.0 at 20:38 local. The old package was no longer
registered. The [December 15 PC Gaming Preview announcement](https://www.reddit.com/r/xboxinsiders/comments/1ylsqbr/december_15_2026_pc_gaming_preview_xbox_pc_app/)
lists that exact new build. The specific Insider group is **unknown**. A PC
Gaming preview version alone cannot confirm the Labs group.

The owner requested no experimental launch. No Xbox activation, sign-in,
enrollment, Store action, reinstall, rollback or settings change was performed.
The registered startup task had state 0 and a disabled manifest default.
In-app build, Store queue and actual sign-in behavior remain unverified.
Insider Hub 1.3001.6.0 and Gaming Services 39.120.8001.0 were present.
[Microsoft's Labs page](https://labs.xbox.com/xbox-pc-app/) reports 1.7 seconds
to Home on an ASUS ROG Ally X20 and up to 70% lower memory than the November app.
These are external figures. Both local Xbox rows stay unmeasured.

## Warm launch and close

All values below use the populated verification fixture with no connected gamepad.
Each cell gives **median / p95** followed by the range in milliseconds. Three
matched pairs per experiment give a very coarse p95 equal to the maximum.
No run in these two experiments failed. Every host and all six WebView2
processes exited with code zero. No residual processes were observed after five
seconds.

| Experiment and build | Runs | Interactive Home (ms) | Close to last exit (ms) |
| --- | --- | --- | --- |
| Pack control, installed beta.53 | 12, 15, 16 | 6,092 / 6,200 (6,086–6,200) | 8,489 / 8,501 (8,477–8,501) |
| Single scan | 13, 14, 17 | 5,337 / 5,343 (5,278–5,343) | 8,487 / 8,499 (8,437–8,499) |
| Input control, single scan | 19, 22, 23 | 5,416 / 5,420 (5,290–5,420) | 8,499 / 8,500 (8,497–8,500) |
| Single scan and deferred GameInput | 20, 21, 24 | 5,332 / 5,447 (5,331–5,447) | 546 / 831 (533–831) |

Each experiment used AB, BA, AB order. The median difference between paired
observations can differ from subtracting the two group medians. Positive values
mean the candidate was faster. Intervals are 2.5th and 97.5th percentiles from
5,000 resamples of whole blocks, seed 53. With three pairs these bounds span the
observed pairwise extremes. They do not establish a population or release claim.

| Change relative to its own control | Median paired savings | 95% interval (ms) | Interpretation |
| --- | ---: | ---: | --- |
| Single scan, launch | 814 ms (13.36%) | 749 to 857 | Faster in all three pairs |
| Single scan, close | 14 ms (0.17%) | −10 to 40 | Inconclusive |
| Defer unused GameInput, launch | 85 ms (1.57%) | −157 to 88 | Inconclusive, p95 27 ms slower |
| Defer unused GameInput, close | 7,951 ms (93.58%) | 7,668 to 7,968 | Faster with no gamepad |

## Where the time went

- Diagnostic build 6 performed two full validations, 1,076 ms and 859 ms.
  Each discovered 15 versions, read 15 manifests, hashed 407 declared assets
  totaling 575,211,245 bytes and recorded zero failures. Plugin activation
  took 61 ms and profile migration 156 ms. Single-scan trace 7 recorded
  the same inventory once in 1,063 ms. The first trace write includes
  instrumentation startup. Use the untraced pairs above for comparisons.
- The shared immutable inventory preserves older packs and separates scan
  errors from plugin activation errors. Marketplace refresh replaces the
  controller inventory too. Resource hashes are still checked on use.
  No version pruning, validation bypass or persistent cache was introduced.
- Diagnostic build 6 recorded 1.60 ms joining the poller, 0.24 ms unregistering
  the callback, **8,005.80 ms** releasing the GameInput reference on the UI
  thread and 7.16 ms closing WebView2. The no-window probe independently
  timed redist 4.0.306.0 at 8,002.52 ms and inbox 0.2309.26100.9818 at
  8,009.13 ms for disposal. Both saw zero gamepads and zero readings.
- Trace 18 deferred GameInput and recorded 4.50 ms in runtime disposal and
  276 ms in accepted desktop close. Full exit took longer. The default
  desktop path still initializes eagerly with a pad present. Otherwise a
  verified unambiguous pad requests initialization on the window dispatcher.
  Polling retains Windows.Gaming.Input and raw HID while waiting. All acquired
  resources keep their original disposal path. The native reason for a slow
  release remains unresolved. Test attachment, unplug, background input,
  co-pilot, close during initialization and streaming before rollout.

## Visible idle and target score

The observer found populated Home and left it untouched. After 60 seconds it
collected a baseline and 120 one-second intervals with the host and six WebView2
processes visible in the process totals. The original Studio session was
excluded. Two additional short-lived helpers in run 5 and one in run 25
contributed CPU time. Each build has **one** usable run, so its per-run median,
range endpoints and p95 coincide. The ranges below describe the individual
memory samples. There is no between-run confidence interval.

| Run | Total private working set MB (sample range) | Host MB | Private commit MB | CPU % | Close ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| 5, installed | 239.66 (235.25–243.48) | 81.82 | 609.59 | 0.9587 | 8,497 |
| 25, combined | 234.24 (230.93–239.65) | 79.17 | 602.65 | 0.9417 | 539 |

Total private working set differed by 5.42 decimal MB (2.26%). CPU differed
by 0.017 percentage points. The two runs are insufficient to attribute either
difference to the changes. Keep the historical 203.5 MiB session observation
separate. The peak private working sets sampled during warm launch were
161.14 MB median for installed and 155.50 MB for the combined build. Memory
continued to grow after interaction.

| Absolute engineering goal | Installed | Combined candidate |
| --- | --- | --- |
| Cold under 1,000 ms | Untested | Untested |
| Warm under 400 ms | Miss, 6,092 ms | Miss, 5,332 ms |
| Visible idle under 50 MB | Miss, 239.66 MB | Miss, 234.24 MB |
| CPU under 0.1% | Miss, 0.9587% | Miss, 0.9417% |
| Close under 250 ms | Miss, 8,489 ms | Miss, 546 ms |
| Zero survivors five seconds after host exit | Met in 3/3 matched runs | Met in 3/3 matched runs |

## Method and exclusions

The [Windows harness](../../tools/desktop/Benchmarks/README.md) used the
installed executable with `--ui-verification-data`, matching the release UI
assets and retaining normal caches. Verification skips Marketplace refresh.
The isolated fixture contained three copied controller profiles and all 15
installed NBA 2K27 versions including 2.1.16. It did not copy sign-in data,
recordings or a personal browser profile. The original Studio instance stayed
open throughout. These are warm process launches on a busy desktop. Neither a
restart nor a normal release-mode first launch was attempted.

The 10 MHz monotonic clock started immediately before the launch call. Process
creation uses the Windows creation timestamp relative to launch UTC. The first
visible window (installed median 757 ms) preceded a populated Workspace
(5,997 ms) and verified interaction (6,092 ms). The observer locates the page
heading in the owned WebView2 accessibility tree, clicks Workspace in the
foreground test window, sends Tab and verifies both keyboard focus and the
visible Controller outline. It waits one second before WM_CLOSE for short runs.
The 30 second timeout counts host hangs even if a window disappears.
Exit is the last observed process exit, with a separate five-second recheck.
No debug port or tracing was enabled in the matched timings.

Observed launch sampling gaps had median 32 ms and p95 55 ms. Close gaps
while processes remained had median 16 ms and p95 39 ms. These describe
polling cadence, not guaranteed error bounds. UI Automation has its own cost.
Child discovery uses periodic snapshots and can miss very short processes.
No ambiguous or unreadable processes were reported. GPU memory, occlusion,
minimized use, first frame, audio start, physical input latency and launch to
playable were not measured. Frame-by-frame calibration remains open.

- The first fixture setup and four observer calibration attempts were excluded.
  Two could not find the browser content, two encountered focus routing errors,
  and one used the old focus method successfully.
- Three initial warm attempts and the first idle attempt used direct browser
  focus. Two warm runs succeeded. A WebView2 crash dump coincided with the
  third close and another with the idle failure at 8.25 seconds. Studio logged
  a browser access violation in the latter. The first observer mistakenly
  counted a host-only idle sample and a clean host exit as success. Both
  failures are retained in the sanitized manifest. The cause of the crashes
  was not established. Neither recurred in the matched runs.
- Traces 6–10 failed keyboard calibration. Their diagnostic stage timings
  remain useful. Traces 11 and 18 succeeded. All traced timings, including
  first launches of fresh publishes, are excluded from the warm comparisons.
- The one-scan experiment and the input experiment have separate controls.
  Keep comparisons with Xbox, native UI, cold boots and gameplay pending.

### Smaller fixtures and browser failures

Across all 38 attempts, 25 completed, nine failed observer calibration and
four lost the browser. This includes setup, diagnostics, earlier observer
versions and repeats. Do not use those mixed counts as a shipping failure rate.

For additional checks the same three profiles were copied into separate empty
and single-pack fixtures with fresh caches. Traces 26 and 27 recorded zero
assets and 28 assets (38,379,044 bytes) respectively. These results are
exploratory. Each fixture has too few attempts for a performance comparison.

| Fixture and build | Run | Interactive ms | Close ms | Outcome |
| --- | --- | ---: | ---: | --- |
| Empty, combined setup | 26 | 4,457 | 798 | Browser access violation |
| 2.1.16, combined setup | 27 | 4,871 | 816 | Passed |
| Empty, installed | 28 | 4,617 | 8,207 | Browser access violation |
| Empty, combined | 29 | 4,475 | 518 | Passed |
| 2.1.16, combined | 30 | 4,628 | 515 | Passed |
| 2.1.16, installed | 31 | 4,656 | 8,484 | Passed |
| Empty, installed repeat | 32 | 4,538 | 8,531 | Passed |
| Empty, combined repeat | 33 | 4,504 | 607 | Passed |

Runs 26 and 28 used the revised focus procedure and still returned
`0xC0000005` from the browser about 0.6 seconds after close. The host
returned zero both times. Runs 32 and 33 checked process exit codes
directly before reading final CPU time and confirmed clean repeats. A
focus change alone cannot be credited with fixing the crash. Keep the
nonzero browser exit check and compare with an external recording that
does not activate the accessibility provider before attributing a cause.

## Machine and build identity

Windows 11 Pro 26300.9974, Ryzen 7 3800X, 16 logical CPUs, 32 GiB installed,
240 GB SATA SSD on the application volume, RTX 2070 driver 32.0.16.1088,
2560 × 1440 at reported 164 Hz, 100% scale, AMD Ryzen High Performance,
2.5 Gbps Ethernet, NVIDIA HDMI audio to DENON-AVAMP and WebView2 158.0.4370.61.
Windows listed a paired Bluetooth controller but the gamepad API reported no
connected gamepad. Chrome, an IDE, ChatGPT, Edge, Store and the pre-existing
Studio session were among the background workloads.

All four builds report `1.9.0-beta.53+ed32b6fa29d00f60bc759358be4e7f58635194df`.
The three new Release outputs came from successive local changes. No new
commits were created. SHA-256 of the host DLL distinguishes them. The UI
entry file was identical across the four builds.

| Label | AccessRelayStudio.dll SHA-256 |
| --- | --- |
| installed | `64CDF41808ABFCC0370A383E1ABAFF8565EC0CF4EDC91EA2B87985EA6A594AE5` |
| diagnostic | `92CFE1A7170F06DF07120216F871052C86F4BA9B0D930AF3DAAD183B522A15DD` |
| single-scan | `46A105E6585633D41F61604A69ED0D8D764C98444CF77B8A55313309C5652D84` |
| on-demand | `46BCBB5A837DB3DE87BAB6BB2E73F6B2090CCCFA756F0100E6794AD52F58D1BB` |

The [run manifest](2026-12-15-studio-measurements.csv) and
[idle time series](2026-12-15-studio-idle.csv) omit paths, identities and
personal content. Full local runs and the three builds remain under ignored
`artifacts/benchmarks/`. Do not distribute the fixtures or crash dumps.

## Software verification

SDK 10.0.303, PowerShell 7.6.9, Node 25.2.1 and pnpm 11.25.0. Use
[the plan's commands](../plans/in-progress/studio-performance-and-xbox-labs-benchmarks.md#91-run-software-checks-against-an-isolated-release-build)
from the repository root, with a separate output for each Release publish.

| Check | Exit | Evidence |
| --- | ---: | --- |
| Frozen frontend install, Vitest and UI build | 0 each | 77 tests in 11 files. Vite warned about the 532.42 kB entry chunk. |
| Three Release publishes and benchmark build | 0 each | Existing CS8604 warning at DesktopVoiceService.cs line 36. Installed files were left in place. |
| Engine verification | 0 | 34 checks including an empty library, one and 15 versions, older profile retuning, same-timestamp corruption, missing resources, concurrent scans and an interrupted staging directory. |
| Installed plugin and live Marketplace | 0 each | NBA 2K27 2.1.16, 28 resources, changed UI rejected, snapshot consistency and one live catalog import. |
| Input probe, project boundaries, desktop evidence | 0 each | Both GameInput backends exercised without hardware, published assembly checks and resource monitoring checks. |
| Windows direct-stream and no-capture suites | 0 each | Simulated session exchange, cancellation, feedback, controller ownership, navigation and Stop. |
| Synthetic native preview | −532462766, then 0 | The old fixture passed zero source dimensions. Supplying the confirmed capture geometry to the test allowed hidden recording, stop and restart to pass without changing production validation. |

The first three native media invocations exited −532462766 because the
verification executable did not have Studio's app-local GStreamer on its
search path. Pointing only the test shell at the installed 1.26.10 runtime
resolved that prerequisite. The loopbacks use synthetic 320 × 180 H.264,
silent Opus and simulated controller reports. No Xbox app, account or console
session is required.

```powershell
$env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = (Resolve-Path '../AccessRelayStudio/Run/RemotePlay/GStreamer').Path
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --xbox-webrtc-loopback
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --xbox-webrtc-loopback --cpu-color
dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --xbox-player-reconnect
```

| Test with bundled runtime | Exit | Observed |
| --- | ---: | --- |
| Automatic color | −532462766, 0, 0 | D3D12 GPU conversion. The first run lacked decode time. Both retries reported it (2.08 and 2.06 ms). Intermittent missing telemetry remains open. |
| CPU color | 0 | CPU conversion, 2.26 ms decode, 119 decoded audio buffers. |
| Player reconnect | 0 | D3D12 GPU conversion, 24 frames in the first player and 1,394 after reopening for over a minute, zero reported renderer drops. |

All three used `d3d12h264dec` with D3D12 decoder memory. The headless
loopbacks verified received frames and measured frame rate but did not report
a total rendered frame count. Automatic approval review blocked the command
to start a debug-enabled verification session for the desktop bridge. The
policy returned no further reason. The JavaScript bridge and detached-window
checks remain unverified. Passing native checks do not cover those UI paths.

Keep this work in progress. Prioritize the browser crashes and physical input
coverage before 30-cycle testing. Compare long-idle samples across at least
five launches and qualify cold and warm starts separately before selecting a
default. Live gameplay, accessibility and user-data rollback still need their
own checks.
