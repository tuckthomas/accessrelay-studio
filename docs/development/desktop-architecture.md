# Desktop architecture

React renders the application screens. WinUI supplies the native window, WebView2,
title bar, loading/recovery controls and emergency stop. The app starts DesktopWindow;
the legacy MainWindow and its native application panels/editors have been removed.
The default path opens the full Studio workspace. The experimental `--native-home`
path uses WinUI controls in that same window. See [Remote Play](../remote-play/xbox-remote-play.md)
for the launch options and account boundary.

## Opening Home

The desktop host starts local manifest discovery on a worker while WebView2
initializes on its owning thread. Only a checked pack may reach the extension
factory. Startup validates the preferred implementation per game, falls back
after an invalid resource, and checks any older pack pinned by the active
controller setup. A deferred entry contains only the location and identity.
The full library is checked on demand for Controller, Training, Add-ons and
game workspaces. An import or update invalidates pending results. Reopening a
deferred pack checks its manifest digest and resources even if timestamps match.

The desktop starts a read-only profile load while it constructs the window.
A canceled load never creates a setup. Lua conversion runs only when the
controller service is prepared. A profile that needs conversion is compared
with the file on disk before backup and again before writing. A concurrent
edit stops conversion. The legacy WebView preference import described below
is a separate operation.

The shell uses `app.bootstrap` with `home: true` to request the active setup,
controls, service status and monitoring preference. A caller omitting this
flag can request a complete snapshot. A page change publishes the prepared
state before mounting an editor. The host ignores an older page completion
after a second request. Stop All stays outside the lazy editors. The voice
service enumerates devices on first use. Capture source and model discovery
start with the corresponding workspace. Automatic Marketplace updates wait
five seconds and skip the check during controller output, vision processing
or Xbox playback. Profile changes, a new capture or connection, Stop All,
interface failure and shutdown cancel pending background checks. The
worker validates imported files and refreshes the affected packages. The dispatcher
checks the active profile revision and playback state before activating
the result. If an import completed on disk before cancellation, the next
scan can find the package without switching an active session.
Verification mode suppresses automatic updates. The Marketplace page also
uses descriptors from successfully activated local implementations, so an
installed workspace remains available while the catalog is loading or offline.

Capture, Model Training and a game add-on share one console selection.
Opening any of them can retry a failed lookup in direct Xbox mode. Only the
Connect action starts playback. The add-on uses the same lazy React host as
its integration tests. It loads the training and preview controls on demand.

Model discovery runs on a worker. Studio accepts only the latest scan,
retains it when the source changes and repeats it if the validation criteria
have changed. A live profile switch or copy checks the requested profile
before interrupting capture. It rechecks cancellation after reading the
model library so Stop takes precedence over resuming the preview.

The main and detached WebViews trust the exact mapped origin
`https://studio.accessrelay.test`. Existing profiles migrate theme and switch
navigation preferences once. After the first frame a collapsed, non-focusable
WebView reads only these two keys from the inert old-origin document. It has
no command bridge, closes on cancellation, and shares the same profile. A
single script on the trusted workspace inserts only absent settings and
notifies the UI. It leaves an open switch editor or running scanner untouched.
A theme may change shortly after the first frame on this one launch. Failed
and interrupted imports keep the old data and retry on a later launch.
Never broaden the media CORS origin or the scene message source.
The previous storage remains available to older builds. The viewer runs only
inside Controller, requests animation frames for changed poses and releases
graphics resources on page exit.

