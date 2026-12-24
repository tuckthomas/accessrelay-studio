# Install AccessRelay Studio on Windows

## Download an installer

Each [Studio release](https://github.com/tuckthomas/accessrelay-studio/releases) that includes installers has two. They install the same files, for the current Windows user, on Windows 10 version 2004 or later and Windows 11 x64.

| File | Use it when |
| --- | --- |
| **AccessRelayStudio-Setup-win-x64.exe** | You are installing on your own PC. It adds Microsoft Visual C++ and WebView2 if they are missing, and can download GStreamer for Xbox Remote Play. |
| **AccessRelayStudio-Setup-win-x64.msi** | You deploy software with MSI packages. Install the [Visual C++ x64 runtime](https://aka.ms/vc14/vc_redist.x64.exe) first. For Xbox Remote Play, also run `RemotePlay\Install-XboxRemotePlay.ps1` from the installation folder as administrator. |

The installers have no Windows publisher signature yet, so Windows may show **Windows protected your PC**. If you downloaded the file from the release page above, choose **More info**, then **Run anyway**.

- Studio goes into `%LOCALAPPDATA%\Programs\AccessRelay Studio\App` and the Start menu. [Automatic updates](windows-updates.md) then work as usual.
- Close Studio before you run an installer. A newer installer replaces the app in place and keeps add-ons, recordings and settings. An older one leaves a newer Studio alone.
- Uninstall from **Windows Settings → Apps**. Add-ons, recordings, downloaded models and settings in the installation folder stay there. Delete the folder if you no longer want them. Shared runtimes stay installed.
- Copies extracted from the ZIP or installed with the offline package below are separate. The installers do not move their add-ons or settings from inside those folders.
- For an unattended EXE installation, use `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`. Add `/MERGETASKS="!remoteplay"` to skip GStreamer.

## Use the offline package

The offline package is a folder that also carries the runtimes, for PCs without a network connection. Release maintainers [build it separately](#build-the-offline-package). Extract the entire setup folder to a local drive. Open **AccessRelayStudioSetup.exe**. Choose **Install**. The installer uses the .NET Framework included in Windows 10 version 2004 and later and Windows 11 on x64. Studio includes its own .NET 10 and Windows App SDK files. No developer SDK, Node.js or PowerShell setup is required to open Studio.

- Setup installs [Microsoft Edge WebView2](https://developer.microsoft.com/en-us/microsoft-edge/webview2/) and [Microsoft Visual C++](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist) if needed. Keep the files beside the setup program. Setup checks the packaged files before using them.
- Keep **Include Xbox Remote Play** selected for direct console playback. This installs the complete x64 [GStreamer runtime](https://gstreamer.freedesktop.org/download/) if needed. You can leave it unchecked for the editor alone. Xbox sign-in and console streaming need a network connection.
- Windows may ask for administrator approval for a runtime. Setup never enrolls an Xbox preview, changes sign-in settings, restarts Windows or installs a device driver. A component may need a restart before it is ready.
- Choose **Open Studio** or open it from Start. Use Tab to move, Space to toggle an option and Enter to activate the focused button. Alt+X selects Remote Play and Alt+I installs.

## Installation location

The offline package installs Studio for the current Windows user in a versioned directory under `%LOCALAPPDATA%\Programs\AccessRelay Studio`. The Start menu shortcut targets that copy. Older installations remain intact. The app uses the same local profile folders as earlier releases. Do not open two releases against the same profile while editing it.

The clean package omits local support addresses, microphone USB identity, personal profiles, model weights, optional GPU dependencies and installed Marketplace add-ons. Reinstall desired add-ons from Marketplace. To use a virtual controller or microphone, complete the separate signed driver setup in Settings. A virtual microphone also requires an authorized USB identity. Direct Xbox playback does not require a virtual controller.

## Automatic updates

Starting with 1.9.0-beta.54, the full Windows publish includes a separate updater. It installs signed releases in the same directory after a normal close. Your existing shortcut keeps working even when its folder name includes an earlier version. Use **Settings → About this Studio** to confirm the running build. See [update checks, recovery and release signing](windows-updates.md).

## Recovery

If setup is cancelled, any prerequisites already installed remain available. To retry, open the same installer. If it reports a mismatched file, extract the complete package to a new directory. If the editor cannot load WebView2, the recovery window links to Microsoft and keeps Retry and Stop available. To remove this copy of Studio, close Studio, remove the matching version folder and remove its Start menu shortcut if it still points there. Keep shared runtimes and profile folders for other applications or versions.

## Build the offline package

These steps are for release maintainers. Use a new output directory, PowerShell 7.5 and the Studio build prerequisites. The first packaging run downloads Microsoft installers and the pinned GStreamer MSI into the chosen cache. Subsequent runs can reuse it offline by omitting `-DownloadPrerequisites`.

```powershell
./scripts/Build-DesktopUi.ps1
dotnet publish ./src/AccessRelayStudio/AccessRelayStudio.csproj -c Release -r win-x64 --self-contained true -o ./artifacts/FreshStudio
./scripts/New-WindowsSetup.ps1 -Release ./artifacts/FreshStudio -Prerequisites ./artifacts/WindowsDependencies -OutputDirectory ./artifacts/Setup-x64 -DownloadPrerequisites
```

Keep the output folder together. The Microsoft installers must be signed by Microsoft and GStreamer must match the pinned SHA-256. The setup program carries the hashes of its payload and prerequisites. This is a local build. A Windows publisher signature on Studio or its setup program requires a separate signing step. Microsoft's [WebView2 distribution guide](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution) describes the per-machine and per-user runtime checks.

For clean-machine acceptance, use an x64 Windows account without the development checkout, Node, pnpm, the .NET SDK or preinstalled GStreamer. Record the Windows build, whether WebView2 and Visual C++ were present, any administrator or restart request, and whether Home opens from the Start menu after setup. Check cancellation and retry, then direct playback with the optional runtime. Keep the results separate from developer-machine builds.
