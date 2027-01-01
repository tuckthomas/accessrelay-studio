# Stable and Experimental

Stable is the current enrolled Studio installation. Its normal publisher remains `scripts/Publish-Beta.ps1 -Local` in the enrolled checkout. The existing desktop and taskbar shortcuts continue to point there.

Experimental belongs to the separate Rust migration worktree. All paths below are relative to that Studio checkout on M. Do not enroll Experimental, redirect either shortcut or copy one installation over the other. Close one build before opening the other because Windows devices and drivers are shared. Experimental checks for a running Studio before initialization, including when launched with isolated verification data. That option still uses physical device readers. The enrolled Stable executable is unchanged, so close Experimental before starting Stable.

## Before publishing

The following read-only preflight is available when verification is permitted.

```powershell
pwsh -NoProfile -File scripts/Publish-Experimental.ps1 -Preflight
```

It inspects channel boundaries, local source files, declarations, model file sizes, driver inputs, media ABI numbers, microphone protocol and runtime pins. It does not launch Studio, invoke the compiler, restore packages, hash model weights, create directories or exercise devices. A clean preflight still leaves the toolchain, package contents and runtime behavior unverified.

A real publish requires x64 Windows, PowerShell 7.5, Git, the .NET 10 Windows desktop and WinUI toolchain, Node with pnpm, Cargo with the x86-64 MSVC target and Windows SDK signing tools. Use the complete working tree with pinned model and driver files. Publishing runs the virtual-device tests and performs CPU-intensive compilation. Wait until that work is explicitly permitted and the active Autopilot session has ended.

```powershell
pwsh -NoProfile -File scripts/Publish-Experimental.ps1
```

Launch `artifacts/Experimental/App/AccessRelayStudio.exe` directly. The title identifies Experimental. The publisher never stops, restarts or enrolls Studio. It refuses to activate over an active Studio or Experimental helper. The installed Experimental app holds a read lease on `publish.lock` until exit. The publisher needs exclusive access. Developer outputs outside this installation have no lease requirement.

## Package contents

| Area | Shipped with Experimental | Separate setup |
| --- | --- | --- |
| Engine | `AccessRelay.MediaEngine.dll`, SDL3, the managed desktop, SQLite, UI and viewer assets, MCP bridge and notices | Installed game packs and the corresponding native vision providers |
| Speech and captions | `accessrelay_speech_host.exe`, speaker segmentation and embedding models, dialogue separation model, offline dataset worker, Sherpa 2.0.4 with its CPU runtime under `SpeakerHost`, and voice training scripts | Downloaded speech and conversion models and audio.cpp under `NeuralVoice`, training environment and optional neural narration packs |
| Vision | ONNX Runtime 1.31.1 and the matching CUDA and shared provider libraries beside Studio | GPU driver, compatible CUDA runtime and selected model packs |
| Device output | Freshly built virtual Xbox and V2 virtual microphone helpers, pinned USB/IP files and the controller isolation package | Device and driver setup, plus a separately configured USB identity for the microphone |
| Recording | Native capture and recording integration | Compatible GStreamer installation for recording routes that require it |

Only the Experimental media target selects the Cargo feature `experimental-speech-host`. It builds the DLL and executable together in staging and compares each published file with that invocation's output. It leaves the checked-in DLL untouched. The Experimental resolver accepts the installed media DLL only. A missing or unloadable engine fails closed. Stable retains its managed voice host. Experimental keeps the separate managed speaker executable for offline voice dataset preparation. Studio's updater is excluded and automatic Studio updates are disabled.

The optional `Narration` pack supplies its own CPU libraries, language files, voices and licenses. Existing packs are checked against the matching speaker runtime before replacement. See [native speech](rust-speech.md), [captions](rust-captions.md) and [audio and the microphone protocol](rust-audio.md). A clean publish does not manufacture a USB identity or use Stable's configuration. Microphone output remains unavailable until a valid identity is configured in `App/VirtualMicrophone`.

## Updates and data

- `artifacts/Experimental/Data` holds the independent desktop data root, including preferences, profiles, installed game packs, cache, history and default recording folders. Keep both this directory and the worktree. Experimental uses a separate Windows vault entry for Xbox. Sign in independently. Renewing or clearing that entry leaves Stable’s login intact. Never transfer account tokens or driver recovery files from Stable.
- Experimental stores temporary RTMO archives, import audio, model timing clips, cached plugin images and Marketplace covers under its data root. It leaves the OS temp settings of launched games unchanged.
- The publisher owns one `staging` directory for compiler, device and temporary outputs. The reusable dependency cache lives in `cache`. There are no per-version publish trees. The two source-local UI dependency directories and generated desktop bundle follow the existing pnpm workflow.
- Before activation the publisher checks the product, source version, referenced UI assets, notices, model and driver files, native dependencies and hashes against the selected builds and packages. It refuses to activate if working-tree inputs changed during the publish.
- An update renames the previous App, activates the staged directory and moves existing Experimental-only optional resources across without overwriting them. These include local models, narration, CUDA, GStreamer, training files, diagnostics and private configuration. A failed transfer rolls the application back. An interrupted rename or transfer is recovered at the next publish. Unexpected links or destination conflicts stop replacement for inspection.
- Only publisher-owned scratch output and a verified, retired Experimental app are eligible for cleanup. Neither the enrolled installation nor the sibling Data directory is a cleanup target.

## Validation status

The packaging changes are source-only. Run preflight, clean installation, update, rollback, interrupted replacement, missing runtime, version mismatch and concurrent-launch checks when authorized. Verify both channels retain their own profiles and only one live writer controls each device before enabling Experimental output.