Visible status still samples every 250 ms. Home suppresses unchanged payloads
and omits poll jitter and the disabled switch clock. Enabled switch events,
connection changes, session state and errors still propagate. Full refreshes
for the current view continue at five seconds. The WebView reports when
the resource meters enter or leave the viewport and when the card receives
keyboard focus. The host checks that Dashboard is visible and monitoring
is enabled before collecting readings. Scrolling away leaves the saved
preference intact. CPU, memory and GPU charts sample once per second.
The host reads its own working set and private commit through
[GetProcessMemoryInfo](https://learn.microsoft.com/en-us/windows/win32/api/psapi/nf-psapi-getprocessmemoryinfo).
The thread count needs a process snapshot and refreshes every ten seconds.
One bounded array holds the GPU results for each query. Only distinct
engine labels need dictionary entries. Each visible reading is displayed
without interpolation.

The disconnected input worker
releases its 4 ms timer only when there are no devices or active operations.
A device-change notification wakes it immediately, with a 100 ms fallback.
`XboxDriverPaddles` listens to the Windows Xbox driver (`\\.\XboxGIP`) for wired
Elite controllers, because the ordinary input APIs leave the paddles out when no
controller profile is active. The interface is undocumented, sends reports only while
Studio is in front, and is never written to. If it fails, the keypad remains.
`SdlGamepads` recognizes controllers that Windows does not offer as a standard
gamepad, such as PlayStation and Nintendo Switch pads, with the bundled SDL 3
library and its layout list. Windows' own reader takes priority, and Xbox
hardware never goes through SDL. A pad waits one second before it is offered so
that Windows can list it first. The primary reader stops SDL when polling ends.
Attached devices, output, recording, navigation and co-pilot retain active
sampling. The polling thread creates the GameInput fallback only when the
selected pad lacks usable raw input, and beside HID when the
runtime can report paddles, because HID reports carry none. The Xbox Accessories keypad remains the backup, and only
one source is used for a press. A newly opened HID device gets 250 ms
to supply a first report. Otherwise a report or device change clears the binding.
A registered runtime stays with its polling owner through cleanup. After the
user accepts a close, Studio stops controller output and cancels polling while
the other services shut down. The window stays visible until Studio calls
`Close()`. The poller unbinds both readers and unregisters callbacks before
the window thread removes its subscriptions. On application exit, the poller
records `gameinput.detached` for each detached reference and performs final
Release on that same background thread. Studio can exit during that native
call. A callback that still needs draining keeps Release synchronous.
Ordinary runtime disposal still joins the polling thread.

On the optional native Home path, a return to Home starts a five-second
grace period. A new editor visit cancels that retirement. If the editor is
idle after five seconds, the host detaches the browser events and closes
the control. Active media requests, an auxiliary viewer, drafts, training
and migration are among the reasons to retain it. The ongoing player and
input belong to the desktop host throughout.

A Capture preview can receive a read-only WebView2 shared buffer.
The canvas releases each mapping after drawing. A pending delivery can
still release its buffer when the view unmounts. The main and detached views have separate delivery state.
If the feature is unavailable or the canvas context is lost, the view uses
the existing image route. The preview does not own the decoder or recorder.

## Project boundaries

The compiler enforces this dependency direction:

```mermaid
flowchart TD
    Host["AccessRelayStudio: desktop presentation"] --> Runtime["AccessRelayStudio.Runtime: Windows workers"]
    Host --> Engine["AccessRelayStudio.Engine: portable Core"]
    Runtime --> Engine
    Host --> Application["AccessRelayStudio.Application: shared assistant use cases"]
    Application --> Engine
    Mcp["AccessRelayStudio.Mcp: console SDK adapter"] --> Application
```

`AccessRelayStudio.Engine` targets plain `net10.0`. It owns controller/macro
composition, profiles, Lua, cancellation, recognition queues and shared contracts.
Its only non-BCL dependency is MoonSharp. It has no Windows or presentation reference.

`AccessRelayStudio.Runtime` targets Windows and owns StudioRuntime, timers, physical
input, virtual output, WASAPI/speech, capture and ONNX inference. It references the
engine and the managed ONNX/NAudio/System.Speech packages, with no WinUI or desktop
presentation dependency. Game implementations load only from verified, installed
[Marketplace packages](../extensions/installed-game-plugins.md). The host supplies generic services
and validates controller output. Each add-on owns its profiles, models, recognition
rules, training workflow, presets and calibration logic.

The WinUI executable explicitly compiles only App, DesktopWindow, BuildInfo, Desktop
presentation adapters and the workspace performance monitor. Desktop services own
native file pickers and translate the versioned WebView2 command/status protocol.
The host references the engine/runtime assemblies and deploys the Windows native
ONNX package, app assets and virtual-device/neural helpers as before. Paths continue
to resolve against AppContext.BaseDirectory, independent of the worker assembly.

The portable Application project owns assistant context, permissions, diagnostics,
drafts, real-engine rehearsal and bounded offline jobs. It references Engine and
the BCL, with no Runtime, WinUI or MCP SDK dependency. The desktop adapter marshals
host context and reviewed commits onto the owner thread. The separate console MCP
bridge uses the official SDK and local private IPC; real-time workers never depend
on it. See [MCP assistant workflows](../extensions/mcp-assistant.md) for data flow and activation.

Source files remain at their established Core/Audio/Input/Output/Vision paths and
are linked by their owning library projects, preserving helper/build/training paths.
The host's explicit Compile list prevents those files from also becoming host types.
Internal access is granted only to the host, runtime and named verification/tools
that require it; implementation types are not widened into a public plugin API.

Portable engine verification and the pack author tool reference the real engine.
Windows verification uses the real compiled runtime and contracts with explicitly
named fake devices, rather than recompiling workers against duplicate contracts.
Portable CPU-only vision/evidence tools link the relevant platform-independent
sources and reference the engine, allowing those checks to run without WinUI or
Windows hardware.

The self-contained win-x64 desktop Release publish enables
[ReadyToRun](https://learn.microsoft.com/en-us/dotnet/core/deploying/ready-to-run).
It includes precompiled code alongside IL and keeps the normal runtime,
WinUI and WebView2. Publish with `-p:PublishReadyToRun=false` and a separate
output folder to obtain the conventional control. Debug, the synthetic
playback fixture and the separate assistant helper keep their existing
defaults. Run the packaging and boundary checks on each new publication.

Windows CI inspects the published assemblies with ProjectBoundaryVerification:
engine references are limited to the BCL/Lua interpreter; runtime references cannot
include WinUI/desktop presentation; and the host cannot contain duplicate engine,
worker or legacy MainWindow types. This uses metadata and never executes native
code. Publishing and simulated-device checks remain separate from physical-device
and real WebView2 acceptance in the accessibility roadmap.

CI also checks that published native ONNX providers, managed audio/speech libraries,
React assets, the 3D viewer and built-in packs exist. Optional virtual-device helpers
are hash-checked against their staged sources when present; CI does not manufacture
missing helper binaries or claim physical output acceptance.

## Diagnostic reports

In **Settings → Diagnostic reports**, choose **Review current report** for a
one-time sample. Expand **View exact report (JSON)** to inspect the data.
**Save JSON** exports a copy to a location you choose. To send one report,
check the recipient and enable **Include this report in an email**. Select
**Open email draft** and press **Send** in your mail app. Your email address
and any signature your mail app adds will be visible to the recipient.
Closing the preview resets consent. Studio has no automatic upload queue.
If Settings cannot open, choose **Review diagnostic report** on the native
recovery screen. Opening a draft there also requires an explicit action.

**Keep recent reports on this PC** defaults to off. Enabling it saves the
latest performance sample and most recent interface failure or unexpected
Remote Play interruption in
`%LOCALAPPDATA%\AccessRelayStudio\Diagnostics\diagnostic-reports.json`.
Turning it off cancels pending collection and deletes that file. Exports and
drafts you already created remain under your control. A hard process exit
can prevent collection. The app never attaches crash dumps, logs, paths,
account identifiers, controller events, recordings or free-form error text.

- Version 2 adds an optional `playback` object with the number of unexpected
  interruptions and the most recent category. It distinguishes audio and
  video stalls, playback errors, lost connections, failed session checks
  and data-channel failures. It never includes console names, addresses
  or native transport messages. A rejected connection, a deliberate
  disconnect and Stop All do not count as interruptions. With local
  retention off, a manual preview can still show this session's counts.
  Version 1 reports stay readable and keep their original fields.
- First interface frame starts during desktop window construction and ends
  at a paint opportunity after the React shell loads. When entering from
  Player Home or retrying before a successful frame, it starts at that
  editor attempt. Later visits preserve the first successful reading.
  This excludes Windows activation and can precede keyboard readiness.
  Use an external observer for a launch-to-interaction measurement.
- Manual sampling spans about 1.5 seconds. With local storage enabled,
  Studio waits 20 seconds after startup or opt-in, then takes a ten-second
  sample once. A failure report uses a single observation without CPU.
- Scope identifies the host plus available WebView2 processes or just the
  host. CPU is normalized across logical processors and omitted when the
  process set changes. Private commit uses MiB. Activity during the sample
  affects these numbers. Use the benchmark harness for matched idle comparisons.

For local distribution, place one plain support email address in the ignored
`src/AccessRelayStudio/diagnostics-contact.txt` before publishing. The build
copies it beside the executable. Anyone with that build can read the address.
Remove or update the packaged copy when changing recipients. Missing or invalid
configuration leaves JSON export available. Verification profiles disable email.

## Opening and closing the editor

The main window queues startup once the XAML Loaded callback returns.
This keeps browser creation out of the layout pass. The production x64
Release publish uses ReadyToRun. Pass `-p:PublishReadyToRun=false` to
compare a normal Release publish. Both modes support dynamic add-ons.

After the user accepts a close, Studio stops output, completes or cancels
the preference import and releases the editor while the UI dispatcher
can still run. Editors using one cache each hold a shared handle on the
empty `studio-windows` file in that cache. Windows releases the handle
on exit. The file contains no data. Only the last editor waits for browser
shutdown. For an ordinary exit, Studio observes the process IDs from
[GetProcessInfos](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/winrt/microsoft_web_webview2_core/corewebview2environment#getprocessinfos)
before closing its controller. If an ID is unavailable or a wait fails
to register, Studio subscribes to the SDK exit event before closing.
Subscribing on every launch delayed the UI thread even after the
process group had exited on the test PC. In the optional trace,
`webview.observer.exited` marks the signal on a worker,
`webview.processesExited` the UI response, and `webview.released`
the SDK fallback.
The list omits Crashpad. The independent benchmark still includes it in
exit and memory totals. Only the SDK event confirms full profile release.
No profile is moved, cleared or deleted on close.

If a new browser profile closes within 1.6 seconds of its first frame,
Studio shows the closing message immediately. It gives that profile
the remaining fraction of the interval before releasing the controller.
This avoids a much longer runtime wait observed on first use. Input,
output and media cleanup proceed in parallel. The guard never delays
startup, existing profiles, or a cancellation before the first frame.
The optional trace records this time as `webview.newProfile`.

After closing its browser controller, the last editor observes browser exit
for up to 750 ms while the remaining services stop. A late exit records
`webview.release.timeout` and the browser may finish after Studio exits.
Studio never terminates a shared browser. The grace period applies only to
browser observation. Studio still waits for recording writes, output cleanup
and service shutdown. Use host exit and last helper exit to measure close
time separately from the window disappearing.

## Investigating a WebView2 exit

If the interface stops, the native recovery controls remain available. Use
**Stop all processing** if needed. After a browser exit, **Try opening the
interface again** creates a new WebView2 control. For repeated failures, check
the exception context in the local WebView2 Crashpad report. In verification
mode, also check `Diagnostics/interface.log` in the fixture directory. Dumps can
contain private data. Keep them local.

The [December 16 investigation](../../.agents/reports/2026-12-16-studio-xbox-pilot.md)
identified four access violations in the RivaTuner Statistics Server (RTSS)
window hook. For a matching `RTSSHooks64.dll` fault in `msedgewebview2.exe`,
set **Application detection level** to **None** on the WebView2 executable's
profile in RTSS. Leave Global and the game profiles unchanged. This applies to
all apps using that executable. Record the old setting first so it can be
restored. Reopen Studio after saving any work and check for new crashes.
Studio never edits RTSS preferences itself.

The [desktop benchmark](../../tools/desktop/Benchmarks/README.md) checks the
browser's exit code independently of the host. Use isolated test data for
repeat launches and keep instrumented runs separate from external timings.
