<div align="center">
  <img src="src/AccessRelayStudio/DesktopUi/public/brand.png" alt="AccessRelay Studio logo" width="112" height="112" />
  <h1>AccessRelay Studio</h1>
  <p><strong>Play your way on Windows and Xbox. Reshape and script your controller, act by voice, stream your console, and add game tools that read the screen and time your inputs.</strong></p>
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

AccessRelay Studio is a Windows accessibility app for players who want more ways to control a game. Turn a held button into a toggle, smooth out small stick movements, share the controls with a second player, or run a whole sequence from one button, spoken phrase or personal sound. Studio can also change how you sound, record your games, and play your Xbox in its own window.

Add-ons from [AccessRelay Marketplace](https://github.com/tuckthomas/accessrelay-marketplace) take it further. A game add-on can follow what is happening on screen, time a controller input to it, read the result and adjust the next attempt. It brings its own pages, controller scripts and training tools into Studio.

[What it can do](#what-it-can-do) · [Install on Windows](#install-on-windows) · [Player controls](#player-controls) · [Gallery](#gallery) · [Build from source](#development-setup) · [Marketplace](https://github.com/tuckthomas/accessrelay-marketplace)

## What it can do

These features are in the public beta, except the [newer work](#on-main-not-released-yet) at the end of this section.

### Control games your way

- **Remap and tune.** Keep a [controller profile](docs/controller/controller-accessibility.md) for each game or setup, with its own button mapping and separate settings for each stick.
- **Play on Xbox or PC.** Send your input to a console over Remote Play, or to PC games through a [virtual controller](docs/setup/virtual-devices.md).
- **Reduce the physical effort.** Sticky buttons turn a hold into a press. Tremor smoothing steadies each stick. Sounds and controller pulses confirm changes without looking.
- **Play together.** [Co-pilot](docs/controller/controller-accessibility.md#co-pilot-controllers) merges two controllers and lets you choose who owns each button, trigger and stick.
- **Automate sequences.** Record the buttons and sticks you want to replay, or write [Lua scripts](docs/controller/lua-scripting.md) that read live input, keep state between presses and time each output.
- **Use Studio without a mouse.** Move through it with [one or two switches](docs/controller/assistive-input.md), and have [narration](docs/voice/narration.md) read controls and status changes aloud.

### Use and change your voice

- **Voice commands.** Map [spoken phrases or personal sounds](docs/voice/voice-commands.md) to a button press or script. Recognition runs on your PC.
- **Live voice effects.** Shape [pitch, timbre, EQ, cleanup, modulation and space](docs/voice/live-voice-effects.md), or begin with a preset such as Deep, Radio or Robot. Play the result in your headphones or send it to your Xbox through Studio’s player. Sending it to other apps needs the [virtual microphone](#current-limitations).
- **AI voices.** Remove background music from reference clips offline with built-in MRX. Download [voice models](docs/voice/voice-models.md) in Studio and speak with a reference voice. [Build one from recordings](docs/voice/recorded-voices.md): Studio finds each speaker and keeps the clearest speech. Use your own voice or one you have permission to use.

### Play, capture and record

- **Xbox Remote Play.** Connect [directly to your console](docs/remote-play/xbox-remote-play.md) in a native player, with choices for resolution up to 1440p, frame rate and decoder, plus live stream statistics.
- **Game library.** See your Xbox and PC games together and start them from Studio. PC games come from Steam, Epic Games, Xbox and folders you add.
- **Whole-game recording.** [Save a full game](docs/vision/game-recordings.md) from an Xbox stream or a PC window, with a matching log of your controller input. Xbox video is saved as it arrives, without encoding it again. Recordings have no sound.

### Add tools for a game

- **Assistance that watches the screen.** An add-on can detect on-screen cues and players, predict the right moment and time a controller input. It can read the game's feedback and tune the timing between attempts.
- **Controls inside the player.** Switch add-on profiles and settings, show detection outlines, and see timing messages without leaving the game.
- **Train your own models.** Record and review clips, then train and check a vision model in the [training workspace](docs/vision/vision-model-workflow.md).
- **Build an add-on.** Studio shares its capture, inference, controller output and interface components through the [plugin contract](docs/extensions/installed-game-plugins.md). A simple [Lua pack](docs/extensions/game-packs.md) needs no compiled code.

See the [Marketplace README](https://github.com/tuckthomas/accessrelay-marketplace) for the games it covers and what each tool does.

### Connect your own AI assistant

The optional [MCP bridge](docs/extensions/mcp-assistant.md) lets a compatible assistant read redacted status, propose controller changes, rehearse Lua against simulated input, and check datasets or run training experiments. Access is off until you allow it. You review each controller change before it applies.

### On main, not released yet

These are newer than the public **1.9.0-beta.63** release. You can use them now by [building from source](#development-setup). They have passed automated checks, but most have not been tried with real controllers or in real play.

- **Automatic switching between PC and Xbox.** The controller and scripts start without waiting for a console. Input moves to the Xbox when one connects and returns to the PC when it leaves.
- **More controllers.** Studio recognizes PlayStation, Nintendo Switch and most other USB and Bluetooth gamepads, and reads back paddles directly when the controller reports them. It can start automatically and hide the original controller from games. See [supported controllers](docs/controller/controller-accessibility.md#supported-controllers).
- **Voice training.** [Train a model of a voice](docs/voice/voice-training.md) from its recordings on your own NVIDIA graphics card, then speak with it live.
- **Overlays on other players.** Use the add-on menu, outlines and messages [over any window you capture](docs/remote-play/xbox-remote-play.md#overlays-on-other-players), such as the Xbox app or a browser.
- **Notification center.** Messages from Studio and add-ons stay under one bell. Choose whether they also appear over the game or as Windows notifications.
- **Stream tuning with AI.** A connected assistant can compare your recent connections and [suggest streaming settings](docs/extensions/mcp-assistant.md#tune-settings). You apply, discard or undo them.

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

The [desktop architecture guide](docs/development/desktop-architecture.md) explains how the host sends commands and status updates while the runtime handles time-sensitive input, audio, and video.

## Requirements

| To use | You need |
| --- | --- |
| Studio | Windows 10 version 2004 or later, or Windows 11, on x64 |
| Direct Xbox Remote Play | A network connection, a configured home console, and the GStreamer runtime offered by Setup |
| Virtual controller or microphone | The [virtual device driver](docs/setup/virtual-devices.md) and administrator approval for its initial installation. A virtual microphone also needs an authorized USB identity. |
| AI voices | [Voice models](docs/voice/voice-models.md) downloaded in Studio, and a graphics driver with Vulkan |
| Voice training, from source for now | An NVIDIA card with at least 6 GB of memory and about 6.8 GB of disk space. RTX 50 cards are [not supported yet](docs/voice/voice-training.md#requirements). |
| Hiding the original controller, from source for now | The HidHide driver |

## Install on Windows

1. Download **AccessRelayStudio-Setup-win-x64.exe** from the newest [release](https://github.com/tuckthomas/accessrelay-studio/releases) that has it and run it. Keep the **Xbox Remote Play** option selected if you plan to stream from a console. The [Windows setup guide](docs/setup/windows-setup.md) covers the MSI, Windows warnings and removal.
2. Choose **Install**, then open Studio. Setup supplies WebView2 and the Visual C++ runtime if needed.
3. Open **Controller** to choose a profile, or **Capture** to preview a source. For game-specific features, open **Marketplace**, review the listing, and choose **Install**. Installed add-ons appear under **Add-ons**.

Public builds check for [Windows releases](https://github.com/tuckthomas/accessrelay-studio/releases) while idle and apply signed updates after Studio closes. Check **Settings → Updates and about** for progress. Add-on updates require a separate choice in **Marketplace**. See [update recovery](docs/setup/windows-updates.md) and [add-on version handling](docs/extensions/marketplace.md).

## Development setup

Use Windows 11 x64, the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), PowerShell 7.5 or later, Node.js 24, and pnpm 11. Run the commands from the repository root. Building the optional [virtual device helpers](docs/setup/virtual-devices.md) also requires Rust, the MSVC toolchain, and Windows SDK signing tools.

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

For distribution, follow the [offline packaging guide](docs/setup/windows-setup.md#build-the-offline-package). The [desktop measurement kit](tools/desktop/Benchmarks/MeasurementKit.md) covers startup and playback comparisons.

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
| Talk through your Xbox | Choose **Xbox player** in **Voice**, then select **Send voice to Xbox**. |
| Route processed speech to another app | Start virtual microphone output in **Voice**, then select **AccessRelay Virtual Microphone** in the receiving app. |
| Manage the Xbox player | Open the upper-left grip and choose **…** for **Full screen** or **Show boundary boxes**. Closing the player disconnects Remote Play and leaves Studio open. |

## Gallery

These are Studio’s desktop previews with sample profiles, devices, games, and resource readings. They show the current code on main, so some controls are newer than the public release. Select a screenshot to see it at full size.

| Dashboard | Voice commands |
| --- | --- |
| [![Dark dashboard with Library, Add-ons and Marketplace in the sidebar, and controller, capture and voice controls above resource usage charts](docs/images/dashboard.png)](docs/images/dashboard.png) | [![Voice command settings with sample phrases mapped to gamepad buttons](docs/images/voice-commands.png)](docs/images/voice-commands.png) |

| Button mapping | Controller accessibility |
| --- | --- |
| [![Controller diagram and mapping options for the large right paddle](docs/images/button-mapping.png)](docs/images/button-mapping.png) | [![Sticky button switches grouped by D-pad, face buttons, triggers, and sticks](docs/images/sticky-buttons.png)](docs/images/sticky-buttons.png) |

| Live voice | Game library |
| --- | --- |
| [![Live voice page with microphone and output choices above preset, pitch and timbre controls](docs/images/live-voice.png)](docs/images/live-voice.png) | [![Library page with sample Xbox and PC games, each with a Play button](docs/images/library.png)](docs/images/library.png) |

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
docs/                               Guides by topic, indexed in docs/README.md
```

## Current limitations

- The desktop app targets Windows x64. The browser design preview uses sample data and cannot operate devices.
- Direct Xbox capture can use GPU color conversion or fall back to the CPU. Model inference has its own **CPU** and **CUDA** settings. CUDA inference requires compatible dependencies and a validated model.
- The virtual microphone needs a USB identity that public builds do not include, so they offer headphone preview and the Xbox player only. See [virtual devices](docs/setup/virtual-devices.md#virtual-microphone-usb-identity).
- Some publishers ban accounts for scripted or automated input, and may make no exception for accessibility. Check a game's rules before using scripts or timing assistance, especially online.
- A fresh installation includes no game implementation. Contribute game-specific tools to [Marketplace](https://github.com/tuckthomas/accessrelay-marketplace). Studio defines the [controller pack format](docs/extensions/game-packs.md) and [plugin compatibility rules](docs/extensions/installed-game-plugins.md).

## License

Studio’s original source uses the [BSD Zero Clause License](LICENSE) (`0BSD`). See [third-party notices](THIRD-PARTY-NOTICES.md) for dependencies and assets. The bundled [MRX model](src/AccessRelayStudio/Audio/DialogueSeparation/) uses MIT. Optional model weights carry their own terms.
