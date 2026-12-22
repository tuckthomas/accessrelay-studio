# Studio performance qualification

December 16, 2026 · Windows x64 · [Plan](../plans/in-progress/studio-performance-and-xbox-labs-benchmarks.md) · [Prior installation and timings](2026-12-16-studio-optimization-pilot.md#installed-build-after-playback-and-marketplace-changes)

## Reading the results

The desktop now runs [Studio q16](#installed-remote-play-reporting-update)
with [NBA 2.1.17](#installed-studio-and-nba-add-on). See the
[interrupted recording and recovery checks](#remote-play-interruptions-in-reports)
for the current support report behavior.
The [earlier q13 installation](#current-installation-and-comparison) is the
subject of the comparison below. The [first-frame measurements](#current-upgrade-timing)
use the diagnostic report clock. The [paired launch comparison](#paired-launches-with-installed-xbox)
uses the same external observer on both programs. These numbers measure
different parts of startup. Earlier experiments and failed attempts
are retained so that the changes can be traced.

**Installed full Studio opened to a usable Workspace sooner and used
less CPU and memory than the installed Xbox Insiders app.** Xbox showed
its initial window earlier. The comparison used a populated 15-pack
Studio verification profile and a returning Xbox account on one PC.
The experimental Xbox Labs app was excluded.

| Measured endpoint | Full Studio q13 | Xbox Insiders 1520 | Evidence |
| --- | ---: | ---: | --- |
| Window visible | 788 ms | 721 ms | [30 warm pairs](#paired-launches-with-installed-xbox) |
| Populated Home | 1,807 ms | 3,303 ms | Same launches |
| Keyboard focus changed | 1,966 ms | 4,203 ms | Same launches |
| Idle CPU | 0.0684% | 0.5160% | [Five paired idle visits](#five-matched-idle-blocks) |
| Idle private working set | 143.20 MB | 335.28 MB | Same visits |
| Close through last new process exit | 879 ms | 2,528 ms | Same 30 warm pairs. Xbox retained a pre-existing helper. |

The editor met the 0.1% CPU and zero-orphan targets. It missed 400 ms
to keyboard input, 50 MB of private working set and 250 ms to full exit.
Cold starts, live console input, physical controllers and assistive
technology remain separate acceptance checks. Keep full Studio installed.
Native Home remains optional.

### Revision guide

The commit links identify local work. No branch was pushed. If a link
is unavailable on the server, `git show` with the full ID in this
checkout reads the change. Use the [published identities](2026-12-16-studio-qualification-publish-identities.csv)
and [earlier build hashes](2026-12-16-studio-qualification-builds.csv)
to identify measured files, including applications compiled before the
corresponding local commit.

| Local commit | Purpose |
| --- | --- |
| [`780de829c4c1acf763018c687d44840eb96f4899`](https://github.com/tuckthomas/accessrelay-studio/commit/780de829c4c1acf763018c687d44840eb96f4899) | Initial optimization, diagnostics and player work |
| [`2370ecf4a570c3664f493f85efdce4db0f47e495`](https://github.com/tuckthomas/accessrelay-studio/commit/2370ecf4a570c3664f493f85efdce4db0f47e495) | Resource monitoring and rollback isolation |
| [`ad29d1830d622b00584c7197bd448c960c20ab9d`](https://github.com/tuckthomas/accessrelay-studio/commit/ad29d1830d622b00584c7197bd448c960c20ab9d) | Release precompilation and account fixture |
| [`1bd1bdca8abf6ebb450ec0e04308cd5f3a524553`](https://github.com/tuckthomas/accessrelay-studio/commit/1bd1bdca8abf6ebb450ec0e04308cd5f3a524553) | Queued initialization and q11 browser shutdown |
| [`1ac76a070d4520da586dec59a6788d8c6f22b3b1`](https://github.com/tuckthomas/accessrelay-studio/commit/1ac76a070d4520da586dec59a6788d8c6f22b3b1) | Keyboard readiness and matched blocks |
| [`50587ff5edb5b72a9ea561b088b089cb3c75a672`](https://github.com/tuckthomas/accessrelay-studio/commit/50587ff5edb5b72a9ea561b088b089cb3c75a672) | Browser process wait experiment |
| [`7530639c37099f638244313ebcdcc163b16fb3b3`](https://github.com/tuckthomas/accessrelay-studio/commit/7530639c37099f638244313ebcdcc163b16fb3b3) | Fresh Insiders, foreground sampling and early failure handling |
| [`a915c37694bb42cb5ac4692f1b34b29fcba02aa5`](https://github.com/tuckthomas/accessrelay-studio/commit/a915c37694bb42cb5ac4692f1b34b29fcba02aa5) | Installed q13, final-editor close and first-use handling |
| [`bb962261ffa961ba2d62e528f39c96958754fc86`](https://github.com/tuckthomas/accessrelay-studio/commit/bb962261ffa961ba2d62e528f39c96958754fc86) | Launch manifest and independent one-second checks |
| [`c7406dff9889f566c82de3bcf2907f102545f650`](https://github.com/tuckthomas/accessrelay-studio/commit/c7406dff9889f566c82de3bcf2907f102545f650) | CPU attribution by process |

## Scope

This pass began with 43 unchecked tasks. The installed desktop client
used the `lifecycle` build on base `0f02d3c16b80c4d266d0d6b99cff85875c00a3b0`.
The installed Xbox app was still version `2701.1001.45.0`, previously
confirmed as Insiders. The Xbox Labs channel and enrollment are excluded.
Measurements of fixtures, synthetic media and simulated input are kept
separate from live qualification. The retired hour-long idle run remains
retired.

## Controller shutdown

The initial diagnostic used a separate EliteInputProbe process with no
window and no output. It saw no usable gamepad. Windows reported
GameInputRedistService as degraded in Stop Pending and GameInputSvc as
running. A reported Bluetooth device alone did not produce a WGI gamepad.
At 17:52 Eastern the same service states were present. Enumerating the
Windows.Gaming.Input Gamepads and RawGameControllers collections again
returned zero devices in both. We counted the enumerated values because
direct access to Count on the projected COM object returned no value.

Two [noninvasive CDB samples](https://learn.microsoft.com/en-us/windows-hardware/drivers/debugger/debugging-a-user-mode-process-using-cdb)
were taken from that probe during final Release, after callback removal.
Both the v4 redist entry and the v0 inbox entry reached
`GameInputRedist.dll` on this PC. The releasing thread waited in
`WaitForMultipleObjects`. A separate GameInput dispatcher was in
`CoCreateInstance` through COM and RPC to `ZwAlpcSendWaitReceivePort`.
No Studio callback was on that stack. These stack samples narrow the
delay to a runtime wait. They do not prove which service caused it.
Raw debugger output stays local. No Windows service was changed.

Microsoft documents [callback completion](https://learn.microsoft.com/en-us/gaming/gdk/docs/reference/input/gameinput/interfaces/igameinput/methods/igameinput_unregistercallback)
and [limitations of a private runtime](https://learn.microsoft.com/en-us/gaming/gdk/docs/features/common/input/overviews/input-agility-redistributable).
A private runtime could compromise background gamepad input. The application
continues to use the installed APIs.

### Native ownership experiment

Raw traces are isolated from scores. No trial had a gamepad. The probe
timed 100 read attempts without output on each API. The first pair of
worker-labelled exploratory commands did not pass the switch correctly and
was discarded. The corrected files explicitly record the owning thread
and the worker flag, and the probe now rejects unknown arguments.

| Owner and hold time | Redist disposal (ms) | Inbox disposal (ms) |
| --- | ---: | ---: |
| Main thread, 15 s | 8,012 | 8,006 |
| Dedicated thread, immediate | 8,016 | 8,004 |
| Dedicated thread, 15 s | 8,009 | 8,009 |

In the immediate worker test, redist unregistration took 0.25 ms and
final Release took 8,010 ms. Creating and disposing on the same worker
protects the window message loop, but does not speed up Windows Release.
The relevant runtime file versions were 4.0.306.0 and 0.2309.26100.9818.

### Window responsiveness and release

The [validated four-run batch](2026-12-16-studio-qualification-input.csv)
used a local Release build and a synthetic 15-pack profile. The normal
disconnected path did not create GameInput. Full Studio closed its tree
in 665 ms and native Home in 226 ms. These single probes are separate from
the keyboard and idle benchmarks.

With the isolated `--verify-gameinput --trace` switch, the host deliberately
created the real GameInput reader even without a pad. Both windows remained
visible throughout Release. A [WM_NULL check](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendmessagetimeoutw)
targeted the owned HWND every 200 ms after a 300 ms grace. Each replied
37 times with a 250 ms deadline. The worst response was 4.70 ms in Studio
and 3.37 ms in native Home. Full process-tree shutdown still took 8,568 ms
and 8,259 ms respectively. All four trials had exit code zero, zero
unreadable or ambiguous processes, and zero survivors after five seconds.
All measurements include the wait. The first exploratory native run
prepared no input because native Home normally waits for playback. The
verification switch now explicitly exercises that path in both shells.

[Verify-InputLifetime.ps1](../../tools/desktop/Benchmarks/Verify-InputLifetime.ps1)
requires creation and final release on the same polling thread and HWND
cleanup afterward on the window thread. The guarded test switch requires
an isolated verification directory and trace in the app. CI also runs
[simulated lifetime tests](../../src/AccessRelayStudio/WindowsVerification/InputLifetimeChecks.cs)
for late first packets, missing readers, replacement, disconnect, shutdown
during creation, repeat close, neutral output and an injected release error.
The API delay persists on this PC when background fallback is actually
needed. Hardware qualification is still open.

## Selective add-on refresh

[Six alternating pairs](2026-12-16-studio-qualification-refresh.csv)
timed validation alone on the same 15-version fixture. Median full validation
took 787.70 ms for 575,211,245 asset bytes. Revalidating the current release
took 56.62 ms for 38,379,044 bytes. Each trial reparsed all 15 manifests.
Trace counters and calculated asset totals matched for every run.
Selecting an older update with a different pinned version checked three
packages and 115,070,611 bytes. Resolving all inert history restored the
same 15 manifest hashes.

Run `dotnet run --project src/AccessRelayStudio/Verification -c Release -- --verify-pack-refresh artifacts/benchmarks/fixtures/all15/GamePacks`.
The engine suite checked a missing newest version, a removed folder,
a tampered historical asset with preserved timestamp, cancellation, pins
and interrupted staging. The real 2.1.16 extension passed assembly isolation,
factory failure and removal checks. The public Marketplace test downloaded
and imported one package in an isolated folder, checked the refreshed hash
and rejected a mismatched manifest. No user add-on was modified.

The UI shares an in-progress Marketplace task. Import commits recheck
cancellation, profile revision and idle state. An explicit refresh also
reconciles removals while idle. The controller drops stale history results
when an import replaces its snapshot. Previously active sessions keep their
implementation until a safe commit. Deferred versions still undergo full
validation before being used.

## Closing an active desktop session

[Verify-SessionShutdown.ps1](../../tools/desktop/Verify-SessionShutdown.ps1)
runs [the detached viewer check](../../tools/desktop/Verify-GameplayWindow.cjs)
against an isolated host and a generated Windows capture source. It passes
the main window three real WM_CLOSE requests. First it cancels with an
unsaved controller mapping, verifies the draft, then deliberately discards
it on navigation. Next it cancels while a detached viewer, silent voice
reference playback and vision diagnostic recording are all active. The
recording continues. It accepts the third request, waits for both windows
and the process to exit, checks one accepted close and decompresses
every image with exclusive file access. The next launch uses the same data.

| Trial | Complete images | Skipped | Upper bound from third request through driver completion |
| --- | ---: | ---: | ---: |
| First | 26 | 0 | 615 ms |
| Reopen | 25 | 0 | 549 ms |

Both runs saved finalized manifests. The saved reference and script were
readable after restart and the discarded mapping was inactive. The earlier
attempt incorrectly expected a reference audition to continue on the
Controller page. The service pauses it when leaving Voice. The corrected
test auditions the silent reference on Voice and checks playback progress.
No microphone, user recording, user account or controller output was used.
This covers window capture. Direct streaming gets a separate check.

### Active WebRTC and first use after shutdown

A test-only build routes the real DesktopXboxPlayer, XboxRemoteConnection
and GStreamerPeer through an in-memory signaling handler and a second local
peer. Its account store is synthetic. The code is conditionally compiled
from [PlaybackFixture.cs](../../src/AccessRelayStudio/WindowsVerification/PlaybackFixture.cs).
The packaging check rejected the fixture build. The normal app blocks
isolated Xbox account actions in both interfaces.

Run `dotnet publish src/AccessRelayStudio/AccessRelayStudio.csproj -c Release -p:StudioPlaybackFixture=true -o <fixture-build>`.
Use the complete GStreamer runtime, then run
`./tools/desktop/Verify-SessionShutdown.ps1 -Studio <fixture-build>/AccessRelayStudio.exe -SourceHelper <WindowsVerification.exe> -LocalPlayer -ExerciseGameInput`.
Omit both switches for ordinary synthetic-window verification using the release.

| Trial | First observed rendered frames / decoded silent audio buffers | Complete saved images | Xbox shutdown ms | Native input Release ms | Third close to driver end ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| Start | 14 / 48 | 20 | 82.87 | 8,014.69 | 8,831 |
| Reopen | 15 / 48 | 16 | 72.65 | 8,006.51 | 8,798 |

Each process created and closed one remote session and one real GameInput
reader. Both live viewers detached and reattached, the controller mapping
survived a canceled close, and the recording and silent voice audition
continued after another cancellation. Accepted closure finalized all 36
frames. All images had the expected decompressed byte counts. Both hosts
returned zero. Creating the fallback was deliberate in this test. There
was no physical pad, user account, console traffic or audible content.

## Switching between the running player and the editor

Run `./tools/desktop/Verify-PlayerHandoff.ps1 -Studio <fixture-build>/AccessRelayStudio.exe -GStreamerRoot <GStreamer>`.
The native surface and the editor share the real session owner, player and
decoder with a synthetic account and local silent media. Checks included an
expired sign-in, missing runtime, unavailable and empty lists, cancellation,
conflict, a stale bridge version, repeated Connect, minimize, restore, player-first
close, failed keepalive, explicit reconnect, Stop All, local sign-out and clean
editor reentry. Each successful full walk opened three sessions and deleted
three. A simulated HTTP 410 exercises the interruption handler. It cannot
measure a router outage or the service's actual timeout.

[Before](2026-12-16-studio-qualification-handoff-before.csv) and
[after](2026-12-16-studio-qualification-handoff.csv) include the process tree,
commit and both adapter counters. They are separate observations at named
steps. GPU collection took about 1.5 seconds and is unsuitable for timing
transitions. Compare the same post-sign-out step at 294.49 MB before and
205.67 MB after in decimal private working-set MB. During live playback,
returning to native Home left 269.38 MB in seven processes. After the grace
period the owner had 170.93 MB in one process, with 334.75 MB committed,
112.51 MB dedicated GPU and 60.94 MB shared GPU. Two editor retire calls
took 7.36 and 4.82 ms. Rendered frames advanced from 140 to 161 and again
from 356 to 378 after reopening, with advancing decoded audio counters and
the same player HWND. A hidden editor with pending requests or work that
needs it stays alive.

An intermediate implementation stalled a bridge response by relying on the
projected sender's identity. The replacement retains detachable delegates
bound to the correct WebView. The failing walk is excluded from the successful
memory comparisons. No live account change, routed controller output or
personal gameplay was used.

## Observer calibration

UI Automation observes both products. The search polls every 20 ms and
keyboard polling takes 10 ms plus each query. The timer frequency was 10 MHz.
Attempts 1–4 ended with zero keys when the window could not get foreground
focus. Runs 5 and 6 used only Playwright Tab inside the verified offline
browser. All runs are excluded from scored launches.

Add `--trace --frame-observer <WindowsVerification.exe> --scoped-tab <free-port>`
to all15 in a separate batch, then run
`./tools/desktop/Benchmarks/Summarize-Focus.ps1 -Directory <batch> -Destination <prefix>`.
[60 actions](2026-12-16-studio-qualification-focus.csv) changed both UIA
focus and the Controller outline. The [185 captured frames](2026-12-16-studio-qualification-frames.csv)
retain only timestamps and counts from a 7 × 9 pixel strip. All 60 transitions
went from 0 to 27 matching pixels including the center. In run 5 frames 1–2
were clear, frame 3 changed at +19.18 ms, frame 4 cleared and frame 5 changed
at +21.12 ms from the second key.

Median / nearest-rank p95 in ms were 11.25 / 21.08 to find content,
0.63 / 0.96 to query focus and 0.39 / 0.67 for the control pipe round trip.
From dispatch the DOM check finished at 12.01 / 22.74, frame receipt at
16.61 / 25.49 and reported compositor time at 20.92 / 27.17. Checking added
2.36 / 5.87 after receipt. The display reported 164 Hz. Frame intervals were
multiples of roughly 6.06 ms. Unchanged frames may be omitted and compositor
timestamps can lead receipt (median signed difference −3.26 ms). Allow at
least a refresh plus query cost. No physical scanout or console latency is
inferred from these measurements.

### Loss of the playback owner

`-Cases loss` arms an intentional exit inside only the local playback
fixture. Exit 86 occurred at 485 ms while the player, editor and WebRTC
session were running. Six children were gone by 941 ms and all stayed gone
at the five-second recheck. The same profile started with no player,
controller connection, output, capture session or stale stream statistics.
Manual reconnect advanced from 14 to 33 rendered frames with advancing audio
and Stop All released the player. An early driver read an unreliable exit
code before holding the process handle. A second test expected a signed-out
account after restart, even though the fixture seeds a synthetic token at
process start. The revised test separately expects sign-out to clear that
token in the running process. The actual console and physical output loss
checks remain hardware tests.

## Portable installation and recovery

Run `./tools/desktop/Benchmarks/Verify-MinimalInstall.ps1 -Release <publish-directory> -SourceHelper <WindowsVerification.exe> -GamePacks artifacts/benchmarks/fixtures/one/GamePacks`.
This copied the self-contained Release into an empty folder and omitted
optional GStreamer, Python, CUDA runtime, DirectML and ONNX CUDA and
TensorRT providers. The target process had a system-only PATH and no
developer environment variables. Module paths confirmed application-local
CoreCLR, Windows App Runtime and WinUI. The external test driver runs Node
and PowerShell separately. The native bridge passed Lua editing, disabled
output, recording migration, NBA settings, CPU choice, real WGC of the
synthetic window, a decoded preview and source removal. The player fixture
separately checked the missing GStreamer message and return to the editor.
This isolates the app under the installed OS and display driver. There was
no clean second PC, hardware change or trained-model inference test.

Use fresh temporary profile parents with `--recover-runtime --trace` and
`--recover-cache --trace` separately. The first sets a
[WebView2 runtime override](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/webview2-idl)
pointing at an empty directory for the child only. Three attempts verified
runtime-specific Evergreen repair guidance, accessible diagnostics, Stop All
and retry. No browser started. Relaunching the same profile normally reached
Home in 1,979 ms. Three blocked-cache attempts showed a different message
and recovered after moving only the fixture obstruction. Damaged profile
and preference files stayed intact. All [three runs](2026-12-16-studio-qualification-recovery.csv)
exited normally without residents.

## Process and GPU memory

Add `--presentation --gpu-samples --trace` to a separate full Studio
all15 run. [Samples in bytes](2026-12-16-studio-qualification-gpu.csv) pair
private working set and private commit for the same live process IDs with
dedicated and shared GPU counters. GPU sampling averaged 0.32 ms per query
(max 2.07 ms). The first five samples had no matching adapter instance.
Empty values stay unknown. Startup peaks are separate observed maxima up
to accessible content, with approximately 75–130 ms between samples.
Presentation rows are medians of seven one-second observations after a
two-second transition. This short diagnostic is separate from the longer
idle protocol. All eight tracked processes exited, last at +551 ms.

| Stage | Private MiB | Commit MiB | Dedicated GPU MiB | Shared GPU MiB |
| --- | ---: | ---: | ---: | ---: |
| Launch peak | 124.23 | 452.94 | 73.46 | 5.67 |
| Visible | 144.61 | 497.65 | 93.84 | 5.50 |
| Minimized | 149.98 | 501.88 | 92.96 | 5.25 |
| Restored | 157.26 | 518.14 | 94.55 | 5.79 |
| Detached | 185.31 | 562.57 | 116.65 | 6.32 |
| Returned | 166.56 | 523.50 | 101.16 | 5.33 |

The [playback walk](2026-12-16-studio-qualification-handoff.csv) adds active
decode, minimization and post-playback readings on a separate local stream.
After the player closed with the editor still resident the tree held
273,555,456 private bytes and 685,895,680 committed bytes, with 177,213,440
dedicated and 63,623,168 shared GPU bytes.

## Native compilation experiment

[Source](../../tools/desktop/PlayerExperiment/Program.cs) uses the production
GStreamer peer, wire messages, transport statistics and renderer. Both
self-contained x64 builds show the same named, non-activating Win32 window
off screen, verify its accessible name and owner, then connect to a second
local WebRTC peer playing the same 320 × 180 H.264 and silent Opus fixture.
No Microsoft sign-in, editor, gamepad, plugins or console are available in
this experiment. The native UI shell in Studio remains a separate build.

```powershell
foreach ($mode in 'jit','aot') {
    $flag = ($mode -eq 'aot').ToString().ToLowerInvariant()
    dotnet publish tools/desktop/PlayerExperiment -c Release -r win-x64 -p:PublishAot=$flag -o "$out/$mode" --artifacts-path "$out/obj-$mode"
}
./tools/desktop/PlayerExperiment/Measure.ps1 -Directory $out -GStreamerRoot $gst -Pairs 30 -Csv $csv
./tools/desktop/PlayerExperiment/Summarize.ps1 -Csv $csv -OutputCsv $summary
```

[30 alternating pairs](2026-12-16-studio-qualification-player.csv) completed
without failures. [Ranges, tails and 5,000-resample paired intervals](2026-12-16-studio-qualification-player-summary.csv)
use seed 53. The first two preliminary driver attempts used a reserved
PowerShell variable and an incompatible read-share mode. They and a
successful one-pair pilot are excluded. Decoder was d3d12h264dec throughout.
All 60 runs checked nine actual handshake and configuration messages, advancing
audio and video and no active controller output. The driver launches the
app directly. It holds Connect until window verification and an initial
memory read. Timings below are median / p95 in ms. The first media sample
comes after handshake with approximately 10 ms polling. Audio is a decoded
buffer and video is the sink render counter. Neither proves physical output.

| Stage | .NET Release | Native AOT |
| --- | ---: | ---: |
| Window after first message pump | 154.57 / 241.91 | 97.72 / 212.54 |
| Receiver creation | 1,062.19 / 1,118.98 | 1,024.83 / 1,114.99 |
| Connect to rendered video | 2,266.95 / 2,368.41 | 2,239.50 / 2,354.59 |
| Connect to decoded audio | 2,173.16 / 2,280.37 | 2,104.70 / 2,214.67 |
| Launch to both including driver | 2,493.62 / 2,634.01 | 2,405.15 / 2,543.81 |
| Release to exit | 294.40 / 330.40 | 277.60 / 329.78 |

The paired median window improvement was 60.45 ms (95% interval 50.73–64.09).
The 31.52 ms paired improvement from Connect to first video has an interval
of −1.42 to 44.43 ms, which includes no change. The combined improvement was
78.72 ms (42.32–109.15). Median private working sets at the window were 4.73
and 1.62 MB. With media running they were 132.42 and 126.49 MB. This is a
5.78 MB paired saving (5.43–6.27). On-disk files excluding PDBs were 192
files / 80,503,646 bytes and 2 files / 2,882,424 bytes. Both need the same
1,271 GStreamer files / 325,216,359 bytes. Native compilation does not remove
that installation cost.

### Warning review

The [first warning inventory](2026-12-16-studio-qualification-aot-review.csv)
has 61 IL2026, 63 IL3050 and one IL2072 diagnostics. Four of these were
also emitted during final analysis of the reachable player. The original
whole-runtime reference brought in dynamic plugin type lookup, stream loading
and constructor activation, reflective JSON, enum converters, HTTP JSON and
training data. The minimal projects share only the production source files
they need. Stream control serialization now uses named records and generated
metadata. The receiving peer validates payload structure. Neither final
publish required suppression or produced a warning. The experiment uses
Win32 window messages, native callbacks and the same GStreamer DLL resolver.
It has no dependency on a COM credential store or WebView2. WinUI, credential
broker operations, runtime-loaded add-ons, Python training, ONNX and editor
JSON still belong to the managed host. A clean-machine account and assistive
technology test remains necessary before proposing any AOT distribution.

### What each publish must keep

| Area | Minimal native experiments | Full Studio |
| --- | --- | --- |
| Reflection and trimming | The [chooser](../../tools/desktop/LaunchChooser/Program.cs) uses Win32 dialogs. The [player project](../../tools/desktop/PlayerExperiment/PlayerExperiment.csproj) compiles a fixed list of source files and disables reflection-based JSON defaults. | [Plug-in activation](../../src/AccessRelayStudio/Core/InstalledGamePlugins.cs) uses AssemblyLoadContext, checked streams, type lookup and Activator.CreateInstance at run time. Keep the managed host untrimmed and preserve the contracts. |
| Serialization | [Generated metadata](../../src/AccessRelayStudio/RemotePlay/GStreamerMessages.cs) covers nine production control message types. The receiving peer checks the payloads in both builds. | The desktop bridge, add-ons, training records and HTTP account calls use additional JSON types. Their dynamic paths were outside the clean player publish. |
| COM and Windows interop | The chooser calls comctl32 and user32. The [player](../../tools/desktop/PlayerExperiment/Program.cs) calls user32 and kernel32 for its HWND and message pump and loads the native GStreamer runtime. Neither sample includes WinUI or credentials. | [GameInput](../../src/AccessRelayStudio/Input/GameInputBackground.cs), [D3D11 capture](../../src/AccessRelayStudio/Vision/CaptureD3D11.cs), [GPU interop](../../src/AccessRelayStudio/Vision/CudaD3D11Interop.cs), WinUI, WebView2 and the [Windows PasswordVault adapter](../../src/AccessRelayStudio/Desktop/DesktopXboxRemotePlay.cs) remain on the regular Windows runtime. |

Only the minimal experiments qualify for the warning-free Native AOT
result. The desktop ReadyToRun publish includes managed metadata and the
runtime. Its successful isolated launch does not test credential access
on a clean OS.

## 1080p preview memory

The local WebRTC sender plays a moving 1920 × 1080 NV12 test pattern at
60 Hz through nvh264enc and silent Opus. The installed NBA 2K27 plugin is
present with a synthetic profile, assistance off and controller output off.
CPU and GPU include the local encoder and receiver. Keep these numbers
separate from console benchmarks and real game latency.

The [trial manifest](2026-12-16-studio-qualification-preview-trials.csv),
[phase summaries](2026-12-16-studio-qualification-preview-phases.csv) and
[one-second samples](2026-12-16-studio-qualification-preview-samples.csv)
include a short automatic pilot and three 120-second CPU runs. These are
exploratory single observations. Each CPU run repeated playback, capture,
ten seconds of diagnostic recording, detach, restore and Stop All. The first
canvas reused a drawing surface but fetched and decoded a BMP at each new
URL. Its larger memory footprint rejected that approach. The replacement
uses a [read-only WebView2 shared buffer](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2sharedbuffer)
per request. The page releases the mapping after copying into reusable RGBA
storage and skips superseded requests. The original accessible image remains
available for older runtimes. Timing instrumentation was added in trial 4.

| CPU trial | Median private MB, capture | Peak MB, entire walk | Capture CPU % | Frame age p95 ms¹ | Images stored |
| --- | ---: | ---: | ---: | ---: | ---: |
| 2, image URLs | 848.41 | 1,046.59 | 10.46 | 9.00 | 597 |
| 3, fetch and decode | 892.49 | 1,395.34 | 10.58 | 9.19 | 597 |
| 4, shared buffer | 660.21 | 933.60 | 8.98 | 8.20 | 597 |

¹ Median of the runtime's rolling p95 over the initial capture phase. All
three recorded five replaced observations and zero reported render drops.
The effect was in image transport and browser retention. This evidence
supports keeping the C# peer and existing native media libraries. It gives
no reason to introduce a Rust component or to change device helpers.

Attempt 5 failed during Windows counter collection before window discovery.
The verified fixture process received a normal close. The observer now
rechecks for the owned window on early errors and records transient invalid
adapter data as missing. The failed attempt is excluded from results.

### Detached preview and interruption

Attempt 6 failed the new fresh-frame check in the detached viewer. The
viewer had switched to the image fallback. The request handler now uses
the CoreWebView2 instance held by that window. Attempt 7 confirmed that
the shared canvas advanced in the viewer and again after reattachment.
Both attempts exited without a remaining host or helper. Keep these trials
outside the conversion comparison.

The [local playback runner](../../tools/desktop/Benchmarks/PlaybackRun.cjs)
stopped only its in-process sender at the end of attempt 7. It left
signaling responsive. Both tracks stopped, and 26,687 ms elapsed before
the player and capture were released. Manual reconnect succeeded in the
same process. A new video and audio report arrived after 2,114 ms and
Stop All cleared the session. The tree closed in 550 ms. This is a
different failure from the earlier HTTP 410. Slow detection of a silent
peer warranted another test with a media progress check.

### Player emergency controls

In the isolated player, the F9 message sent to the verified player window,
its system-menu command, and the full editor action each stopped an active
capture over local WebRTC. Before each action the automation checked that
video and audio were both advancing. After each stop the window disappeared,
the session was absent and controller output remained inactive. No keyboard
input was sent to another application. The OS foreground was elsewhere.
A physical shortcut test with the player focused remains separate.

## Three paired 1080p60 sessions

The [paired driver](../../tools/desktop/Benchmarks/README.md#offline-player-and-controller-qualification)
ran six fresh ten-minute sessions in automatic / CPU, CPU / automatic,
automatic / CPU order. The isolated build contained the shared preview
fix. These sessions preceded the new interruption detection and screen
reader change. The same PC ran both WebRTC peers, including `nvh264enc`
at 10 Mbps with no B frames. The sender generated a moving ball in NV12
at 1,920 × 1,080, 60 Hz and silent Opus. All 3,606 media snapshots
identified the D3D12 H.264 decoder and GPU memory. Switching color
conversion left hardware decoding on. A synthetic setup used installed
NBA 2K27 2.1.16, with controller output and automated actions off.

Each run began with playback alone. The driver started capture at 120 s,
recorded from 390 to 400 s, detached the viewer at 492 s, reattached at
552 s and invoked Stop All at 600 s. Moving frames reached the shared
canvas in all three locations. The six [exit and recording checks](2026-12-16-studio-qualification-hd-checkpoints.csv)
counted 216,508 rendered frames, 180,197 decoded audio buffers, 172,741
capture observations and 24 replacements in the analysis queue. There
were no reported render drops, lost packets, armed outputs, incomplete
recordings, nonzero exits or remaining processes. All 51 processes exited.
A separate decoder drop count was unavailable.

The [recording check](2026-12-16-studio-qualification-hd-recordings.csv)
decompressed all 3,587 images and checked **29,752,012,800 bytes** against
stride and height. The sixth clip had 597 images and the others had 598.
Every clip had consecutive source sequences, new frames, increasing capture
times, matching file and manifest sizes and zero unsaved observations.
[Individual observations](2026-12-16-studio-qualification-hd-images.csv)
and [timings](2026-12-16-studio-qualification-hd-image-metrics.csv)
contain no image data. Run the [validator](../../tools/desktop/Benchmarks/Assert-DiagnosticFrames.ps1)
against each synthetic `VisionDiagnostics` manifest to repeat the file checks.

### Timings and resource costs

[Six runs](2026-12-16-studio-qualification-hd-trials.csv) and
[absolute summaries](2026-12-16-studio-qualification-hd-timings.csv)
show median / p95 in milliseconds. These timings include scripted setup
of a profile, commands and observation overhead. They are unsuitable for
a direct comparison with Home startup or a live console.

| Interval | Median | p95 |
| --- | ---: | ---: |
| Launch to accessible Home | 1,971 | 2,168 |
| Open Live Gameplay | 162 | 402 |
| Open through synthetic list availability | 228 | 479 |
| Launch to scripted Connect | 4,907 | 5,627 |
| Receiver creation through first decoded audio | 2,829 | 2,933 |
| Receiver creation through first decoded video | 2,895 | 3,011 |
| Receiver creation through first positive render check | 3,031 | 3,097 |
| Launch to render check, bounded by dispatch and authorization | 7,906–7,932 | 8,711–8,738 |
| Connect to the first periodic audio and video summary | 4,009 | 4,093 |
| Accepted close to final exit | 621 | 666 |

Peak private working set was 779 / 887 MB and private commit 1,354 / 1,446
MB. Peak dedicated and shared adapter allocations were 395 / 398 MB and
219 / 231 MB respectively. Do not add adapter values to RAM. The observer
matched 3,594 of 3,606 media samples to external CPU and GPU observations.
Unmatched points stay blank. CPU is the percentage of machine capacity.
GPU is the busiest owned engine. Both include work for the synthetic sender.

| Phase or metric | Automatic | CPU conversion | Paired CPU minus automatic, 95% interval |
| --- | ---: | ---: | ---: |
| Playback CPU | 6.045% | 5.836% | −0.209 points (−0.421 to 0.009) |
| Capture CPU | 7.371% | 9.119% | 1.830 points (1.674 to 1.838) |
| Capture GPU | 14.770% | 14.772% | 0.014 points (0.003 to 0.020) |
| Capture private working set | 662.87 MB | 689.77 MB | 29.07 MB (26.91 to 43.62) |
| Capture frame age, rolling p95 | 4.135 ms | 8.342 ms | 4.332 ms (4.193 to 4.343) |
| Readback, rolling p95 | 1.262 ms | 1.753 ms | 0.490 ms (0.490 to 0.535) |
| Analysis, rolling p95 | 0.0046 ms | 0.0052 ms | 0.0006 ms (0.0004 to 0.0008) |
| Recording CPU | 8.695% | 10.588% | 1.585 points (0.890 to 2.201) |
| Detached CPU | 7.509% | 9.312% | 1.690 points (1.516 to 1.815) |
| Peak private working set | 762.95 MB | 817.18 MB | 54.23 MB (42.02 to 113.25) |

[Per-second observations](2026-12-16-studio-qualification-hd-samples.csv),
[phase summaries](2026-12-16-studio-qualification-hd-phases.csv) and
[paired estimates](2026-12-16-studio-qualification-hd-pairs.csv) separate
the six phases. The figures above use the median of each run's phase
medians. For rolling p95 values, that is the typical reported p95.
Intervals use 5,000 resamples of **three pairs**, giving very limited
precision. The synthetic scene has no learned model running. Automatic
conversion cut capture CPU by 19.89% and reported frame age by 50.95%.
Retain CPU as a fallback. Automatic trials took 80 ms longer at the median
paired first render check, even before capture started. Page opening
also varied before conversion was used. This comparison does not isolate a
conversion cost during launch.

### Playback pacing

[Decoder callback intervals](2026-12-16-studio-qualification-hd-cadence.csv)
and the [overview](2026-12-16-studio-qualification-hd-overview.csv) cover
216,625 video and 180,191 audio intervals. Video medians by one-second
window were typically 14.77–15.01 ms and the typical window p95 was
30.50–30.60 ms. The corresponding audio figures were 20.00 ms and
20.14–20.17 ms. No interval buffer overflowed. Six audio intervals
exceeded 50 ms, exactly one in the initial window per run (142–199 ms).
No subsequent audio callback gap exceeded 50 ms. These are decoder
observations of a silent source. Speaker output remains unmeasured.

Trial 4 had all 12 video callback gaps over 50 ms, during playback alone
61–70 seconds from launch. The largest was 82.31 ms. The affected windows
still decoded 60 or 61 frames and the mean decoder time rose as high as
4.84 ms. Neither capture nor UI detachment was active. Keep this irregularity
in the result. The counters cannot prove smooth physical presentation or
identify the cause. The other five maximum intervals were 35.68–41.51 ms.

Median decode time was 2.07–2.08 ms, jitter 2.34–2.43 ms and decoded rate
60.07–60.12 Hz. Reported round trip was zero on the local route in 3,000
readings and unavailable throughout trial 4. Jitter buffer duration was
unavailable. Independent RTP origins and last-buffer timestamps cannot
measure audible synchronization, physical controller delay or console
network latency.

## Native status announcements

On the initial verification build the Windows accessibility tree contained
the expired-account recovery message, but a listener subscribed to the
window received no live-region event during the five-second check. The
[WinUI status helper](../../src/AccessRelayStudio/Desktop/DesktopAnnouncement.cs)
now raises the [live-region change](https://learn.microsoft.com/en-us/accessibility-tools-docs/items/uwpxaml/text_livesetting)
after focus settles, only when the current surface is still visible and
the text still applies. Native Home, startup recovery, delayed close and
the emergency stop feedback use it. The [test listener](../../tools/desktop/Verify-PlayerHandoff.ps1)
checked the emitting process, visible text and event on the specific
verification window. Both the expired-account and missing-media-runtime
messages reached the listener. This establishes Windows event delivery.
Narrator speech, hardware switch operation and system-wide 200% scaling
still require testing.

Reproduce with `Verify-PlayerHandoff.ps1 -Studio $hostFile -GStreamerRoot $gst -Cases expired,missing`
using the isolated build described above. The regular Release layout
check explicitly rejected this instrumented publication.

## Interrupted media and explicit reconnect

The [before and after attempts](2026-12-16-studio-qualification-outages.csv) used
the same in-process sender cut with responsive signaling. The
[connection monitor](../../src/AccessRelayStudio/RemotePlay/XboxRemoteConnection.cs)
requires both tracks to have started and eight continuous seconds without
a new audio buffer, decoded video frame or render advance. It resets on
missing evidence or a sample gap of more than three seconds. The first
test caught the preceding unknown frame rate still being counted as
the start of a stall. Both endpoints of the interval now require valid
counters. The transient, minimized, post-sleep and sustained cases passed.

| Local run | Lost peer to release | Reconnect to new summary | Next video / audio / capture counts | Exit |
| --- | ---: | ---: | --- | ---: |
| Prior automatic | 26,687 ms | 2,114 ms | Additional progress unmeasured | 550 ms |
| Updated automatic | 10,560 ms | 2,156 ms | 147 / 96 / 65 | 563 ms |
| Updated CPU | 10,409 ms | 2,127 ms | 152 / 100 / 69 | 603 ms |

Both follow-ups checked the old preview was gone, no automatic capture
restart occurred and controller output stayed off. After explicit Connect
and Start, the shared canvas advanced, decoded audio and rendered video
increased and Stop All released the second session. Both had two creates,
two deletes, eight clean process exits and no residuals. This validates a
lost peer under controlled conditions. A real console, LAN outage, audible
output and physical input remain outside the test. Reproduce with the
[separate short interruption batch](../../tools/desktop/Benchmarks/README.md#offline-player-and-controller-qualification).

## Input to the captured player window

The [response protocol](../../tools/desktop/Benchmarks/README.md#timing-and-external-observation)
used 30 D-pad Down presses per build to toggle a two-state synthetic
selection. The local WebRTC sender changed color and produced a short
muted audio cue only after receiving the matching report. A second
process checked the center 9 × 9 patch of the verified player window
through Windows Graphics Capture. Both processes used the same performance
counter. No physical input, virtual device, speaker output, game image or
private audio was involved. These measurements cover the local software
path. They do not predict console, physical controller or display latency.

| Build | Captured Hz | Dispatch to changed compositor time, median / p95 ms | Dispatch to checked pixels, median / p95 ms | Audio decode median ms | p95 prior-to-changed gap ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| Full Studio | 56.54 | 39.53 / 53.58 | 36.70 / 55.94 | 31.46 | 30.30 |
| Native Home | 56.73 | 39.08 / 56.95 | 34.86 / 52.09 | 31.92 | 36.36 |
| Minimal .NET | 56.83 | 39.42 / 53.62 | 34.97 / 49.20 | 31.49 | 36.36 |
| Minimal AOT | 56.93 | 37.77 / 55.05 | 32.78 / 48.88 | 31.35 | 30.30 |

All [120 presses](2026-12-16-studio-qualification-response-actions.csv)
had exactly one corresponding state change, decoded cue and receiver
timestamp. No observed sequence number was skipped. The
[frame table](2026-12-16-studio-qualification-response-frames.csv)
contains 6,457 frame observations relative to the first dispatch in
each run. The initial reduction rejected the data because it required
local receipt after compositor time. The [earlier calibration](#observer-calibration)
had already shown why that check was wrong. The median signed difference
was −5.73 to −6.24 ms. The corrected reducer validates order independently
in each series and preserves both times without clamping. The previous
and changed frame gap bounds uncertainty more directly than the display
refresh alone. With one process per build and 30 dependent observations,
the apparent differences are too small to rank the builds.

[Ranges and tails](2026-12-16-studio-qualification-response-metrics.csv)
and [trial summaries](2026-12-16-studio-qualification-response-summary.csv)
separate dispatch (0.05–0.07 ms median), sender receipt (0.70–0.76 ms),
composition, frame receipt and pixel inspection. Compositor time minus
decoded cue time had medians of 8.55–9.37 ms. Individual differences
ranged from −8.52 to 41.09 ms. A silent decoder probe cannot establish
audible A/V synchronization.

In the two [HD shell runs](2026-12-16-studio-qualification-response-shell.csv),
Connect to a positive render check took 3,104 ms full and 2,831 ms native.
[First scripted response](2026-12-16-studio-qualification-response-first-action.csv)
was 9,381 / 6,902 ms from launch. This includes **2,639 / 2,708 ms of
observer setup and deliberate hold** after the first render. The first
press itself took 52.62 / 52.25 ms to the compositor change. Keep these
scripted runs separate from interactive Home timing.

## Separating the editor from compilation

Three comparisons answer different questions. The same managed desktop
binary opens full Studio or the opt-in native screen. The minimal Win32
player is compiled twice to isolate compilation. The handoff test opens
and closes the editor within one active session. All use local H.264 /
Opus. Compare only within each experiment.

The [shell trial data](2026-12-16-studio-qualification-timing-trials.csv)
cover six alternating pairs with a 320 × 180 source, fresh verification
directories and no installed pack. All 12 hosts exited cleanly. No process
exited during a memory read. Values are median / p95 in ms unless specified.
[Absolute ranges](2026-12-16-studio-qualification-timing-summary.csv)
and [paired intervals](2026-12-16-studio-qualification-timing-pairs.csv)
use the [timing driver](../../tools/desktop/Benchmarks/README.md#timing-and-external-observation).

| Milestone | Full | Native | Median paired saving (95% interval) |
| --- | ---: | ---: | ---: |
| Host Home signal | 1,851 / 2,005 | 1,022 / 1,231 | 809 (684 to 930) |
| First discovery request | 44.9 / 47.7 | 50.9 / 53.1 | −5.0 (−9.4 to −1.3) |
| Launch through first list | 3,519 / 3,755 | 1,180 / 1,413 | 2,257 (2,094 to 2,512) |
| Launch through Connect command | 3,553 / 3,789 | 1,245 / 1,527 | 2,198 (2,053 to 2,482) |
| Connect through first decoded audio | 2,160 / 2,213 | 1,959 / 2,193 | 215 (67 to 279) |
| Connect through first render check | 2,336 / 2,426 | 2,111 / 2,333 | 231 (107 to 303) |
| Scripted launch through render check | 5,926 / 6,124 | 3,297 / 3,860 | 2,369 (2,239 to 2,767) |
| Playing private working set, MB | 286.94 / 296.91 | 166.44 / 167.80 | 121.20 (117.66 to 129.14) |

The full path waited for a verified browser debugger and driver before
changing workspaces. The native test invoked the Windows controls and
confirmed console availability a second time. The larger scripted launch
difference therefore includes the drivers. Even the two Home signals
differ in meaning. Use the separate keyboard trials to compare startup.
The shared Connect event excludes this driver setup. The difference was
already 147 ms at provisioning and 214 ms by authorization. The experiment
does not assign the entire difference to WebView2 alone.

During playback the full shell used seven processes, 734 MB private commit
and 188 MB dedicated GPU memory. Native used one process, 334 MB commit
and 113 MB dedicated. The [same-session experiment](#switching-between-the-running-player-and-the-editor)
showed that six helpers reappeared when opening the editor. After five
seconds back on native Home the optional editor retired and the session
returned to one process at 171 MB. Keep the fast switch for short returns.

The [30 minimal-player pairs](#native-compilation-experiment)
isolated JIT versus AOT. AOT saved 60.45 ms to the window and 5.78 MB
of private working set during playback (5.43–6.27 MB). The 31.52 ms
median improvement in first video had an interval from −1.42 to 44.43 ms.
The larger memory benefit came from omitting the editor and its helpers.
Both desktop paths still use WinUI. The local experiment cannot support
a claim that removing WinUI is necessary. [Microsoft's Labs description](https://labs.xbox.com/xbox-pc-app/)
credits a Rust rewrite without isolating the effect of deleting either
Windows UI technology. Keep managed full Studio as the default until
the optional player is qualified with a console and assistive hardware.

## Capture and controller scheduling

Three alternating HD pairs used the [scheduling driver](../../tools/desktop/Benchmarks/Measure-Scheduling.ps1).
The verification process attached a simulated controller to the same
local WebRTC peer. No virtual device, console, game input or physical
output was connected. The test acquired a fresh actual 1080p frame,
submitted a fixed 100 ms forecast and verified the matching state
changes and neutral report at the receiver. There was no model inference.

[All six runs](2026-12-16-studio-qualification-schedule-trials.csv)
completed, with 3,099 published frames, 15,818 accepted channel writes
and no dropped observations, rejected predictions or writes, missed
deadlines or canceled attempts. All 180 actions were eligible for
feedback. Numbers below pool [90 actions per mode](2026-12-16-studio-qualification-schedule-actions.csv)
for descriptive median / p95 in milliseconds.

| Metric | Automatic | CPU conversion |
| --- | ---: | ---: |
| Frame age at forecast | 3.41 / 4.03 | 7.53 / 8.62 |
| Readback | 1.00 / 1.20 | 1.09 / 1.50 |
| Start lateness | 0.35 / 0.61 | 0.31 / 0.90 |
| Anchor lateness | 1.12 / 2.22 | 1.43 / 2.35 |

[Per-session distributions](2026-12-16-studio-qualification-schedule-summary.csv)
and [whole-pair intervals](2026-12-16-studio-qualification-schedule-pairs.csv)
show 4.18 ms median paired savings in frame age (4.00–4.40 ms). The
difference in start lateness was unresolved (−0.11 to 0.02 ms).
Median per-run channel write p95 was 0.037 / 0.039 ms and deadline
lock wait p95 0.048 / 0.049 ms. The lock and write counters retain up to
256 recent samples per path. The three pairs agree with the ten-minute
capture comparison on freshness. Keep the automatic route and the
working CPU fallback. These results do not measure a physical controller,
a real scene or learned-model accuracy.

## Foreground playback and keyboard routing

The original three emergency paths were checked in the background. For
an attended retest, `Verify-PlayerHandoff.ps1 -Cases focused` starts a
live test stream, opens the editor, starts capture and returns to the player.
The first attempt with a desktop automation key did not stop it. The desktop
automation surface addressed the main Studio window and exposed the player
as an owned surface. The actual destination of that key was unverified.
The scoped retest waited for the player to stay in front for 500 ms and
verified the receiving handle, root, process and focus with
[GetGUIThreadInfo](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getguithreadinfo).
It posted F9 only to the current keyboard recipient. Windows identified
the player itself. Playback and capture stopped, the editor reopened
and the checks found no armed output. This exercises keyboard routing
using a message in a foreground application. A physical keyboard or
assistive switch test remains separate.

A second test moved focus to native Home. Even with a
[button accelerator](https://learn.microsoft.com/en-us/windows/apps/develop/input/keyboard-accelerators),
the first attempt failed while the top-level window itself held focus.
Focusing Open Studio made the next scoped F9 work. The focus check now
rejects a bare Home handle and does not set focus on an individual control.

Studio now restores a keyboard target on activation and after a hidden editor
retires, only if the outer Studio window still holds keyboard focus. A
focused player, a selected control and other applications retain their focus.
With `-Cases owner`, the next Home activation reached a child without a
manual click or focus override. With `-Cases focused`, the actual player
received the key. Both checks passed during live playback and capture. The
regular suite used the editor button and the editor F9 shortcut separately,
then required a clean restart after each action. All 98 UI unit tests and
26 Edge preview cases passed. The supplemental front-end tests reject held or
modified F9 in the editor and verify listener removal after unmount.

## Playback data across upgrade and rollback

The [four production visits](2026-12-16-studio-qualification-rollback-q5.csv)
opened the same isolated data directory with the prior installed build,
the new build, the prior build again and the new build again. The first
attempt expected the prior host to reject selecting Xbox capture in
verification. That version accepted the selection. The check stopped
before making the new setup and did not request sign-in or a connection.
The round trip now sends no Xbox commands. The candidate-only bridge
test separately passed the restricted-account and protocol checks.

Each successful visit reloaded installed NBA 2K27 2.1.16 and its synthetic
shot, 35/65 blend, 2K view, −7 ms shot correction, +3 ms tempo correction,
saved controller setup, 9/12 percent deadzones and an unbound Lua script.
The Windows verifier opened the synthetic calibration archive and
checked the timing and rejection of mismatched dimensions. Each visit
decoded all 598 images from the first paired HD recording. All 638
tracked file hashes matched after each transition. The host and browser
exited cleanly every time. No output or scripts were armed.

Run [Verify-PlaybackRollback.ps1](../../tools/desktop/Verify-PlaybackRollback.ps1)
with `-Previous` and `-Candidate` pointing to ordinary published executables,
`-RecordingFixture` pointing at a complete `1-auto` synthetic HD result
and `-SourceHelper` pointing at the Release Windows verifier. The script
copies the data under a new temporary root. No personal clip, real
account or credential is needed. The distribution rehearsal separately
swapped the managed files and editor on a copy, simulated a validation
failure and verified the original 39 tracked payload hashes on restore.

The ordinary-build shutdown test kept detached capture, synthetic
recording and silent audio through two rejected closes. Both accepted
closes finalized all 30 and 29 images and exited in 598 and 565 ms,
including prompt and driver work. With real GameInput deliberately
loaded and a local test player, both repeats finalized all 19 images
in each clip and exited in 8,877 and 8,724 ms. Do not use forced
GameInput or active recordings as idle timing observations.

## Cost of the resource panel

The [initial packaged trace](2026-12-16-studio-qualification-resources-q5-counters.csv)
sampled the visible panel 15 times. Total wall time per sample was
19.08 ms median, 76.81 ms p95. Host process readings accounted for
16.62 ms median and GPU queries 2.33 ms. Median allocation on the sampling
thread was 254,968 bytes. This particular integration run overlapped
other verification work. Its timings identify a cost to investigate.
They are excluded from the scored idle comparison.

With the panel in view, [two 15-second windows](2026-12-16-studio-qualification-resources-q5-traffic.csv)
produced 15 status messages with monitoring enabled and none with it
disabled. Snapshot traffic accounts for the remaining 3 and 2 messages.
Scrolling out of view paused sampling, keyboard focus brought it back
and the saved preference stayed enabled. The packaged editor also passed
20 controller returns and the separate detached viewer test.

A separate [process counter check](2026-12-16-studio-qualification-counter-probe.csv)
rotated three routes for 30 measured reads each after three warmups.
The probe used the same Windows process for all reads. Every route refreshed
the managed process and read total CPU time. Reading both memory counters
and the managed thread collection took 13.50 ms median. Replacing the
thread count with a [Tool Help snapshot](https://learn.microsoft.com/en-us/windows/win32/api/tlhelp32/nf-tlhelp32-createtoolhelp32snapshot)
took 25.22 ms. Reading just CPU, working set and private commit with
[GetProcessMemoryInfo](https://learn.microsoft.com/en-us/windows/win32/api/psapi/nf-psapi-getprocessmemoryinfo)
took 0.04 ms. Those times are per observation on this PC, measured with
a stopwatch. They do not represent the percentage of machine CPU in use.

The [release-stage recovery check](2026-12-16-studio-qualification-recovery.csv) first ran during a separate rollback
test. The observer flagged six new ambiguous helpers and excluded the
repaired-runtime attempt. It saw no residuals. A fresh run by itself
completed all three cases in order, including recovery with no browser,
a repaired installation and a blocked data directory. No missing-runtime
test reused the normal profile.

## Xbox channel at the end of the comparison

At 15:38 Eastern on December 16, Xbox Insider Hub 1.3001.6.0 showed
**PC Gaming → Joined → Your group → Insiders Build · This PC**.
The Windows package query returned `Microsoft.GamingApp 2701.1001.45.0`.
The visual check was necessary because the text interface returned no
controls. The active group and package match the [earlier benchmark](2026-12-16-studio-xbox-pilot.md).
The channel never changed, so no Store update, uninstall, reinstall,
account switch or enrollment reversal was needed. The Insiders results
remain separate from any future Labs results. No account screenshot was
retained. The tray-only process still had no independently targetable
Quit menu in the desktop automation surface.

### What changed in the Microsoft preview

[Microsoft](https://labs.xbox.com/xbox-pc-app/) describes a Rust rewrite
and an internal 1.7 s time to Home on a ROG Ally X20. The comparison is
against its November app. The published load time has a different
machine, observer and endpoint from the keyboard measurement here.
[Windows Latest's module inspection](https://www.windowslatest.com/2026/12/16/even-microsofts-own-engineers-are-skipping-windows-11s-winui-as-its-rebuilt-xbox-app-uses-rust-and-gpui-instead-and-boots-in-under-two-seconds/)
reported GPUI, no loaded WinUI assembly and no WebView2 process.
This was an independent inspection of that preview. Neither report holds
language, UI and workload constant to identify the cost of each part.

Our native Home keeps WinUI and removes the need to start the editor,
WebView2, plug-ins and their services. The [same-binary test](#separating-the-editor-from-compilation)
quantifies the combined cost, including how much of the memory saving
disappears on opening the editor. A Win32 chooser and a small AOT player
also change feature coverage. None isolates WinUI by itself.

## Lower-cost process and GPU readings

[Commit 2370ecf4a570c3664f493f85efdce4db0f47e495](https://github.com/tuckthomas/accessrelay-studio/commit/2370ecf4a570c3664f493f85efdce4db0f47e495)
keeps CPU and memory at one second, labels the ten-second thread
count and reads the Windows GPU array in a reusable, bounded buffer.
It rejects invalid names, out-of-range offsets, invalid counter status
and non-finite values. The local repository contains this commit.
No push was made. Use `git show 2370ecf4a570c3664f493f85efdce4db0f47e495`
to inspect the exact code offline.

The [packaged retest](2026-12-16-studio-qualification-resources-q6-counters.csv)
recorded 15 samples with visible meters. All 15 had current process
memory, GPU usage and video memory. One included a thread count refresh.
Median / p95 sampler wall time was 2.00 / 15.68 ms, including 0.03 / 14.05 ms
for host process readings. Median allocation fell from 254,968 to
2,696 bytes. [Bridge traffic](2026-12-16-studio-qualification-resources-q6-traffic.csv)
included 15 status messages when enabled and zero after disabling.
There were two snapshots in each window. The initial trace and retest
were diagnostic windows with different background activity. Use the idle
matrix for any claim about total CPU or memory.

## Desktop precompilation

[ReadyToRun](https://learn.microsoft.com/en-us/dotnet/core/deploying/ready-to-run)
precompiles managed code at publish time. The desktop retains both WinUI
and its editor. All of these pilots timed the first accessible Home with
the same populated 15-pack fixture. They omit keyboard input.
All use the code from local [commit 780de829c4c1acf763018c687d44840eb96f4899](https://github.com/tuckthomas/accessrelay-studio/commit/780de829c4c1acf763018c687d44840eb96f4899).
The full precompiled distribution was 54.66 MiB larger. The initial test
used `dotnet publish` with `-c Release -r win-x64 -p:PublishReadyToRun=true -p:PublishReadyToRunShowWarnings=true`
and a fresh artifacts directory. It produced no publishing warnings.

| Comparison | Pairs | Normal ms, median / p95 | Candidate ms, median / p95 | Paired savings in ms (95% interval) |
| --- | ---: | ---: | ---: | ---: |
| [Full pilot](2026-12-16-studio-qualification-r2r-runs.csv) · [intervals](2026-12-16-studio-qualification-r2r-pairs.csv) | 6 | 2,006 / 2,068 | 1,783 / 2,194 | 248 (−93 to 299) |
| [Full retest](2026-12-16-studio-qualification-r2r-retest-runs.csv) · [intervals](2026-12-16-studio-qualification-r2r-retest-pairs.csv) | 18 | 1,899 / 2,062 | 1,700 / 2,044 | 190 (142 to 213) |
| [Four Studio assemblies](2026-12-16-studio-qualification-r2r-host-runs.csv) · [intervals](2026-12-16-studio-qualification-r2r-host-pairs.csv) | 10 | 1,899 / 2,063 | 1,866 / 2,296 | 27 (−133 to 114) |
| [Studio and UI dependencies](2026-12-16-studio-qualification-r2r-ui-runs.csv) · [intervals](2026-12-16-studio-qualification-r2r-ui-pairs.csv) | 10 | 1,955 / 2,169 | 1,876 / 2,196 | 113 (−38 to 233) |

Only the full retest separated the paired savings from zero. The last
comparison had 20 successful launches and 140 clean process exits.
[Commit ad29d1830d622b00584c7197bd448c960c20ab9d](https://github.com/tuckthomas/accessrelay-studio/commit/ad29d1830d622b00584c7197bd448c960c20ab9d)
enables the full option for the production x64 Release desktop publish.
Use `-p:PublishReadyToRun=false` for the ordinary desktop. The app still
loads plug-ins dynamically. The MCP project stays separate.

## Early close and simultaneous launch

The first precompiled release passed the [resource sampling test](2026-12-16-studio-qualification-resources-q7-counters.csv)
and [message check](2026-12-16-studio-qualification-resources-q7-traffic.csv).
During overlapping, isolated verification runs, one Studio process
failed in Microsoft.UI.Xaml.dll at 15:48:01 local time with exception
`0xc000027b` and a stowed `0x8000FFFF`. That run ended before
the environment-complete trace event. The recorded stack included
the XAML Loaded event and a protected dispatcher callback. The dump
lacked the full stowed stack. This suggests reentrancy during startup.
It does not establish the exact callback or a separate browser crash.
The original WebView2 crash investigation is documented in the
[optimization report](2026-12-16-studio-optimization-pilot.md).

A concurrent upgrade attempt also failed the combined exit check.
The original check did not distinguish a late process from a nonzero exit.
Both checks now report the failure separately. A serial repeat passed
[all four visits](2026-12-16-studio-qualification-rollback-q7.csv),
including the simulated account boundary and 638 files per visit.
Serial active-session checks passed too. These retries do not erase either
initial failure. This build was held back from installation.

The [launch and close stress test](../../tools/desktop/Benchmarks/Verify-ConcurrentStartup.ps1)
starts one or two production binaries offline with a separate, disposable
data directory per window. It records the first frame before sending a
normal close request. [Per-window records](2026-12-16-studio-qualification-early-close.csv)
and [helper lifetimes](2026-12-16-studio-qualification-early-close-helpers.csv)
retain the failed and passing attempts. Old rows without individual exit
times predate those measurements. Pair-level fields repeat on both rows.
Sum the unique pairs. A negative `AfterHostMs` means the helper exited
before its host. These are deliberate races, outside the speed comparison.

| Variant | What happened |
| --- | --- |
| Ordinary build q6 and precompiled q7 | Both sometimes left ten of twelve helpers active five seconds after the hosts exited. The last exited 6.40 and 6.45 s after the last host respectively. |
| Queued startup q8 | Move browser creation outside the XAML Loaded callback for both shells. A single fresh profile still reproduced a 6.49 s late exit. The renderer finished in 40 ms. The other five helpers finished 6.56–6.71 s after Close, all with code zero. |
| Local runtime trace q8trace | The embedded view received Close at 1,468 ms and exited its main run loop at 1,674 ms relative to trace start. Tracing stopped there. The last helper finished 6,495 ms after Close. This separates runtime teardown from the Studio renderer. It does not establish the cause inside the runtime. |
| Earlier controller release q9 | One clean pair, then ten helpers still running at the recheck. Closing the controller before WinUI teardown was insufficient. |
| Browser exit notification q10 | 20 hosts and 120 helpers exited normally. No residuals, startup errors or failed release notifications. Fourteen hosts took over five seconds. Median close to host exit 6,993 ms, worst 7,692 ms. Six consecutive opens on one profile also passed, with one slow close of 6,880 ms. Disk compression of older discarded pilot builds overlapped part of this stress run. |
| Two windows on the same profile | q10 incorrectly waited for the second client. The first window took 3,910 ms to exit. q11 uses a shared file handle in the profile while each editor is open. The first windows exited in 246 and 250 ms. The other windows remained responsive and released all seven helpers when closed in each run. |

The [WebView2 environment contract](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2environment#browserprocessexited)
allows multiple apps to share a browser. The last editor listens for
release of its specific browser, lets input and media cleanup proceed,
and announces the wait if the browser still owns the profile after 750 ms.
The wait has an eight-second limit beyond that point. Timeouts are traced
and fail the stress check. No browser process is killed. We count elapsed
time from Close through the last process, including the new wait.

## Production rollback with shared browser handling

The [four q11 visits](2026-12-16-studio-qualification-rollback-q11.csv)
started the retained program, upgraded, restored it and reinstalled the
candidate in the same isolated data directory. Close took 515, 764,
554 and 765 ms respectively. Both builds loaded the simulated account
and the same add-on, calibration and recording. The verifier decoded all
598 frames on each visit and checked 638 file hashes. Each account probe
used a separate process. Initial versions reused generated proxy types
across two assembly contexts and failed type resolution. The isolated
probes passed and rejected an invalid synthetic fixture marker. No credential or
Xbox service access was involved.

The q11 active-session checks preserved a dirty edit through two refused
closes. Each kept the detached capture, recording and silent audio active.
After confirmation, 27 and 25 images respectively were complete. Exit
took 1,035 and 937 ms including prompt and driver time. The portable copy
also passed without optional inference or media providers. The missing
WebView2, repaired runtime and blocked-cache recovery tests all exited
normally at 163, 729 and 712 ms. Accessible Home after recovery appeared
at 1,794 and 1,899 ms respectively.

## Installed release and shipping control

At 16:14 Eastern on December 16 the active beta received the build
from [local commit 1bd1bdca8abf6ebb450ec0e04308cd5f3a524553](https://github.com/tuckthomas/accessrelay-studio/commit/1bd1bdca8abf6ebb450ec0e04308cd5f3a524553).
This is q11, SHA-256
`A47798EDF08A2E1475002E651664031C8C7AD8F6366A0BC5DB9403A92219FDD4`
for `AccessRelayStudio.dll`. The source was built immediately before
committing. No remote push was made. Use `git show` with each full ID
in this report if the remote link is unavailable.

The original session accepted a normal close and exited with code zero.
The pilot builds remained separate. A rehearsal replaced the 55 changed
managed files and the whole editor directory on a copy, simulated a failed
validation and restored all 77 tracked files. All 38 changed third-party
and framework assemblies retained the same managed identities and gained
native ReadyToRun headers. No unreviewed asset change was allowed. The
actual update verified 77 hashes through both the desktop shortcut target
and the Run junction. All 56 changed originals were verified in the local
deployment backup. All 15 packs remained in place. The configured support
recipient was unchanged. No report was sent.

The previous executable can still be launched independently from
`%LOCALAPPDATA%\AccessRelayStudio\Rollbacks\20261216-3B2254F2\Run\AccessRelayStudio.exe`.
Close Studio normally before using the previous build with real data.
The retained program includes a copy of its original dependencies, packs
and media runtime. Its optional CUDA, training and neural voice runtimes
still point to the same local directories. Its separate deployment recovery
record is `artifacts/installed-backups/20261216-161400-qualification/verified.csv`.
These local files stay out of the repository.

The older beta.53 timing control is distinct from that rollback build.
We reconstructed the original distribution using the initial backup
from 11:35 and the identical support files. Before updating the live
directory we hashed all 875 files. All 72 archived product files and
803 supporting files matched their sources. The latter also matched
the then-installed copy. All eight [historical identities](2026-12-16-studio-optimization-builds.csv)
matched. Both releases still use the beta.53 version string. Identify
them using the [artifact manifest](2026-12-16-studio-qualification-builds.csv).

In the q11 fresh-profile stress repeat all 20 launches reached first frame,
all 120 browser helpers exited before their own host and no residual was
seen at five seconds. Thirteen hosts took over five seconds to finish.
Median and maximum close were 7,026 and 7,493 ms. Six launches on one
profile also had clean exits. One exceeded five seconds. Median and maximum
were 1,105 and 7,440 ms. Host shutdown remains a speed issue in this
immediate-close case. These runs overlapped some verification I/O. Keep
them separate from ordinary interactive and idle measurements.

The packaged q11 editor passed offline visits, the installed add-on,
keyboard focus, forced colors, reduced motion and 20 controller-viewer
returns. The count stayed at one document, one frame and 345 listeners.
[Resource readings](2026-12-16-studio-qualification-resources-q11-counters.csv)
took a median 2.14 ms and 2,696 allocated bytes. [Bridge traffic](2026-12-16-studio-qualification-resources-q11-traffic.csv)
had 15 periodic status messages plus two snapshots when meters were
enabled. With monitoring off it had just two snapshots in 15 seconds.

## Installed upgrade timing

We used the installed Run path and five independent legacy WebView2
profiles with two saved settings. Each upgrade was followed by an ordinary
reopen using that same profile. The [trace summary](2026-12-16-studio-qualification-installed-upgrade-startup.csv),
[attempts](2026-12-16-studio-qualification-installed-upgrade.csv) and
[stage timings](2026-12-16-studio-qualification-installed-detail.csv)
keep the in-app clock separate from launch to accessible Home.
These runs did not press a key. We waited for the migration marker before
requesting close. All 75 processes in these ten launches exited normally.

| Clock | Upgrade median (range) | Reopen median (range) |
| --- | ---: | ---: |
| Diagnostic report time to first frame | 1,380 ms (1,284–1,426) | 1,401 ms (1,276–1,451) |
| External launch to accessible Home | 1,724 ms (1,596–2,377) | 1,774 ms (1,566–1,862) |
| Background read and transfer | 2,121 ms (2,094–2,139) | No second read |

The within-pair median difference on the diagnostic timer was −11 ms.
All five imports transferred theme and switch navigation. The legacy
origin lookup still costs about two seconds. Users can interact before
it finishes. Existing choices win, and a cancelled transfer can retry at
next launch. The [original investigation](2026-12-16-studio-optimization-pilot.md#first-launch-and-preference-migration)
explains why the previous 3.68 s diagnostic was not comparable to a
later warm launch. The measured full and native populated probes in runs
11 and 12 had no keyboard action either.

The version resource contains the pre-commit base
`ad29d1830d622b00584c7197bd448c960c20ab9d`. Use the installed host hash
and the committed changes in `1bd1bdca8abf6ebb450ec0e04308cd5f3a524553`
to distinguish this binary from the earlier q7 build.

## Installed measurement procedure

The [three setup launches](2026-12-16-studio-qualification-setup-runs.csv)
reached accessible Home in 7,374 ms for beta.53, 1,928 ms for full Studio
and 982 ms for native Home. These passive launches warmed the profiles.
All 15 processes exited. No setup launch counts as a keyboard trial.

There were [16 keyboard calibrations](2026-12-16-studio-qualification-keyboard-pilots.csv).
Eleven verified a move. Three lost foreground before input and two
rejected input. All 58 processes exited. A probe that recorded the input
guard identified a transient loss of foreground on native Home. Four
successive native probes passed after adding a stability check. All
calibrations are excluded from scored blocks.

The [keyboard observer](https://github.com/tuckthomas/accessrelay-studio/commit/1ac76a070d4520da586dec59a6788d8c6f22b3b1)
had SHA-256 `89D8E81E7907FEA1CF8072FA514BFA1C26D2EF6B46B02F12E900CADB16C2E3F0`
for `DesktopBenchmarks.dll`. Windows foreground activation was requested once
for each unique verification window with the expected path and title.
Before pressing Tab the observer required 150 ms of stable foreground,
including time while Home was loading. The wait is part of readiness.
The full editor must visibly advance from Workspace to Controller. Native
Home must advance from Open Studio to Stop All. A native Home timing
excludes the first cost of opening the editor.

Each block uses three full process launches, one per build. Six blocks
rotate through all permutations, using the same fixture and a five-second
recheck after each host exit. Each row retains the original UTC time and
run ID. Attempt files distinguish the batch, logical block and whether
the trial was selected. A missed activation before the key requires
restarting the entire block in a fresh batch. All product failures require
review. The [audit](../../tools/desktop/Benchmarks/Export-StudioMatrix.ps1)
also rejected a duplicate, a truncated pair of blocks, a skipped run
and mismatched activation settings in deliberately invalid inputs.

The control directory is the verified beta.53 reconstruction. The
candidate path is the installed Run junction. The optional native window
uses the same binary. All scored launches use isolated data directories
and the ordinary production host, without diagnostic tracing or remote
debugging. The Windows session already had running apps and cached files.
No result here is a post-restart cold measurement.

### Reproducing the installed runs

From the repository root, use a known original beta.53 distribution for
`$shippingExe` and a prepared `all15`, `one` and `empty` fixture under
`artifacts/benchmarks/fixtures`. Use separate copies of the same profiles.
The [tool guide](../../tools/desktop/Benchmarks/README.md#matched-studio-releases-and-profiles)
covers preparation, the attended foreground check and safe resumption.

```powershell
$tools = './tools/desktop/Benchmarks'
dotnet build $tools -c Release
$candidateExe = '../AccessRelayStudio/Run/AccessRelayStudio.exe'
$series = @{Control=$shippingExe; Candidate=$candidateExe; IncludeNative=$true}
& "$tools/Measure-StudioMatrix.ps1" @series -Scenario setup -Profile all15 -Blocks 1 -Batch preflight
& "$tools/Measure-StudioMatrix.ps1" @series -Scenario warm -WaitForForeground -Profile all15 -Blocks 30 -Batch populated
& "$tools/Measure-StudioMatrix.ps1" @series -Scenario warm -WaitForForeground -Profile empty -Blocks 6 -Batch empty
& "$tools/Measure-StudioMatrix.ps1" @series -Scenario warm -WaitForForeground -Profile one -Blocks 6 -Batch current
$raw = 'artifacts/benchmarks/runs'
& "$tools/Export-StudioMatrix.ps1" -Directory "$raw/populated" -Prefix 'artifacts/benchmarks/populated' -Blocks 30
```

Stop at the first failure. In the populated series the first eight
blocks ran in `qualWarm16`, followed by four in `qualWarmB16`. The first
observer session expired while the next window was waiting for activation.
The next interruption came at the boundary between two activation batches.
Both attempts closed with zero keys. The observer then used shorter
activation batches with uninterrupted handoff. For the local evidence
the remaining blocks started in `qualWarmC16`. Use all three directories
together when auditing the original files. The CSVs contain the measured
times and checks without window titles, profile contents or process IDs.

## Keyboard readiness on the installed release

All 30 complete populated blocks passed the keyboard and close checks.
The [92 attempts](2026-12-16-studio-qualification-warm-attempts.csv)
include the two activation interruptions. Each affected a different build
once. The original and full Studio had one such interruption in 31 attempts
each. Native Home had none in 30. No observed launch failed after a key was
sent. The [90 scored runs](2026-12-16-studio-qualification-warm-runs.csv)
account for [450 clean exits](2026-12-16-studio-qualification-warm-exit.csv).
Including both interruptions brings that total to 464. None of these
attempts had a nonzero exit, ambiguous ownership or a surviving helper
five seconds after its host exited.

| Profile | Build | Runs | Visible ms | Content ms | Interactive ms | Interaction range ms | Last exit ms | Exit range ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 15 versions | Original beta.53 | 30 | 831 / 973 | 6,188 / 6,451 | 6,359 / 6,576 | 6,187–6,585 | 8,610 / 8,718 | 8,526–8,966 |
| 15 versions | Installed full Studio | 30 | 769 / 850 | 1,841 / 2,079 | 1,978 / 2,227 | 1,855–2,253 | 1,171 / 1,302 | 770–1,582 |
| 15 versions | Native Home | 30 | 763 / 889 | 991 / 1,178 | 1,262 / 1,449 | 1,182–1,456 | 203 / 226 | 177–278 |
| No packs | Original beta.53 | 6 | 844 / 1,021 | 4,480 / 4,578 | 4,654 / 4,715 | 4,543–4,715 | 8,626 / 8,679 | 8,573–8,679 |
| No packs | Installed full Studio | 6 | 776 / 843 | 1,755 / 1,791 | 1,880 / 1,937 | 1,846–1,937 | 1,198 / 1,295 | 842–1,295 |
| No packs | Native Home | 6 | 785 / 893 | 1,048 / 1,156 | 1,309 / 1,392 | 1,205–1,392 | 194 / 209 | 179–209 |
| 2.1.16 only | Original beta.53 | 6 | 828 / 1,068 | 4,684 / 4,896 | 4,829 / 5,024 | 4,718–5,024 | 8,576 / 8,623 | 8,560–8,623 |
| 2.1.16 only | Installed full Studio | 6 | 781 / 861 | 1,771 / 1,872 | 1,902 / 2,020 | 1,841–2,020 | 1,044 / 1,818 | 743–1,818 |
| 2.1.16 only | Native Home | 6 | 774 / 885 | 974 / 1,089 | 1,277 / 1,349 | 1,173–1,349 | 193 / 290 | 181–290 |

Each timing cell gives **median / p95**. The [distribution file](2026-12-16-studio-qualification-warm-summary.csv)
retains all ranges. The full editor saved a median 4,366 ms to interaction
per matched block (69.14%, 95% interval 4,334–4,439 ms). Native Home saved
another 713 ms over full Studio (36.92%, 647–788 ms). These
[paired estimates](2026-12-16-studio-qualification-warm-pairs.csv)
use 5,000 resamples of complete blocks with seed 53. The median foreground
wait was below 1 ms on both full editors and 185 ms on native Home.
All time spent waiting is included. The p95 and observed launch failure
rate both pass the comparison against the original on this PC. Thirty
trials per build provide limited evidence about rare events.

Neither path meets the 400 ms warm target. For exit the full editor saved
7,453 ms per pair against beta.53 (86.44%, 7,423–7,474 ms). Only native
Home met the median shutdown target, with 29 of 30 under 250 ms. No
full-editor trial met it. The installed host was still alive a median
639 ms after the measured browser exit. Close was slower than the earlier
optimized release with its 536 ms median, which did not wait for profile
release. That comparison is across sessions. It motivated a separate
investigation into shutdown notification time.

### Effect of pack count

The installed full editor took 1,880 ms with no packs, 1,902 ms with
2.1.16 only and 1,978 ms with all 15 versions. The corresponding original
medians were 4,654, 4,829 and 6,359 ms. The difference between the
populated and empty medians fell from 1,705 ms to 98 ms. These are
separate profile series. Only builds within a profile were paired.
Against beta.53 the installed full editor saved a median 2,749 ms with
[no packs](2026-12-16-studio-qualification-empty-pairs.csv) (58.96%,
2,677–2,806 ms) and 2,910 ms with [one pack](2026-12-16-studio-qualification-one-pairs.csv)
(60.35%, 2,809–3,059 ms). For six trials the p95 is the maximum.

The [attempt totals](2026-12-16-studio-qualification-warm-outcomes.csv)
include the [18 empty](2026-12-16-studio-qualification-empty-attempts.csv)
and [19 one-pack](2026-12-16-studio-qualification-one-attempts.csv)
attempts. Across all profiles there were 126 scored launches and 630
clean exits. Original beta.53 failed to launch once in 44 attempts,
including one failure in seven attempts with one pack. Installed full
Studio had zero application failures in 43 attempts and native Home
zero in 42. The two additional activation interruptions are counted
separately above. The samples cannot establish an underlying crash rate.

### One-pack failure on the original distribution

[The first one-pack attempt](2026-12-16-studio-qualification-one-failed.csv)
failed during startup, before Home and before keyboard input. Windows
Application Error 1000 at 16:49:11 Eastern identified the path and process
of the original beta.53 control. The WinUI module was Microsoft.UI.Xaml.dll
3.1.8.0, exception `0xc000027b` at offset `0x3a7515`. Local CDB inspection
found stowed HRESULT `0x8000FFFF`. These four fields match the earlier q7
failure. The old binary predates [queued startup](#early-close-and-simultaneous-launch).
The minidump did not contain the full stowed frame array. Matching
exceptions alone do not establish an identical root cause.

The external observer recorded Windows Error Reporting and lost its host
while sampling. One process was unreadable and one attribution ambiguous.
This attempt had neither a measured close nor a five-second recheck.
The exported residual count is blank. We stopped the series, checked
the local dump, confirmed the host had exited and began a new batch at
block one. This remains a product failure in the original build's count.
No dump, process ID or private path accompanies the report.

The observer now retains exit codes after an early exit, leaves close
times empty and checks for survivors after five seconds. A separate
synthetic process returned exit code 23 before showing a window. The
observer captured 23, counted one nonzero exit, checked at five seconds
and awarded no close time. An unreviewed or misidentified crash also
stopped the export. A reviewed ID can be included in the attempt count
alongside a complete replacement block. It cannot become a success.

## Rehearsing a rejected release

A [four-step activation rehearsal](2026-12-16-studio-qualification-beta-activation.csv)
used the actual [beta activation script](../../scripts/Publish-Beta.ps1) and
a throwaway Run junction. We selected the previous release, selected q10
with its shared-window delay, restored the previous release, then selected
q11. All seven identities matched at every step, including the editor and
MCP component. The three old junctions still resolved to their previous
targets. The live desktop shortcut did not change during this test.

The regression came from waiting for an environment's browser exit
after closing only one of two clients. The [shared-window retest](#early-close-and-simultaneous-launch)
shows the result of tracking each editor. No release with known data
loss, unrequested output, inaccessible Stop All, failed reconnection or
a persistent process leak was promoted. Any one of these still requires
holding the build or restoring the retained version and retesting the
reported scenario.

## When the last browser exits

[Commit `50587ff5edb5b72a9ea561b088b089cb3c75a672`](https://github.com/tuckthomas/accessrelay-studio/commit/50587ff5edb5b72a9ea561b088b089cb3c75a672)
added observation of the process group for a normal exit. The q12
Release assembly SHA-256 was `F7798C057375BDA3638B9C0532668932944EBA95ABA31DF3B3EF8BD27F3C3104`.
The Release build, 34 engine checks, layout, assembly boundaries and
77 deployment identities passed. Of the 841 files compared with q11,
16 managed outputs changed. No file moved in the installed directory.

[The q12 stress tests](2026-12-16-studio-qualification-q12-exits.csv)
counted 30 hosts and 170 helpers, all with successful exits and no
residuals. The first of two editors closed in 220 and 235 ms and the
other stayed responsive. In 18 of 20 launches on new profiles the last
helper still took over five seconds. The direct wait alone did not fix
this. The independent observer includes Crashpad, which the environment's
[process list](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2environment#getprocessinfos)
omits. A process snapshot is never used to move or clear the profile.

### Immediate close on a new profile

Two separate noninvasive [CDB samples](https://learn.microsoft.com/en-us/windows-hardware/drivers/debugger/cdb-command-line-options)
caught q11's browser still running at 1.65 seconds. It exited normally at
6,723 and 6,738 ms. A repeat found browser exits at 484, 470 and 6,659 ms.
In the slow case the renderer was gone. The browser's main thread was in
`ZwDelayExecution` via `SleepEx` in `msedge.dll`. Matching public symbols
were unavailable for that DLL. The stack does not identify the component
that requested the wait. Debugger runs are diagnostic only. No private
traces, addresses, process IDs or memory contents accompany these results.

For [60 fresh profiles on q10 through q12](2026-12-16-studio-qualification-fresh-requests.csv),
34/34 requests within 525 ms of the first frame took over five seconds
to release the browser. At 525–799 ms, 11/24 did. Both later requests
finished sooner. We then varied only the minimum time before requesting
close on independent q12 profiles, interleaving four trials per condition.
The clock for the following table starts at the close request.

| Requested age after first frame (ms) | Actual age (ms) | Last helper over 5 s | Host exit range (ms) |
| ---: | ---: | ---: | ---: |
| Earliest | 416–559 | 3/4 | 670–7,289 |
| 800 | 816–819 | 2/4 | 713–7,283 |
| 1,200 | 1,210–1,221 | 0/4 | 668–1,083 |
| 1,600 | 1,607–1,619 | 0/4 | 696–1,111 |

[All 16 hosts](2026-12-16-studio-qualification-frame-age.csv) and 96
browser processes exited with code zero. No survivor was seen five
seconds after host exit. The [first-frame test](../../tools/desktop/Benchmarks/README.md#first-frame-and-shared-profile-shutdown)
uses a fresh offline verification directory for every launch. A short
wait is a candidate for a very early first-run close only. These data
cannot establish a durable threshold across machines or runtime versions.

### Installed versus direct wait

Ten pairs alternated q11 and q12 on a populated, reused profile, with
passive content detection and no trace or keyboard input. The median
close was 1,116 ms for q11 (p95 1,243) and 1,111 ms for q12 (p95 1,210).
The median paired saving was 2 ms with a 95% interval of −189 to +372 ms.
This is inconclusive. Median content times were 1,768 and 1,741 ms.
All 20 complete attempts and all 140 processes exited normally.

[Attempts](2026-12-16-studio-qualification-exit-runs.csv) ·
[Distribution](2026-12-16-studio-qualification-exit-summary.csv) ·
[Paired comparisons](2026-12-16-studio-qualification-exit-pairs.csv) ·
[Exit audit](2026-12-16-studio-qualification-exit-exit.csv)

We also tried four noninvasive samples of the host just after browser
exit. The debugger took longer to connect than the lifetime remaining.
All four attempts yielded no stack and are excluded from timing estimates.
An opt-in trace inside Studio can distinguish waiting on process signals
from waiting for the UI thread to resume.

### Separating worker and UI timing

The [release-mode diagnostic builds](2026-12-16-studio-qualification-dispatch.csv)
used the same offline setup, before publishing with ReadyToRun. We recorded
the worker's completion of all process waits and the UI's resumption on
the same monotonic clock. The external process exit check remained in
place. All 34 hosts and 204 helpers exited normally.

| Setup | New profiles | Repeat visits | Measured result |
| --- | ---: | ---: | --- |
| q13lite, 1.2 s from first frame, SDK event plus process waits | 7 | 5 | One of the six simultaneous fresh launches still took 7,553 ms. The other six new profiles closed in 1,262–1,907 ms. |
| q13b, 1.6 s from first frame, process waits alone when available | 11 | 8 | All 11 fresh launches closed within 1,996 ms. Reopens took 662–810 ms. |
| q13c, deliberately unavailable process list | 1 | 2 | The actual SDK event completed all three closes. No direct exit signal was recorded. |

None of the reopens used the first-frame delay. With the SDK event
subscribed, three of the first five reopens spent 368–381 ms between
worker completion and UI resumption. With the subscription reserved for
fallback, the gap was 1–10 ms over eight reopens. The comparison on
reused profiles isolates the subscription, since neither used the guard.
We cannot assign a specific internal SDK function from those timings.

In the CSV, all times are milliseconds. `Age` measures first frame to
accepted close. `Grace` is the time charged to the new-profile wait.
`Ctl`, `Signal` and `UI` run from acceptance to controller release,
worker notification and completion of the desktop close handler.
`Dispatch` is the interval between the worker signal and the end of
the UI wait. `Helper` and `Host` use the external close request.
`Slow` flags a host that took over five seconds. The process snapshot
can finish slightly before the independently observed last helper.

The new [benchmark checks](https://github.com/tuckthomas/accessrelay-studio/commit/7530639c37099f638244313ebcdcc163b16fb3b3)
use `7530639c37099f638244313ebcdcc163b16fb3b3` and
`DesktopBenchmarks.dll` SHA-256
`C088BBC2859DE3BDB7A5F7BD7D1303AB8F1B6029FBCC6FACC0C3EAFA224CECFF`.
This observer also preserves early exits and records the foreground state
of the tested window in each idle sample. It does not identify other apps
in the exported foreground column. The 23 benchmark scripts parsed.
Three invalid age schedules, including a lone zero without single-window
mode, were rejected before launching Studio.

## Published shutdown change

The Release built from [`a915c37694bb42cb5ac4692f1b34b29fcba02aa5`](https://github.com/tuckthomas/accessrelay-studio/commit/a915c37694bb42cb5ac4692f1b34b29fcba02aa5)
identifies that commit in its version resource. The host DLL SHA-256 is
`66D4C83F70E6CFE120FD909DC5A7B00588DBF704F62DD44072927174D4D0574B`.
All 34 engine checks, Release layout, four assembly boundary checks
and 77-file deployment preflight passed. The build emitted no warning.
The other 825 files in the 841-file publication matched q11 byte for byte.

[33 published hosts and 188 helpers](2026-12-16-studio-qualification-q13-exits.csv)
exited with code zero. No helpers survived the five-second recheck.
A zero helper time on the first client of a shared pair means the
remaining client owned every browser process.

| Condition | Hosts | Result in ms |
| --- | ---: | --- |
| Simultaneous fresh profiles, immediate close | 20 | Median 1,905, p95 2,074, range 648–7,978. One close over 5 s. |
| First use then five reopens | 6 | First 1,774. Reopens 660–705, median 670. No repeat wait. |
| Two windows on one profile, twice | 4 | First 257 and 238. Last 742 and 701. Seven helpers per pair. |
| SDK fallback test | 3 | First 2,105. Reopens 1,036 and 1,048. All three used the event. |

The fresh-profile guard ran on 19 of 20 immediate closes. The remaining
window had already been open for 1,647 ms since the first frame. The
outlying trial was pair 4, first client. Its last helper exited at
7,800 ms. The UI resumed 9 ms after the direct signal. The same test
on q12 had 18 slow exits in 20. The result is an improvement in this
specific race, with a remaining worst case on first use. It does not
justify a general shutdown claim.

To reproduce, run the [four profile checks and fallback](../../tools/desktop/Benchmarks/README.md#first-frame-and-shared-profile-shutdown)
with the published executable. The age series belongs to q12, before
the application applied a first-use guard. Never subtract the app's own
wait from a shutdown duration.

### Cancelling startup in the published build

All six [double close requests](2026-12-16-studio-qualification-q13-recovery-events.csv)
were accepted once apiece. The first three at window visibility closed
in 152–241 ms. The three after a browser appeared closed in 570–637 ms.
They alternated. None reached a first frame or applied the first-use guard.
The last completed trace step before acceptance was `desktop.xaml` at
window visibility and `webview.environment` on the other three launches.

[Recovery and cancellation attempts](2026-12-16-studio-qualification-q13-recovery.csv)
and [startup phases](2026-12-16-studio-qualification-q13-recovery-stages.csv)
also cover a missing runtime, its restoration and a blocked cache.
All nine attempts, 36 total processes, exited cleanly. The blocked folder
and malformed files were confined to the verification fixture. Commands
are under [failure and cancellation](../../tools/desktop/Benchmarks/README.md#failure-and-cancellation-checks).

### Testing a possible shader cache delay

In [112 fresh verification profiles](2026-12-16-studio-qualification-cache-write.csv),
all 52 slow exits left a Dawn Graphite cache write-ahead log over
1,000,000 bytes. All 60 faster exits left smaller logs. We examined
only file sizes and times in the disposable directories. The `Writes`
field is the final size in bytes. `Created` measures age of Local State
at controller close. The other file columns are timestamps relative to
that close in milliseconds. `Late` is the creation of the bookmark
ordering file. A negative time means the write preceded close.

[Six more simultaneous pairs](2026-12-16-studio-qualification-cache-experiment.csv)
on q12 alternated which slot received Chromium's
[`--disable-gpu-shader-disk-cache`](https://chromium.googlesource.com/chromium/src.git/%2B/refs/heads/main/gpu/config/gpu_switches.cc)
through the test process environment. For reproduction use the same
concurrency script with six pairs and separate new roots. Add that
single argument to `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` in the launched
child only when pair number plus slot number is even. The six test logs
were empty. Five of six hosts in **each** condition still took over five
seconds. The first five pairs were slow and both members of the sixth
were fast. All 12 hosts and 72 helpers exited normally.

This rules out those disk writes as a necessary cause of the stall.
A long shutdown could instead allow time for the cache to fill. There is
no reason to delete caches or change GPU settings. The test flag stays
out of the app and machine configuration, consistent with
[Microsoft's guidance](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/webview-features-flags).

### Packaged editor and active close

The restricted editor bridge passed profile migration, input and script
checks, synthetic capture and layout invalidation. The detached viewer
stayed on its restricted bridge through theme changes, capture,
reattachment, Stop All and close. Two [active-session tests](../../tools/desktop/Verify-SessionShutdown.ps1)
kept edits, a detached capture, silent playback and diagnostic recording
through two rejected closes each. On the accepted third close both windows
exited within 995 and 975 ms including prompt and driver time. The two
recordings contained 27 and 24 complete images. The second launch
retained the saved script, excluded the discarded edit and had no output.

The first workspace check stopped before sampling because the launcher
omitted `ACCESSRELAY_BENCHMARK_TRACE`. A fresh profile with a unique
trace file passed focus, forced colors, reduced motion, the installed
game and [20 viewer returns](2026-12-16-studio-qualification-resources-q13-returns.csv).
Each checkpoint showed one frame, one document, 345 listeners and 424
nodes. JavaScript heap readings were 5.94 MB before and 6.41 MB after.
This short check cannot establish absence of long-term growth.

With monitoring visible, [15 one-second readings](2026-12-16-studio-qualification-resources-q13-counters.csv)
had a median sampler cost of 1.95 ms, p95 15.05 ms and median allocation
of 2,696 bytes. In [two 15 s windows](2026-12-16-studio-qualification-resources-q13-traffic.csv)
all 17 enabled and 2 disabled messages matched their client renders.
Offscreen counters paused and resumed without changing the preference.
These instrumented checks are separate from the uninstrumented idle trials.

One offline workspace visit took 126 ms from the navigation action to
the Live Gameplay **Detach** control being visible. It used the installed
2.1.16 fixture on a one-pack profile with account access off. There was
no console connection in that timing.

### Upgrade, rollback and reinstall

The [four q13 visits](2026-12-16-studio-qualification-rollback-q13.csv) used
the retained installation, candidate, retained installation and candidate
in that order. Each verified 638 files including the 2.1.16 pack,
controller profile, calibration and 598 recorded frames. Synthetic
account checks and sign-out stayed in memory. Both host and browser
exited normally on every visit. A separate failed deployment rehearsal
restored all 77 original hashes in a temporary copy of q11.

## Current installation and comparison

At 17:25:57 Eastern, after closing q11 and confirming its close trace,
we installed q13 [from this commit](https://github.com/tuckthomas/accessrelay-studio/commit/a915c37694bb42cb5ac4692f1b34b29fcba02aa5)
into the active beta. The desktop shortcut and Run junction resolve to
the same executable. We verified 77 hashes in both locations, all 16
changed originals in `artifacts/installed-backups/20261216-172557-observedexit`,
and 15 installed packs. The support recipient was unchanged. The
[published and installed identities](2026-12-16-studio-qualification-publish-identities.csv)
match on all 22 launch assets. The previous independent release remains
available at the [rollback location](#installed-release-and-shipping-control).

Before substituting q13, we ran ten more passive pairs on the same
returning, 15-pack fixture, alternating launch order as for q12. The
[q11 and q13 attempts](2026-12-16-studio-qualification-released-runs.csv)
covered 20 hosts and 120 helpers. The [exit check](2026-12-16-studio-qualification-released-exit.csv)
confirmed 140 successful exits with no survivors. For reproduction use
`Measure-StudioMatrix.ps1` with `-Scenario content -Blocks 10 -Profile all15`,
labels q11 and q13 and without `-IncludeNative`. Omit trace and keyboard
settings. Run Summarize, Verify-Cycles and Compare with block size two.

| Measurement | q11 median / p95 ms | q13 median / p95 ms | Paired saving, ms and 95% interval |
| --- | ---: | ---: | ---: |
| Accessible Home | 1,785 / 1,994 | 1,722 / 2,027 | 25 (−86 to +163) |
| Last process exit | 1,081 / 1,262 | 731 / 816 | 308 (54 to 412) |

The [paired estimate](2026-12-16-studio-qualification-released-pairs.csv)
shows 28.54% median shutdown savings. The [distribution](2026-12-16-studio-qualification-released-summary.csv)
shows a slightly higher content p95 on q13. There is no reliable content
speed improvement here. Neither release meets the 250 ms shutdown target.
These passive runs are separate from the keyboard trials.

### Actual account access across versions

We opened Player Home through `--native-home` in the real profile and
selected **Refresh consoles** each time. The existing signed-in account
returned a selectable, already awake console [on all four visits](2026-12-16-studio-qualification-live-discovery.csv).
This covered q11 before installation, installed q13, the independent
rollback copy and installed q13 again. No sign-in prompt, sign-out,
channel change or controller activation was necessary. We used the
normal desktop UI and retained no screenshots, names or credentials in
the report. The production shortcut still opens full Studio by default.

| Active copy | Launch to native ready (ms) | Refresh to list (ms) | Time awaiting manual action (ms) | Launch to list including manual action (ms) |
| --- | ---: | ---: | ---: | ---: |
| q11 | 979 | 2,349 | 21,839 | 25,167 |
| q13 | 1,111 | 2,055 | 10,017 | 13,183 |
| Retained executable | Uninstrumented | Visually verified | Unmeasured | Unmeasured |
| q13 after rollback | 863 | 1,955 | 9,303 | 12,122 |

The external stopwatch starts at process launch and shares the host's
monotonic clock. List timing ends at `xbox.listReady` before UI rendering.
The visible selection was checked separately. No connection was requested
in these discovery checks. The operator waits make the final column
unsuitable as a speed estimate.

### Current upgrade timing

Five independent copies of the original preference fixture went through
upgrade and reopen on **installed q13**. The same timer used by the
diagnostic report recorded the following [first frames](2026-12-16-studio-qualification-q13-upgrade-startup.csv).
All times are milliseconds. No key was pressed during these passive tests.

| Measure | First upgraded open, median (range) | Reopen, median (range) |
| --- | ---: | ---: |
| In-app first frame | 1,394 (1,247–1,474) | 1,323 (1,222–1,540) |
| External launch to populated content | 1,768 (1,516–1,793) | 1,639 (1,538–1,890) |
| Background preference import | 2,104 (2,101–2,119) | Skipped on all five |

The median **within-pair** first-frame difference was −76 ms. Subtracting
the two column medians gives a different value because the middle
observations came from different pairs. Every upgrade copied both
settings once. The initial two-second import is still observable in the
trace, outside the critical path to the first frame. This verifies the
fix for the 3.68 s report on the tested profiles. It does not guarantee a
particular startup time on other machines.

All [12 visits](2026-12-16-studio-qualification-q13-upgrade.csv) exited
cleanly with no residuals. The first ten accounted for 75 process exits.
The last two exercised the populated full and native views separately.
[Stage detail](2026-12-16-studio-qualification-q13-detail.csv) includes
profile conversion and browser initialization. The profile conversion
timer is distinct from the background WebView2 preference import.

## Installed Xbox before the paired runs

At 17:30 Eastern, PC Gaming in Xbox Insider Hub showed **Insiders Build ·
This PC**. At 17:34 **System → About** in the Xbox app reported
**External Delta**, `main-1.0.2612.1520`. The earlier pilot had
`main-1.0.2612.1413`. Windows reported `Microsoft.GamingApp 2701.1001.45.0`
both times. Treat those two app revisions separately. The normal
experience remained on and Xbox Mode off. At 17:35 Store → Updates &
downloads listed Xbox under Recent updates with **Open** and no
visible pending download. No new update check or group change was requested.
The queue and group need a fresh check before any subsequent change.

At 17:36 the system still used build 26300.9974, 34,260,746,240 bytes
of physical memory, Ryzen 7 3800X (16 logical CPUs), Ryzen High
Performance, RTX 2070 with driver 32.0.16.1088, 2560 × 1440 at
164 Hz, 2.5 Gbps wired Ethernet and Gaming Services 39.120.8001.0.
Game Bar, RTSS and system protection stayed enabled. Only processes
attributed to each application enter its totals.

The [passive tray check](2026-12-16-studio-qualification-tray-runs.csv)
found populated Home at 4,255 ms and no keyboard input. The window
disappeared 30 ms after ordinary close. The 30 s timeout recorded
11 processes still resident, including the main host. No full exit
time is available. This observation counts as a failed full close.
The ordinary app menu had no Quit control, and Windows did not expose
a targetable notification area through the desktop interface.

The Xbox app was previously closed to its tray. A direct attempt to open
it through Windows accessibility failed with “accessibility window-opened
handler did not become ready.” We used the benchmark's registered package
launch for setup. We changed only **On close, minimize the app to the system
tray**, initially on. Launch at computer startup was off. The setup visit
included the About and preference checks and is excluded from idle scores.

The [unscored setup visit](2026-12-16-studio-qualification-setting-runs.csv)
resumed the existing host. With minimize-to-tray off, the window closed
in 20 ms, and the previously resident host exited in 2,358 ms.
Only the pre-existing XboxPcAppFT helper stayed up. The 67 ms figure
in the new-process column excludes the already-running host and cannot
be used as the time to exit that host. The subsequent paired series
required both main hosts to be absent before each launch.

## Run manifest and independent checks

The [launch manifest](2026-12-16-studio-qualification-manifest.csv)
indexes 729 distinct observer attempts from 32 source tables. It links
202 attempts to additional views. Look up `SourceTable` and its one-based
`DataRow`, excluding the header, for the public measurement. A nonempty
`Projection` means the same attempt appears in another table. Count it
once. A blank `Selected` indicates a series without the three-build matrix
selection field. That includes setup, diagnostics, unpaired failures and
other series with their own eligibility criteria. The first pilot did
not supply every field used later. The missing Xbox observer result with
no saved attempt is documented in the [pilot](2026-12-16-studio-xbox-pilot.md).
Playback sessions, controller schedules and direct live discovery use
the separate trial IDs and tables in their sections above. The Host
column in the discovery table is the application's SHA-256 digest.
In the dispatch and published close tables Host is elapsed time in
milliseconds. The original event logs and process identifiers remain
local. The reports contain no recording files or screenshots.

[The report tools](https://github.com/tuckthomas/accessrelay-studio/commit/bb962261ffa961ba2d62e528f39c96958754fc86)
read the sanitized files without needing the original profile, an Xbox
account or another app launch. The [reproduction commands](../../tools/desktop/Benchmarks/README.md#launch-manifest)
rebuild the index. Seven invalid inputs tested missing, conflicting,
foreign and duplicate rows, invalid UTC, duplicate table names and an
aggregate with no underlying attempts. All seven were rejected.

[Verify-Idle.ps1](../../tools/desktop/Benchmarks/Verify-Idle.ps1)
independently recomputed CPU and memory for all 20 earlier complete
idle visits across the three pilots. The 2,400 intervals agreed with
the published values. The failed browser run has no complete series
and stays excluded. Time zero supplies the baseline only. The strict
foreground option rejected the setup visit above, which recorded 111
foreground observations out of 120. Eleven altered inputs covering
duplicates, sample count, baseline, nonmonotonic time or CPU, invalid
memory, CPU mismatch and foreground disagreement were also rejected.
These changes affect reporting only. The installed build and measurement
binary remained the same.

## Paired launches with installed Xbox

From 17:36 to 17:48 Eastern we alternated **30 fresh Xbox hosts** on
Insiders and **30 launches of full Studio q13** on warm caches.
Xbox ran first in odd blocks. Xbox used the returning account, with
the pre-existing XboxPcAppFT process still running. Studio used the
installed executable through Run and the populated 15-pack fixture.
The fixture isolates user data and skips automatic Marketplace refresh.
No process from the previous Studio launch could still be present.
The browser wait and five-second exit recheck were included every time.
There was no Windows restart between runs.

| Milestone | Xbox median (p95) | Studio median (p95) | Median paired saving for Studio (95% interval) |
| --- | ---: | ---: | ---: |
| First window, ms | 721 (944) | 788 (972) | −83 (−137 to −37) |
| Populated Home, ms | 3,303 (4,073) | 1,807 (2,114) | 1,443 (1,331 to 1,584) |
| Verified keyboard focus, ms | 4,203 (4,970) | 1,966 (2,273) | 2,183 (2,054 to 2,325) |
| Peak private working set at launch, MB | 377.35 (389.81) | 133.33 (136.32) | 244.05 (242.55 to 246.61) |
| Close to window gone, ms | 33 (46) | 694 (844) | −661 (−717 to −640) |
| Close to last newly launched process gone, ms | 2,528 (2,644) | 879 (1,057) | 1,622 (1,556 to 1,691) |

Xbox exposed a window earlier and hid it earlier. Studio presented
populated Home 44.62% sooner and reached verified keyboard focus
52.48% sooner at the median of the paired changes. The times to focus
ranged from 3,637 to 4,974 ms for Xbox and 1,807 to 2,392 ms for Studio.
The [summary](2026-12-16-studio-qualification-direct-summary.csv)
has the minima, maxima, sample sizes and nearest-rank p95 for every
metric. [Paired intervals](2026-12-16-studio-qualification-direct-pairs.csv)
use 5,000 draws of whole blocks. A positive saving favors Studio.
Differences between column medians need not equal median paired savings.

The [60 launch records](2026-12-16-studio-qualification-direct-runs.csv)
show that Xbox required a second Tab every time. The observer waited
at least 350 ms and checked that Home still held focus before issuing
it. Median first-key to target focus was 388 ms for Xbox and 55 ms for
Studio. The full wait is included. As a check independent of Xbox's
Tab behavior, **Studio's keyboard time was shorter than Xbox's
populated-content time in all 30 pairs**, by at least 529 ms. Xbox's
test uses the visible Library control with keyboard focus. Studio
additionally validates the Controller focus outline. Neither endpoint
measures Remote Play startup.

There were no failed launches, exclusions, ownership ambiguities or
nonzero exits. All 210 Studio processes exited and all 30 rechecks
found zero survivors. None met 250 ms. All 329 newly launched Xbox
processes exited. Xbox's host alone exited in 2,409 ms median
(2,507 ms p95). The previously running helper was present after every
recheck, so the Xbox package has **no full-exit score**. All eight
WebView2 dump inventories matched before and after this series. The
old beta.53 failure on the separate one-pack fixture remained the only
matching Windows application error since 16:14.

For reproduction use the [matched Insiders commands](../../tools/desktop/Benchmarks/README.md#matched-installed-xbox-insiders-and-studio)
with package 2701.1001.45.0, the validated original and installed
executables, `-Scenario warm -Blocks 30 -Batch qualDirect16` and the
observer SHA-256 `C088BBC2859DE3BDB7A5F7BD7D1303AB8F1B6029FBCC6FACC0C3EAFA224CECFF`.
As with the three-build Studio comparisons, the same operator requested
foreground once for each newly identified window. Timings retain that
cost and all foreground checks.

### Where the prior CPU time went

[Per-process time for the earlier optimized build](2026-12-16-studio-qualification-historical-cpu.csv)
can be reconciled for all ten matched idle runs, 107–116. The median
share of application CPU time spent in WebView2 was **50.87%** on full
Studio. The host used a median 0.1148% of total machine capacity and
the browser group 0.1180%. Native Home used 0.0090%, entirely in the
host. Component medians need not add up to the median total. This
breakdown predates the lower-cost performance counters. It does not
attribute all host work to a UI framework.

To reproduce, select the `idle-qualification` rows numbered 107–116 from
the [optimization attempts](2026-12-16-studio-optimization-measurements.csv)
and pass that CSV and the original `perf16` directory to
[Get-IdleAttribution.ps1](../../tools/desktop/Benchmarks/Get-IdleAttribution.ps1).
The first exploratory row in that larger file lacks per-process idle
time and is ineligible. The script rejected the unfiltered series.
It also rejected an altered CPU result, duplicate row, duplicate
file, wrong build and missing source. It includes exited children and
checks that the sum of all individual CPU time changes equals the
simultaneous total. It exports no process identifiers.

### Shutdown by process

The [observed exit sequence](2026-12-16-studio-qualification-shutdown-phases.csv)
uses the full editor's 30 selected `warm` q11 runs and 30 `direct` q13
runs. For each run identify the root by its browser ID, then take the
maximum observed exit time of all non-host processes. All such
processes were WebView2 helpers in these 60 records. The external
observer's host-exit time includes final managed and window teardown.
The internal UI resumption event in the shutdown experiment is earlier.

| Median, ms | q11 warm | q13 direct |
| --- | ---: | ---: |
| Close to browser root exit | 537 | 584 |
| Close to last WebView2 exit | 591 | 665 |
| Close to window gone | 1,033 | 694 |
| Close to host exit | 1,171 | 879 |
| Last WebView2 exit to host exit | 572 | 212 |
| Window gone to host exit | 140 | 177 |

These two series had different comparators and were run at different
times. Use the ten alternating q11/q13 pairs for the controlled effect
of the change. In the direct series, even the quickest last browser
exit took 592 ms. Removing all work after that point would still miss
the 250 ms end-to-end shutdown target.


## Five matched idle blocks

From 17:48 to 18:52 Eastern, each block included one launch each of
original Studio, installed q13, native Home on q13 and Xbox Insiders
1520. Xbox came first in blocks 1, 3 and 5 and last in 2 and 4.
The three Studio launches rotated order independently. All three used
the 15-pack fixture. Monitoring was enabled in full Studio. A separate
diagnostic check distinguishes the saved setting from active sampling
when the meters are visible. Xbox used its existing account and library.
The observer version was the same as in the paired keyboard runs.

All 20 visits passed. The foreground window matched the measured host at
the baseline and at **all 2,400 one-second endpoints**. Sampling started
60.03–60.09 s after accessible content. Each observation period lasted
119.986–120.010 s. Individual intervals ranged from 961 to 1,027 ms.
We recalculated CPU from the actual elapsed time and total process CPU
ticks on all 16 logical CPUs, including short-lived children. Memory is
the median of simultaneous process totals, excluding the time-zero row.
The table reports medians across five visits, with nearest-rank p95
in parentheses. Here p95 is the maximum. Each MB is 1,000,000 bytes.

| App | Idle CPU % | Private working set MB | Private commit MB | Close to last new process exit, ms |
| --- | ---: | ---: | ---: | ---: |
| Original beta.53 | 0.8887 (0.9001) | 237.46 (240.43) | 611.01 (613.74) | 8,586 (8,638) |
| Installed q13 | 0.0684 (0.0749) | 143.20 (148.12) | 523.75 (526.08) | 708 (769) |
| Native Home q13 | 0.0106 (0.0171) | 40.22 (40.51) | 157.45 (159.31) | 205 (219) |
| Xbox Insiders 1520 | 0.5160 (0.5615) | 335.28 (346.94) | 975.72 (1,000.69) | 2,392 (2,427) |

For full Studio versus Xbox, the median within-block reduction was
**0.4411 percentage points of CPU** (95% interval 0.3996–0.4891)
and **193.56 MB** of working set (187.17–206.13 MB). The median
relative reductions were 87.11% and 56.75%. Private commit fell by
452.70 MB (449.64–475.46 MB). Versus the original full editor, the
paired reductions were 0.8252 percentage points (0.7805–0.8366) and
93.96 MB (88.21–99.70 MB). Intervals use 5,000 resamples of complete
blocks. Five blocks give coarse estimates. Neither comparison uses
seconds as independent trials.

Full Studio met the idle CPU and zero-orphan targets on all five
visits. Its memory and clean shutdown exceeded the targets on every
visit. Native Home met all four on these visits. All 86 Studio
processes and 60 new Xbox processes exited cleanly. Xbox had 11–12
active processes at the sample points and the same pre-existing
XboxPcAppFT process remained after every host exit. It contributed
to CPU and memory. No Xbox run counted as a complete package exit.

Reproduce with `-Scenario idle -Blocks 5 -Batch qualVisible16` in the
[matched comparison](../../tools/desktop/Benchmarks/README.md#matched-installed-xbox-insiders-and-studio).
Run the foreground check and per-process reconciliation on each export.

| Evidence | Studio trio | Xbox and paired comparison |
| --- | --- | --- |
| Runs | [All attempts](2026-12-16-studio-qualification-idle-attempts.csv) and [selected trials](2026-12-16-studio-qualification-idle-runs.csv) | [Xbox trials](2026-12-16-studio-qualification-visible-runs.csv) |
| One-second totals | [1,800 intervals](2026-12-16-studio-qualification-idle-idle.csv) | [600 intervals](2026-12-16-studio-qualification-visible-idle.csv) |
| Median, p95, range and failures | [Studio](2026-12-16-studio-qualification-idle-summary.csv) | [Xbox](2026-12-16-studio-qualification-visible-summary.csv) |
| Paired estimates | [Original, full and native](2026-12-16-studio-qualification-idle-pairs.csv) | [Full versus Insiders](2026-12-16-studio-qualification-visible-pairs.csv) |

### Browser and host at idle

The [process time totals](2026-12-16-studio-qualification-attribution.csv)
reconcile exactly with each run's CPU counters. The
[memory breakdown](2026-12-16-studio-qualification-idle-ownership.csv)
subtracts the host from the simultaneous total **at each endpoint**,
then takes the median within each visit and across visits. Percentages
in the share columns refer to the application's own CPU time.
Component medians need not sum to the median total.

| App | Host CPU % of PC | WebView2 CPU % of PC | WebView2 share of app CPU | Host MB | All other processes MB |
| --- | ---: | ---: | ---: | ---: | ---: |
| Original beta.53 | 0.1611 | 0.7162 | 81.11% | 81.18 | 156.13 |
| Installed q13 | 0.0317 | 0.0350 | 53.95% | 57.82 | 85.49 |
| Native Home q13 | 0.0106 | 0 | 0% | 40.22 | 0 |
| Xbox Insiders 1520 | 0.0049 | 0.5030 | 98.16% | 27.15 | 309.70 |

All observed Studio helpers in these runs were WebView2 processes. The
browser group alone exceeded the 50 MB working set goal in the full
editor. The host also exceeded it. The Xbox non-host memory includes
other helpers, so assigning all 309.70 MB to WebView2 would overstate
its cost. These measurements isolate browser process costs. They cannot
separate WinUI from other code inside either host. Native Home also
delays editor services and add-ons, so its full difference cannot be
attributed solely to the browser.


### Xbox settings after the series

At 18:52 Eastern the PC Gaming page still said **Insiders Build · This
PC**. The package remained 2701.1001.45.0 with registered target
`XboxPcAppCE.exe`. At 18:53, About still reported External Delta,
`main-1.0.2612.1520`. We restored **On close, minimize the app to
the system tray** to on and left launch at computer startup off.

The [restoration check](2026-12-16-studio-qualification-trayrestored-runs.csv)
used that same verified host. Ordinary close hid the window in 18 ms.
The host, tray, background helper, crash handler and seven WebView2
processes were still running 30 seconds later. The observer recorded
`close-timeout`, as expected. This was a failed full exit, consistent
with the restored setting. There were no nonzero exits or ambiguous
processes. The main menu had no Quit command. After close the desktop
accessibility surface exposed neither a notification area nor a tray
window for Xbox. The explicit Quit test remains outstanding.

This visit involved navigating Settings. The [sample series](2026-12-16-studio-qualification-trayrestored-idle.csv)
is retained for audit and excluded from all comparisons. A fresh
comparison of the eight Crashpad inventories after the scored blocks
found no new reports. No new matching Windows crash or hang appeared.


### Local network prompts and player reconnect

The prior synthetic senders and receivers used automatic ICE discovery.
On December 16 Windows recorded 22 inbound Public-profile block rules
on 11 paths used by these tests, one TCP and one UDP rule per path. Seven
paths were copies of the verification app and four were the minimal
player. The active connection was Private during inspection. There was
no corresponding installation rule in this set. These rules constrain
the programs, they do not grant access. Windows logged no failure that
explained the reported unavailable approval control. The user belongs to
Administrators, while the observed process had a filtered medium-integrity
token. Neither the rules nor the Windows settings were edited. See
[Windows Firewall rules](https://learn.microsoft.com/en-us/windows/security/operating-system-security/network-security/windows-firewall/rules)
and [UAC token behavior](https://learn.microsoft.com/en-us/windows/security/application-security/application-control/user-account-control/how-it-works).

The [test peers](../../src/AccessRelayStudio/WindowsVerification/LocalPlaybackMedia.cs)
now request only loopback before negotiation, disable ICE TCP and reject
missing or non-loopback candidates on both sides. The first two attempts
stopped before exchanging descriptions. The installed GStreamer 1.26.10
could not initialize the numeric address until the process initialized
Winsock. An unbound socket fixed the startup order. Both automatic and CPU
conversion then exchanged one local UDP candidate in each direction.
The fixture hook has no production implementation. Real Xbox networking
keeps its normal interface selection.

The second off-screen player failed twice. On the instrumented failure
the transceiver said audio and the pad caps said video. Linking video to
the occupied audio sink returned −2. Using the pad's negotiated media type
fixed playback. A first repeat decoded both tracks but still omitted video
jitter and packet counts. [GStreamer's implementation](https://github.com/GStreamer/gstreamer/blob/1.26.10/subprojects/gst-plugins-bad/ext/webrtc/gstwebrtcstats.c)
derives the report kind from that same transceiver. Studio now uses the
associated codec MIME type when available. No missing values were filled
with zero.

Ten rapid window, transport, audio, video and controller round trips
passed. The standard two-player check passed next, including 65 seconds
on the second connection. Its final sample reported 1,401 rendered frames,
3,275 decoded audio buffers, zero render drops, zero lost packets and
0.122 ms video jitter. This silent 320 × 180 test is separate from both
the ten-minute HD results and any real console measurements.


The subsequent packaged verification, using a new executable path, also
completed both local streams and one simulated conflict. At 19:26 Eastern
the rule count remained 22 across the same 11 test paths. The last new
rule still dated to 15:24. This is evidence about firewall rules. It does
not establish what was visible on every desktop.

### Automatic console selection

The previous native and editor interfaces remembered only the session's
list. The first list on a new process required a manual Refresh even when
already signed in. Native Connect fetched the list again. The update's
two interfaces share one pending check. Entering signed-in Remote Play
starts it asynchronously. A recent successful lookup is reusable for
30 seconds. A failed or cancelled check invalidates freshness. An older
selection is revalidated before Connect. Normal Workspace startup and
idle status calls do not start discovery.

[The preference](../../src/AccessRelayStudio/RemotePlay/XboxConsoleSelection.cs)
contains only a 64-character selection digest for the current sign-in.
Studio matches it to the live list, never saves console names or power
states, and forgets it at an account change, sign-out or expiry. A missing
console leaves the picker unselected. Only a successful connection updates
the preference. No automatic session, capture or controller output starts.

The 99 UI tests passed in a separate copy of the interface. The Windows
service checks covered repeated names, renaming, temporary removal, damaged
files and unwritable storage. An instrumented fixture then entered the
editor through Live Gameplay, chose the second of two consoles and
established video and audio with one list request. A later attempt on the
other console hit a simulated conflict without replacing the saved choice.
A new Player Home process found the right console after reordering, with
one request before Connect, zero pre-launch sessions and no browser. It
passed a live editor handoff on the synthetic stream, disabled Connect
when the remembered console was removed and deleted its preference at
simulated sign-out. Open Studio, Cancel and Stop All remained available
while discovery was held. Windows delivered the expired-sign-in recovery
announcement to the live region listener. No real account was signed out.

### First live playback on q13

The installed native Home path opened with the user's existing sign-in.
The console was already on. This was the previous version, which required
manual lookup. First list response took 1,682 ms. A second explicit
refresh took 269 ms. Connect repeated the lookup immediately, adding
285 ms to this attempt. From that final lookup start, the first decoded
audio buffer arrived at 15,467 ms and the first observed presentation
at 15,508 ms. The worker spent 7,407 ms awaiting provisioning and 5,423 ms
between accepting the answer and receiving candidates. The 17-minute
wait for manual interaction makes total wall time unsuitable as a typical
launch-to-play figure.

The console supplied 2560 × 1440 H.264 using D3D12. Five ten-second
samples reported 59.4–60.49 decoded frames/s, 3–4 ms LAN ping, zero
reported loss and zero player drops through 3,031 frames. None of the
52 callback samples included an audio or video gap over 50 ms. There
was no attached controller. These are software observations. Neither
speaker timing nor physical input was measured.

**Failure** About 53 seconds after playback started, GStreamer reported
a resource write error from the data channel encoder. The player retired
without intervention. The Connect button returned but Home kept saying
“connected.” The [encoder source](https://github.com/GStreamer/gstreamer/blob/1.26.10/subprojects/gst-plugins-bad/ext/sctp/gstsctpenc.c)
reports the same category for an association failure and a failed send.
The old trace cannot distinguish them. There was no new firewall rule.
The process then accepted a normal close. This attempt counts as an
interruption.

### Console recall release

The application update
includes automatic console discovery, cross-restart recall, the corrected
media routing and an explicit closing state. Both views read the same
player status while the previous session releases its media, controls
and window. The host can report a final disconnect even when teardown
takes longer than the native refresh interval. A connection ending
unexpectedly now offers a new Connect action. The trace can distinguish
an association failure and a send failure without logging the debug text.

All 100 editor tests, 34 engine checks, direct-stream tests, Release
layout and assembly boundary checks passed. The editor was built from
a clean snapshot plus the two relevant files so separate ongoing edits
to the workspace UI stay outside the release. Publication emitted zero
warnings. The new host hash is `AB56377DEB88D5EBA2DC065EE4B7DF9BEF1E98317A5B9008FB993C53FD1C5679`.
The deployment rehearsal matched 77 previous and 77 candidate files,
replaced 17 managed files and switched the complete editor bundle.
Simulated validation failure then restored all 77 previous hashes.

The editor's delayed lookup, cancellation, two internal retries on an
offline GET, empty list, reordered and missing console scenarios passed.
A 31-second wait expired the list. Connect rechecked the choice, refused
the replacement and left the old selection unsaved. After another
successful connection, an interrupted sender and two-second cleanup
allowed only deliberate reconnect. The native version also preserved the
final message during a two-second teardown. An earlier test had a default
15-second timeout for a keepalive scheduled after 20 seconds. Another
attempt saw extra commands outside its scripted sequence. Both attempts
were retained locally and the tests repeated. Simulated sign-out
removed the preference. All four emergency stop paths and forced loss
of the disposable host released the output. No real inputs were sent.

The desktop bridge, capture viewer and packaged workspace tests passed.
At 19:46 Eastern all 77 managed and editor files matched the staged
release through both normal launch paths. The backup holds the old editor
and overwritten binaries. All 31 changed or removed originals matched
their previous hashes. The 15 add-on versions remained installed.
The local release version is `1.9.0-beta.53+4bc22a21ef13c47ccb90928b76a92b3e89d06456`.
Performance results for q13 remain labeled with their measured version.

### Installed q13 and original startup follow-up

The [all-attempt audit](2026-12-16-studio-qualification-q13warm-attempts.csv)
covers the separate follow-up comparing the older shipping release,
q13 and its optional native Home on the same 15-pack fixture. All
66 attempts and 330 process exits were reviewed. Two attempts were
interrupted before keyboard input. The last coincided with the owner
pressing Escape. A third attempt, on the original release, sent one key
and failed to change focus. It counts as an interaction failure. The
[exporter](../../tools/desktop/Benchmarks/Export-StudioMatrix.ps1)
requires its exact reviewed ID and verified exits. Three successful
neighbors in these blocks also remain outside the paired estimates.

The [20 complete blocks](2026-12-16-studio-qualification-q13warm-runs.csv)
account for [300 clean exits](2026-12-16-studio-qualification-q13warm-exit.csv).
[Observed times](2026-12-16-studio-qualification-q13warm-summary.csv)
are median (p95) milliseconds. The comparison stopped at the first
interruption in block 21 of a planned 30. Keep this series separate
from the completed 30-pair Xbox study.

| Observed endpoint | Original beta.53 | Installed q13 | Native q13 |
| --- | ---: | ---: | ---: |
| Populated content | 6,137 (7,003) | 1,810 (2,641) | 1,011 (1,384) |
| Keyboard interaction | 6,321 (7,429) | 1,947 (2,774) | 1,284 (1,646) |
| Shutdown | 8,610 (8,763) | 837 (927) | 226 (297) |

The [paired differences](2026-12-16-studio-qualification-q13warm-pairs.csv)
showed a 4,350 ms median reduction in keyboard time from the original to
q13 (95% interval 4,306–4,428 ms) and another 673 ms from q13 to native
Home (622–727 ms). The slowest original trial took 12.93 s. It stays
in the sample.

## Installed Studio and NBA add-on

On December 16 at 20:12 Eastern, the desktop shortcut and the Run junction
were updated to full Studio 1.9.0-beta.53 from
`770aead242d01dafd811f3092e5c37c5e972e3eb` (q15). The Studio assembly SHA-256 is
`465D27029509264109452BEBF434B385CBA894BE2E1C866763A2B1A07FCF575B`. The local Marketplace commit
`085dcd12aac3d00adb78db5b4f8ee96d3f410fb4` contains NBA 2K27 2.1.17.
Its manifest SHA-256 is
`A5ED1326928118D76D46740EF0D791C30B7B3CA4542873B14CA3A940153DBFE3`.
No catalog or application was published externally.

### Functional changes

- The NBA add-on now retries a missing or failed Xbox lookup on entry.
  The live account selected a console in Player Home at 20:13 Eastern on
  the installed q15 build with one automatic lookup and no manual interaction.
  That visit did not start playback. Discovery in Live Gameplay and the NBA
  page used the isolated account and media peer.
- The add-on's automatic practice option applies only to a new shot in a
  trial started on that page. It waits for disarm, receipt acceptance and
  a successful timing change. A rejected save, failed pause, cancelled
  adjustment, profile change, disconnect, Stop or navigation blocks the
  pending action. A late arm completion triggers cleanup. After three
  matching results the app prompts for confirmation.
- The host now validates missing profile selections and empty copy names
  before stopping capture. Stop during a model scan suppresses restart
  after either a switch or a duplication. The selected profile is kept.
  Both profile editors reserve room for the copy suffix.
- A source change during initial model discovery used to leave Model
  Training waiting indefinitely. The newest scan now completes if only
  source identity or timing changed. Changes to validation inputs still
  require compatible results. A resumed session creates its predictor once.
- The workspace uses each full snapshot as the new status baseline. This
  prevents an older periodic message from overriding the recording controls
  until another sample arrives.

### Checks and limits

The installed 2.1.16 meter file and its source build matched by SHA-256.
Nine automatic practice tests failed before the change. Four additional
tests caught delayed preview on exit, a copy attempted after disarm
failure and invalid suggested names in both editors. All 93 add-on and
101 Studio UI tests passed after correction. The Studio snapshot excluded
the separate sidebar edits. The new package uses the same checked native
assembly, model assets and training scripts. The change is in the UI.

| Check | Result |
| --- | --- |
| [Desktop add-on workflow](../../tools/desktop/Verify-GameAddon.cjs) | Loaded the latest trainer and UI, recovered the picker without a refresh, created and edited a profile, saved a 51/49 blend, copied and switched profiles during preview, recorded synthetic frames and finalized them. Both host and UI blocked a conflicting change. There was one simulated connection and one release. |
| [Delayed scans](../../tools/desktop/Verify-PlayerHandoff.ps1) | The old host restarted a stopped preview. Both corrected profile operations stayed stopped. A second case changed the source while initial discovery was pending. The corrected scan completed. |
| [Vision verification](../../tools/vision/Verification/ModelLibraryVerification.cs) | Eleven model and frame-processing groups passed. The [scheduler test](../../tools/vision/Verification/MeterSchedulingChecks.cs) now uses explicit post-anchor continuation and checks that a negative forecast and premature continuation are rejected. The recorded output anchor matched the target. |
| Studio engine and desktop bridge | 34 engine checks passed. The normal Release handled controller setup, deadzones, unbound Lua, invalid assistance, a synthetic window, preview, capture layout and source removal. A separate damaged-profile case retained the originals with scripts and output off. |
| Training and calibration | All 63 Python checks passed with the installed training environment, including CPU export parity. The current catalog entry passed the Windows implementation check, identity-loss recording stop, pose, court and capture validation. The add-on loader retained the fingerprint of a synthetic profile saved by 2.1.16. |
| Deployment | Normal Release, zero build warnings. The rollback rehearsal deliberately failed validation and restored every prior hash. Installation verified 77 files through both launch paths. The backup `20261216-201244-addonsupport` retains 29 changed or replaced originals. The separate 2.1.17 install added 30 files and verified 422 existing files unchanged. |

The fixture uses generated video and simulated controller events. It does
not measure real game accuracy, physical controller timing or speech from
Narrator. The earlier real stream ended unexpectedly. The improved
disconnect handling and local reconnect checks do not establish the
cause of that live interruption. The paired benchmark tables apply to
the earlier builds identified in each table. No new opening or closing
time series was run for this release.

### Installed gameplay, recovery and physical input

The [gameplay window test](../../tools/desktop/Verify-GameplayWindow.cjs)
ran the installed q15 executable with an isolated data directory, all
16 package versions and a generated source. Detaching twice created only
one viewer. The viewer followed the editor theme, blocked start-output
and start-capture commands and continued receiving frames while the
editor showed Settings. Reattaching preserved the running session.
Detaching again and stopping from the viewer stopped capture. The
installed 2.1.17 manifest also passed the extension loader test using
a synthetic 2.1.16 profile. Its fingerprint stayed identical. The local
catalog, package and current source hashes passed validation again.

The [workspace recovery test](../../tools/desktop/Verify-WorkspaceRecovery.ps1)
withheld the Voice module in a disposable copy of the installed program.
WebView2 emulated an 800 × 600 viewport, 2× scale, forced colors and
reduced motion. Keyboard switches reached Voice in four steps and Stop
All in another three. Focus, outline and visibility checks passed. The
native host confirmed the stop. After restoring the module, Retry opened
Voice in the same document. Default automatic scanning advanced focus,
and F9 ended scanning with a second native stop confirmation.

At 20:16 Eastern, Windows still listed the Bluetooth Xbox device but
Windows.Gaming.Input returned zero gamepads and zero raw controllers.
GameInputSvc was running and GameInputRedistService reported Stop Pending.
No service, driver, display, speech or firewall settings were changed.
The emulation checks leave physical input, Windows scaling and spoken
Narrator output unverified.

### Remote Play interruptions in reports

During the add-on test the loopback sender stopped with a diagnostic
recording in progress. The Studio code from q15 finalized that recording,
kept the console and profile and allowed an explicit reconnect. The
local opt-in for diagnostic reports was enabled but there was no failure
report. An interface failure count of zero gave no indication of the
interruption. The media recording and the support report are separate
features. The support report never includes the recording.

After the change the [same workflow](../../tools/desktop/Verify-GameAddon.cjs)
reported one media stall and zero interface failures. Playback reconnected
with capture idle and controller output off. The test restarted preview,
used Stop All and opened Settings. The failure JSON still matched the
original preview. Turning local reports off cleared the retained copies.
All 102 Studio UI tests passed. Storage checks included reading version 1,
updating only one report, rejecting unrecognized fields and category
text, opt-out and matching the drafted body to the reviewed JSON. The test
used an isolated profile and never opened or sent real mail.

A second [editor test](../../tools/desktop/Verify-PlayerHandoff.cjs)
left retention off, removed the media sender, delayed release and returned
HTTP 503 from the simulated session deletion. The manual preview identified
the original media interruption. The test found no diagnostic report
file. The same sequence also checked cancelled
discovery, service unavailability, empty lists, reordered consoles,
expiration, selection removal and sign-out. These tests used the local
service. They do not resolve the cause of the earlier real disconnection.

### Installed Remote Play reporting update

On December 16 at 20:32 Eastern the installed build advanced to q16
from Studio commit `1dd9a5928aa394dd03d050e21faec03cebada405`.
The Windows product version remains 1.9.0-beta.53. The Studio assembly
SHA-256 is `5CBC7B08270EECA19954C58B8599D0D2579C36AA013B99A2D116C785A204D5D8`.
A separate source copy excluded concurrent changes to the controller,
predictor and sidebar. The application sources matched the offline test
build. The production build omitted the test peer and account. Publication
finished without warnings. A file check found 19 unchanged text assets
with different line endings after checkout. Restoring the prior encoding
kept all 19 byte-identical.

The rollback rehearsal restored every original after a forced rejection.
Installation replaced 17 managed files and the bundled UI. The desktop
shortcut and Run junction both resolved to the new release and 77 files
matched on each path. The backup `20261216-203235-playbackreports` retained
30 changed or replaced originals. All 452 files across the 16 installed
NBA versions matched their pre-update hashes, including 2.1.17.

The synthetic account check passed in both directions without account
access. The [report upgrade check](../../tools/desktop/Verification/ReportUpgrade.cs)
used the q15 and installed q16 desktop assemblies against a temporary
profile. It compared both original JSON reports after upgrade, replaced
only the failure report after a simulated send failure and verified that
a late sample could not recreate retained reports after opt-out. The
Settings UI workflow ran in the local playback build. No personal reports
were opened or transmitted.

The local test utilities are recorded under
`1dd6a2aa78e88e28cd0312f342859d75cb2ee816` for recovery and
`5f6077cf0d66ecab838898bf21e9aa8b850d909d` for the two-build report test.
These tool-only changes do not identify the installed executable.

At 20:36 Eastern the ordinary desktop shortcut opened q16 with no
command-line arguments. The single installed process had a responsive
window and an embedded browser. Its executable reported the expected
revision. Studio remained open. Windows.Gaming.Input still reported zero
gamepads and zero raw controllers.

### Player overlay

The window now devotes the client area to playback. The dotted handle
expands to **…** and **Xbox Guide**. The full row opens only on request.
The player uses a single owned WinUI window with a native child for the
GStreamer renderer. The child region excludes each visible control.
There is no screen copy on the game or vision path. [Player
controls](../../docs/remote-play/xbox-remote-play.md#player-controls) describes the
shortcuts and what the audio control affects. Studio receives game audio
and does not request microphone capture for the player.

In the December 16 evening run, Windows.Gaming.Input enumerated one wired
Xbox Elite Series 2. The offline player identified USB, offered **Connect
controller** without starting output and accepted **Stop All**. The
fixture deleted the local session before GameInput's worker released its
handle. Native release took 8.01 seconds while the separate UI thread
continued processing. No service, firewall, Bluetooth or driver settings
were changed. This check did not exercise unplugging the controller, a
second pad, wireless use or physical button presses.

The direct stream checks exercise a short View tap, a held Menu press,
a staggered shortcut, the D-pad, left stick, A and B, neutral output
during navigation and gameplay after release. The local WebRTC receiver
observed one Guide press followed by neutral with and without an attached
output lease. Neither path changed the attachment state. An isolated
player with a simulated pad also ran those controls through the ordinary
input loop and WinUI buttons. It ignored the chord while inactive and
accepted it after simulated activation. The tests do not change the
desktop's focus to deliver a gamepad sequence.

The local UI test checked the center of the grip, ellipsis, Guide and
Disconnect against the native window region and the WinUI visual tree.
It then invoked those buttons through Windows UI Automation.
The options row worked in the initial 16:9 client area, full screen
and a narrow window. Volume,
mute, feedback preview, compact options, F10, Escape and Disconnect
passed. Early synthetic mouse messages were insufficient to operate a
background WinUI window. These results verify hit testing and actions,
not manual mouse clicks. The controller test drives an in-memory
controller through the input loop and tests activation without sending
system-wide keystrokes or gamepad input.

One intermediate test timed out after opening the grip. During its
repeat a captured frame already showed the expanded panel before the
driver requested it, and the options row was open when the test expected
a collapsed handle. The driver now reports the visible controls and can
capture the isolated panel on failure. A new run against the installed
source manifest passed. The RGB bars in the window captures are the
local video fixture. No real gameplay or desktop screenshots were saved.

### Installed overlay

The overlay is recorded by source commit
`793ecce58a18767574e8927b3c0bf2475624a724`. The installed build also
includes parallel NBA 2.1.18 controller, editor and vector icon changes.
The commit alone does not reproduce that local combination. The
concurrent 22:41 deployment is identified by its source manifest
`artifacts/installed-backups/20261216-2240-overlay/source.csv`
(SHA-256 `7AA2F4CF4BC5EBF03C646D66596BDCE7BDC5A666B5E8F3CF12C2F02354A232A0`).
All 387 recorded inputs matched the isolated build, with 18 installed
editor files checked separately. The installed host DLL SHA-256 is
`A883A65EDD034D414FAF35D8CA23C9CE69090A6D0D7513D08BDCFB6D3AE3B63D`.

The running app used the Run junction with no arguments. The desktop
shortcut points to the same beta. The installed layout passed, and
77 program files matched through both launch paths. The 482 files in
17 installed add-on versions retained their previous hashes. In a
separate directory, applying the 17 replacements, restoring the
backup and applying them again each passed the release and manifest
checks. This verification did not replace the concurrently installed
icons or edit any installed add-on.

The final fixture checked playback, controller navigation and real USB
detection separately. NBA 2.1.18 then opened the direct stream, saved,
duplicated and switched shot profiles, kept the preview active and
recorded synthetic frames. Stopping cancelled pending preview restarts.
A sender outage finalized the recording and left output off. The test
reviewed the original interruption, reconnected without rearming and
cleared the isolated diagnostic record. No email was sent.

### Watching without controller output

The 22:39:19 Eastern session on the preceding 22:28 build reached a live
2560 × 1440 picture and decoded audio. There were 3,013 frames, no
reported player drops and no active controller measurements at the last
sample. At 22:40:23, about 58 seconds after authorization, the SCTP encoder
reported `channelAssociation`. ICE still reported completed and DTLS
reported closed. This distinguishes the event from a failed gamepad
write. The log does not establish who closed the connection. The earlier
[53-second interruption](#first-live-playback-on-q13) predates the overlay.

The `--xbox-webrtc-loopback --watch-only` check in
`73f423e2a868005dc723167464a4758a717470e6` passed 75 seconds
of decoding with the observation path off and no controller reports.
The receiver then accepted Guide followed by release before and after
attaching output. The simulated shot completed with down, up and neutral.
The failure did not reproduce between the local peers. A home-console
run would still be needed to isolate a console policy or a transport
difference. The [reference player's control channel](https://github.com/unknownskl/xbox-xcloud-player/blob/a6511a645736f4988f77323284c6f0f36bf93aef/src/channel/control.ts)
has an optional periodic keyframe request. Its
[video renderer](https://github.com/unknownskl/xbox-xcloud-player/blob/a6511a645736f4988f77323284c6f0f36bf93aef/src/render/video.ts)
also queues frame timing data. Neither difference establishes a cause.
No unsolicited controller presses, forced reconnects or speculative
changes to the live transport were added.
