# AccessRelay Studio

AccessRelay Studio is an installable Windows accessibility app for adaptive controller input, gameplay capture and local voice processing. Its interface uses bundled React/TypeScript/CSS inside WebView2. Controller polling, release scheduling, capture, inference and audio processing stay in the C# engine. The installed app needs no web server, Node.js, pnpm or cloud hosting.

The [desktop architecture](docs/desktop-architecture.md) separates the portable engine,
Windows workers and React/WinUI presentation into projects with enforced dependency
boundaries. WinUI supplies the small native shell; React owns the application screens.

## What Studio provides

- **Adaptive input** supports Windows gamepads over USB or Bluetooth, live control feedback, configurable bindings, and a recorder that can include or ignore individual controls and axes. Optional [sticky buttons and tremor smoothing](docs/controller-accessibility.md) are saved with each controller setup.
- **Lua scripts** add programmable controller logic with live input reads, timed output, persistent numeric state, a source editor, and syntax checks. [Controller API and examples](docs/lua-scripting.md)
- **[Add-Ons](docs/marketplace.md)** browses and installs packages from [AccessRelay Marketplace](https://github.com/tuckthomas/accessrelay-marketplace). Each game supplies its own profiles, controls, presets, scripts, models and training workflow. A fresh Studio install includes no game implementation.
- **[Capture](docs/xbox-remote-play.md)** previews a window or a direct Xbox Remote Play session. Capture, controller output and recording start separately. **[Model Training](docs/vision-model-workflow.md)** hosts the selected add-on’s recording, review and training tools. Studio provides capture, inference, timing checks and diagnostics.
- **Voice access** offers pitch and tone effects, headphone preview, waveform trimming, and optional local reference-voice models and dialogue isolation. [Local voice commands](docs/voice-commands.md) add opt-in Windows phrase recognition and personalized sound templates for bounded controller presses or existing sequences.
- **[Studio narration](docs/narration.md)** reads controls and status changes on request. Choose an installed Windows voice, add local English voices or use a saved voice reference. Narration starts off and uses no microphone.
- **Dashboard** gives a concise view of active processing and entry points to each task. Controller setups and voice profiles are selected within their own pages; **Stop All** remains available throughout the app.
- **Assistant access (MCP)** is opt-in under Settings. Compatible clients can inspect redacted status, propose reviewed controller changes, rehearse the actual Lua engine and run bounded local dataset/experiment jobs. [Setup, permissions and limits](docs/mcp-assistant.md)

## Install on Windows

Use the [offline Windows x64 setup](docs/windows-setup.md) to install the desktop app without developer tools. [Switch access and Narrator](docs/assistive-input.md) describes how to move through Studio and recover focus.

### Updates

- **Studio** checks [Windows releases](https://github.com/tuckthomas/accessrelay-studio/releases) while idle. It downloads a signed update in the background and applies it after you close Studio. Check progress under **Settings → Studio updates**. The first build with this updater is **1.9.0-beta.54**.
- **Add-ons** require your approval. Choose **Review updates** when Studio notifies you, or open **Add-Ons**. Update one add-on or select several. Choosing **Later** keeps your current versions. If Studio is busy or offline, it will retry the check.

See [Windows update and recovery instructions](docs/windows-updates.md) and [add-on version handling](docs/marketplace.md).

## Build on Windows

Use Windows 11 x64 with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), PowerShell 7.5+, Node.js 24 or newer supported by Vite, and pnpm 11. These frontend development tools are only needed on the build machine.

### Update an enrolled Local installation

Run these commands from the enrolled working tree. Studio reopens through the existing taskbar shortcut if it was running and application files changed.

```powershell
./scripts/Publish-Beta.ps1 -Local
./scripts/Publish-Beta.ps1 -VerifyLocal
```

The Local channel binds this Windows account and PC to one checkout and installation. An ordinary Studio `dotnet build`, `dotnet publish`, desktop UI or viewer `pnpm build`, or beta publish also checks the installation and refreshes it when stale. The publisher hashes tracked and non-ignored new files on disk, including staged and unstaged edits. It rebuilds the UI, viewer, native app, updater and assistant bridge. Configured [virtual device helpers](docs/virtual-devices.md) also rebuild with Rust and the Windows SDK.

Concurrent builds wait for each other. If the working tree changes during compilation, Studio discards the staged output and retries up to twice. It checks the compiler's source hashes and every deployed file. A wrong checkout, alternate installation, missing asset or hash mismatch fails the build. The last successful file hashes are in the ignored `artifacts/LocalStudio/installed.json`. An unchanged, verified installation stays open. Use `-Local -Rebuild` to force a fresh publish after a toolchain change.

The publisher stages the full build before asking Studio to close normally. It preserves local data, add-ons, private settings and newer .NET runtime patches. If Studio cannot close or the build fails, resolve the error and run the same command again. Verification is read-only. CI packages, design-time builds and playback fixtures do not update the Local installation.

To enroll an existing beta once, run `./scripts/Set-StudioDevelopment.ps1 -Directory <existing-beta-directory> -Action Local` from the checkout that should supply builds. The same script with `-Action Disable` returns that installation to public releases.

### Build without Local enrollment

On a machine without an enrolled Local beta, build and open the complete output folder from the repository root.

```powershell
./scripts/Build-DesktopUi.ps1
dotnet publish .\src\AccessRelayStudio\AccessRelayStudio.csproj -c Release -o .\artifacts\Run
.\artifacts\Run\AccessRelayStudio.exe
```

To build an offline installer from a fresh Release folder, see [packaging for Windows](docs/windows-setup.md#build-the-offline-package). The [separate measurement kit](tools/desktop/Benchmarks/MeasurementKit.md) records startup and Xbox Labs comparisons when explicitly launched.

For an initial beta installation with an optional desktop shortcut, use [Publish-Beta.ps1](scripts/Publish-Beta.ps1). It preserves installed voice assets and their links, can retain the old Run folder as a stable backup, and can point the usual Run path at the new installation. An existing Run junction is retained as a `Run-Previous-*` rollback link when switching to a versioned installation. The old target and any process using it are untouched. Close Studio before switching installations. `-DeferRunActivation` installs and creates the shortcut while leaving the old path untouched. A later `-ActivateOnly` switches the checked path without rebuilding. Optional NVIDIA DLLs can be placed in the installation's `CudaRuntime` folder for process-local lookup. CPU inference needs no CUDA initialization. Model weights and runtime dependency binaries remain outside Git.

The publisher defaults to `AccessRelayStudio-Beta/` inside the source project, with build output in `artifacts/BetaBuild/`. Both directories are Git-ignored. Installation and build paths can be overridden explicitly; neither default uses the system drive's AppData or temporary directories.

The source build includes the controller monitor, binding editor, macro recorder, built-in voice effects, and headphone preview. To add virtual Xbox output or a virtual microphone, follow the [virtual device setup](docs/virtual-devices.md) before publishing. The signed USB/IP transport requires Windows administrator approval for its initial driver installation. The app and its helpers run with standard permissions after setup.

Install [optional voice models](docs/voice-models.md) into the publish folder when you want reference-voice conversion or background music removal. Model files are downloaded or built locally on request, and inference runs on the PC.

## Use the app

1. In **Controller**, connect a gamepad and choose a setup. Map controls, record a sequence or write Lua in the same workspace. Output and sequences start only when you enable them.
2. In **Voice**, choose a microphone, voice and destination. Audition through headphones or start the virtual microphone. Create reference voices from local audio/video clips with visual trimming and optional speech cleanup.
3. Open **Capture** and choose your capture source. A basic preview works with no game package or trained model.
4. For game tools, open **Add-Ons**, review the package and choose **Install** or **Update**. Open the game card to use its profiles and trainer. Choose **Model Training** for an installed training workflow. Standalone controller packs are available under **Controller → Plugins**.
5. With virtual microphone output running, select **AccessRelay Virtual Microphone** in the receiving app. Use **Settings** for the one-time virtual device driver installation and local profile folders.

### Upgrading an existing setup

Some add-ons provide automatic feedback and guided replay only in their latest versions. Review the available updates in **Add-Ons** to enable those features. Saved profiles and recordings stay local. Keep older versions used by linked controller profiles. Retuning checks the saved version and manifest hash. A saved standalone Lua recording still plays without an installed add-on.

The desktop host uses a local command bridge and bounded status updates. Preview images use a separate intercepted local resource origin; no listening HTTP server is created. Opening or switching workspaces never starts capture, microphone processing, scripts or virtual output. Hiding preview presentation leaves explicitly started backend work running.

The source picker refreshes while Remote Play is visible and capture is stopped. It lists application windows; a browser window shows its active tab rather than each background tab. Renamed windows retain their selection, while closed sources are removed without choosing an unrelated window.

**Live viewing does not save a recording.** Start **Record training clip** to save a bounded take. The status, frame count and folder are shown separately. Review the [recording and evidence workflow](docs/vision-model-workflow.md) before using a clip for training.

The vision implementation uses the Windows GPU ONNX Runtime package, which also supplies CPU inference. Choose **CPU** or **CUDA** explicitly for vision; CUDA is the default and fails visibly if unavailable. CPU vision, capture-only observation and the existing CPU audio path do not initialize CUDA. CUDA vision requires compatible CUDA 13/cuDNN 9 dependencies for the pinned ONNX Runtime build. The scoped [experimental launcher](scripts/Start-VisionExperiment.ps1) changes dependency lookup only for its child process. Backend changes require matching validation/calibration context before automatic release can arm. Python is used by offline training/evaluation tools, not by the production vision loop.

## Contributing

Keep reusable controller, Lua, capture, inference, accessibility and UI services in Studio. Put distributable scripts, game profiles, presets, HUD recognition, feedback rules, add-on interfaces, game-specific tests and user guides in [Marketplace](https://github.com/tuckthomas/accessrelay-marketplace). See the [plugin contract and compatibility rules](docs/installed-game-plugins.md) and [controller pack format](docs/game-packs.md).

Run the ownership and compatibility checks from this repository. CI also checks the published app for packaged game assets.

```powershell
python tools/architecture/check_game_ownership.py
python -m unittest discover -s tools/architecture -p test_game_ownership.py
dotnet run --project src/AccessRelayStudio/Verification -c Release
dotnet run --project src/AccessRelayStudio/Verification -c Release -- --lua-conversion
pnpm --dir src/AccessRelayStudio/DesktopUi test
```

## License

AccessRelay Studio’s original source is available under the [BSD Zero Clause License](LICENSE), SPDX `0BSD`. It allows use, modification, and redistribution without an attribution requirement. Dependencies, controller model assets, and optional weights retain their own licenses. See the [third-party notices](THIRD-PARTY-NOTICES.md).
