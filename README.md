<div align="center">
  <img src="src/AccessRelayStudio/DesktopUi/public/brand.png" alt="AccessRelay Studio logo" width="112" height="112" />
  <h1>AccessRelay Studio</h1>
  <p><strong>Remap your gamepad, trigger actions by voice, and stream Xbox games on Windows.</strong></p>
</div>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 10" />
  <img src="https://img.shields.io/badge/React-19-61DAFB?style=for-the-badge&logo=react&logoColor=111827" alt="React 19" />
  <img src="https://img.shields.io/badge/TypeScript-5.9-3178C6?style=for-the-badge&logo=typescript&logoColor=white" alt="TypeScript 5.9" />
  <img src="https://img.shields.io/badge/Vite-8-646CFF?style=for-the-badge&logo=vite&logoColor=white" alt="Vite 8" />
  <img src="https://img.shields.io/badge/Lua-2C2D72?style=for-the-badge&logo=lua&logoColor=white" alt="Lua" />
  <img src="https://img.shields.io/badge/GStreamer-427C46?style=for-the-badge&logo=gstreamer&logoColor=white" alt="GStreamer" />
  <img src="https://img.shields.io/badge/Rust-24292F?style=for-the-badge&logo=rust&logoColor=white" alt="Rust" />
</p>

AccessRelay Studio is a Windows accessibility app for players who want more ways to control a game. Turn a held button into a toggle, smooth out small stick movements, or trigger a recorded sequence with a spoken phrase. Each controller profile keeps its own mappings, so you can switch games without rebuilding your controls.

[Install on Windows](#install-on-windows) · [Player controls](#player-controls) · [Gallery](#gallery) · [Build from source](#development-setup) · [Marketplace](https://github.com/tuckthomas/accessrelay-marketplace)

## What is implemented

- **Controller profiles.** Connect a USB or Bluetooth gamepad, inspect live input, remap buttons, and adjust each stick independently. [Sticky buttons, tremor smoothing, and feedback](docs/controller-accessibility.md) let you tailor how a press feels and how Studio confirms it.
- **Sequences and Lua.** Record only the buttons and axes you want to replay. Edit [Lua scripts](docs/lua-scripting.md) with syntax checks, live input reads, timed output, and persistent numeric state.
- **Voice.** Map [spoken phrases or personal sounds](docs/voice-commands.md) to a short press or saved sequence. A separate [live voice processor](docs/live-voice-effects.md) offers pitch and tone controls, headphone preview, and virtual microphone output.
- **Accessible navigation.** Use [one or two switches](docs/assistive-input.md) to move through Studio. [Narration](docs/narration.md) reads controls and status changes through a selected voice and works without a microphone.
- **Capture and Remote Play.** Preview an application window or connect directly to a home Xbox. The [Remote Play player](docs/xbox-remote-play.md) has a resizable window, its own taskbar button, and full-screen controls.
- **Add-ons and training.** Install game tools from [AccessRelay Marketplace](https://github.com/tuckthomas/accessrelay-marketplace). Studio supplies capture, clip review, inference, and the [training workspace](docs/vision-model-workflow.md). Each add-on supplies its game profiles and detection rules.
- **Assistant access.** The optional [MCP bridge](docs/mcp-assistant.md) lets a compatible client inspect redacted status, propose controller edits for review, and rehearse Lua against simulated input.

## Privacy and control

Profiles, script files, voice references, and saved clips live on the PC. The installed interface runs from bundled files in WebView2. It needs no local web server or JavaScript development tools.

- Opening a page leaves capture, microphone processing, and controller output off until you start them. Switching pages can leave an active session running.
- Watching a preview does not save a gameplay clip. Use **Record training clip** or **Record diagnostics** when you want a recording.
- Xbox sign-in and streaming, release checks, Marketplace downloads, and optional model downloads use the network.
- [Implementation add-ons](docs/installed-game-plugins.md) run with your Windows permissions. Review the publisher and source before installing one.

## Architecture

```mermaid
flowchart LR
    ui["React UI in WebView2"] <--> host["WinUI desktop host"]
    host <--> engine["Controller profiles and Lua"]
    host <--> runtime["Windows runtime"]
    input["Gamepad and microphone"] --> runtime
    video["Window or Xbox stream"] --> runtime
    runtime <--> engine
    runtime <--> plugin["Installed add-on"]
    runtime --> output["Controller and audio output"]
```

| Area | Software | Responsibility |
| --- | --- | --- |
| Desktop | WinUI 3, WebView2, React 19, TypeScript, Vite | Window management, accessible controls, profile editors, and the dashboard |
| Input | C#, .NET 10, Lua | Polling, mapping, sequence execution, and output scheduling |
| Video | Windows capture, GStreamer, Direct3D, ONNX Runtime | Remote Play, previews, frame processing, and local inference |
| Audio | WASAPI, System.Speech | Microphone capture, effects, voice commands, and playback |
| Virtual devices | Rust, USB/IP | Xbox-compatible controller and virtual microphone output |

The [desktop architecture guide](docs/desktop-architecture.md) explains how the host sends commands and status updates while the runtime handles time-sensitive input, audio, and video.

## Requirements

| To use | You need |
| --- | --- |
| Studio | Windows 10 version 2004 or later, or Windows 11, on x64 |
| Direct Xbox Remote Play | A network connection, a configured home console, and the GStreamer runtime offered by Setup |
| Virtual controller or microphone | The [virtual device driver](docs/virtual-devices.md) and administrator approval for its initial installation. A virtual microphone also needs an authorized USB identity. |
| Optional voice conversion | [Local voice models](docs/voice-models.md) for reference voices or music removal |

## Install on Windows

1. Follow the [Windows setup guide](docs/windows-setup.md). Extract the complete setup folder and run `AccessRelayStudioSetup.exe`. Keep **Include Xbox Remote Play** selected if you plan to stream from a console.
2. Choose **Install**, then **Open Studio**. Setup supplies WebView2 and the Visual C++ runtime if needed.
3. Open **Controller** to choose a profile, or **Capture** to preview a source. For game-specific features, open **Add-Ons**, review the listing, and choose **Install**.

Public builds check for [Windows releases](https://github.com/tuckthomas/accessrelay-studio/releases) while idle and apply signed updates after Studio closes. Check **Settings → Studio updates** for progress. Add-on updates require a separate choice under **Add-Ons**. See [update recovery](docs/windows-updates.md) and [add-on version handling](docs/marketplace.md).

## Development setup

Use Windows 11 x64, the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), PowerShell 7.5 or later, Node.js 24, and pnpm 11. Run the commands from the repository root. Building the optional [virtual device helpers](docs/virtual-devices.md) also requires Rust, the MSVC toolchain, and Windows SDK signing tools.

### Update an enrolled Local installation

```powershell
./scripts/Publish-Beta.ps1 -Local
./scripts/Publish-Beta.ps1 -VerifyLocal
```

The Local channel uses the full working tree, including staged, unstaged, and new non-ignored files. Ordinary Studio builds also check the enrolled installation and refresh stale files. The publisher stages the build before closing Studio, preserves profiles, add-ons, shortcuts, and newer .NET runtime patches, then verifies the installed files. An unchanged installation stays open. Use `-Local -Rebuild` after a toolchain change.

To enroll an existing beta, run `./scripts/Set-StudioDevelopment.ps1 -Directory <existing-beta-directory> -Action Local` once from its source checkout. Use `-Action Disable` to return to public updates.

### Build without Local enrollment

```powershell
./scripts/Build-DesktopUi.ps1
dotnet publish ./src/AccessRelayStudio/AccessRelayStudio.csproj -c Release -o ./artifacts/Run
./artifacts/Run/AccessRelayStudio.exe
```

For distribution, follow the [offline packaging guide](docs/windows-setup.md#build-the-offline-package). The [desktop measurement kit](tools/desktop/Benchmarks/MeasurementKit.md) covers startup and playback comparisons.

## Verification

The ownership checks use Python 3. Run the UI tests after installing the desktop dependencies.

```powershell
python tools/architecture/check_game_ownership.py
python -m unittest discover -s tools/architecture -p test_game_ownership.py
dotnet run --project src/AccessRelayStudio/Verification -c Release
dotnet run --project src/AccessRelayStudio/Verification -c Release -- --lua-conversion
pnpm --dir src/AccessRelayStudio/DesktopUi install --frozen-lockfile
pnpm --dir src/AccessRelayStudio/DesktopUi test
```

## Player controls

| Task | Where to go |
| --- | --- |
| Stop active processing | Press **F9** for **Stop All**, or use the active controls on **Dashboard**. |
| Navigate with a switch | Configure **Settings → Switch navigation**, then press **F8** to start or stop scanning. |
| Adjust a held input | Open **Controller → Accessibility → Sticky buttons** and select the controls to toggle. |
| Route processed speech | Start virtual microphone output in **Voice**, then select **AccessRelay Virtual Microphone** in the receiving app. |
| Manage the Xbox player | Open the upper-left grip and choose **…** for **Full screen** or **Show boundary boxes**. Closing the player disconnects Remote Play and leaves Studio open. |

## Gallery

These are Studio’s desktop previews with sample profiles, devices, and resource readings. Select a screenshot to see it at full size.

| Dashboard | Voice commands |
| --- | --- |
| [![Dark dashboard with controller, capture, and voice controls above resource usage charts](docs/images/dashboard.png)](docs/images/dashboard.png) | [![Voice command settings with sample phrases mapped to gamepad buttons](docs/images/voice-commands.png)](docs/images/voice-commands.png) |

| Button mapping | Controller accessibility |
| --- | --- |
| [![Controller diagram and mapping options for the large right paddle](docs/images/button-mapping.png)](docs/images/button-mapping.png) | [![Sticky button switches grouped by D-pad, face buttons, triggers, and sticks](docs/images/sticky-buttons.png)](docs/images/sticky-buttons.png) |

## Repository layout

```text
src/AccessRelayStudio/              Desktop host and shared C# source
  DesktopUi/                        React screens, components, and UI tests
  Input/  Output/  Audio/           Controller and audio processing
  RemotePlay/  Vision/              Streaming, capture, inference, and recording
  Verification/                     Portable engine checks
  WindowsVerification/              Windows integration checks
src/AccessRelayStudio.Engine/       Portable engine and plugin contracts
src/AccessRelayStudio.Runtime/      Windows runtime project
src/AccessRelayStudio.Application/  Assistant sessions, drafts, and offline jobs
src/AccessRelayStudio.Mcp/          Local assistant bridge
scripts/                            Build, setup, and Local publishing scripts
tools/                              Verification, packaging, and benchmarks
docs/                               User guides and architecture notes
```

## Current limitations

- The desktop app targets Windows x64. The browser design preview uses sample data and cannot operate devices.
- Direct Xbox capture can use GPU color conversion or fall back to the CPU. Model inference has its own **CPU** and **CUDA** settings. CUDA inference requires compatible dependencies and a validated model.
- A fresh installation includes no game implementation. Contribute game-specific tools to [Marketplace](https://github.com/tuckthomas/accessrelay-marketplace). Studio defines the [controller pack format](docs/game-packs.md) and [plugin compatibility rules](docs/installed-game-plugins.md).

## License

Studio’s original source uses the [BSD Zero Clause License](LICENSE) (`0BSD`). See [third-party notices](THIRD-PARTY-NOTICES.md) for dependencies and assets. Optional model weights carry their own terms.
