# Direct Xbox Remote Play

In **Capture → Capture source**, select an open window by title or choose **Direct Xbox Remote Play** to connect to a home console. Selecting a browser window captures its active tab.

## Overlays on other players

You can keep playing in the Xbox app, a browser or any other window. Choose that window in
**Capture → Capture source** and start capture. Studio then shows the same add-on menu, boundary boxes,
pose overlay and notifications over it that its own player has. The outlines follow the window and let every
click through to the game. If another app covers the window, it covers the overlays too.

Drag the add-on button to move it. Its place is kept relative to the game window. Using the menu
takes focus from the game, and Studio returns it when you close the menu. To turn the overlays off, choose **Hide**
in the menu or clear **Show player overlays on this window** in Capture. They never appear in captures or recordings.

Controls that belong to the stream itself, such as resolution, volume and **Xbox Guide**, stay in the app you play in.
Opening the add-on menu with a controller works only in Studio's own player.

## Capture color

In **Settings → Direct Xbox Remote Play → Capture color conversion**, Automatic uses D3D12 for supported NV12 decoder surfaces after a local conversion check. Select **CPU** to convert after download. The setting takes effect on the next Xbox connection. Capture shows the conversion path selected for capture.

## Game library

**Library** lists the Xbox console games you have played, plus the games installed
on your console. It uses the Microsoft sign-in from Capture. Games you own but have
never played or installed do not appear, because the list comes from play history
and the console. Studio does not save the list to disk.

Use **All**, **Xbox** and **PC** to choose which games are shown. To add PC games,
open **Game folders** and add one or more folders. Studio recognizes Steam libraries,
Epic Games and Xbox app installs, and otherwise treats each subfolder as one game. Hold
the pointer over **Play** to see the store or program it will start. Studio saves the folder list, not the games.
After a PC game starts, choose its window in **Capture** to use Studio with it.

For Xbox games, **Play** opens the player and asks your Xbox to start the game. If another game from
your library is on screen, Studio asks first. When a game with an installed add-on
appears in the stream, Studio selects that add-on and opens its menu in the player.
**Open player** appears when Studio cannot start a game itself.

Starting a game needs **Remote features** turned on, and **Sleep** mode if the console
is off. Microsoft does not document this service for other apps and may change it.
If a start fails, the player stays open so you can start the game on your Xbox.

## Player controls

**Xbox Remote Play** has its own taskbar button with a mint play icon and
its own entry in **Alt+Tab**. Minimize Studio to keep just the player in
view, or minimize the player to work in Studio. Closing the player
disconnects the stream and leaves Studio open. Quitting Studio ends the
session and closes both windows.

Remote Play opens in a resizable window. Drag the title bar to move it, or
drag an edge or corner to resize it. The standard **Minimize**, **Maximize**
or **Restore**, and **Close** buttons stay in the upper right. Double-clicking
the title bar also maximizes or restores the window. Maximizing keeps the
title bar and taskbar available.

Press the dotted grip at the upper left of the picture. Choose **…** for
streaming options or **Xbox Guide** to press and release the Xbox button
on the remote console. Press the grip again or click the video to hide
the controls.

In **Streaming options**, choose **Full screen** or **Show boundary boxes**.
A checkmark on the box icon means outlines will appear when detection
starts. Choose **Hide boundary boxes** to turn them off.

You can also double-click the picture or press **F11** to toggle full screen.
Choose **Exit full screen** or press **Esc** with the menus closed to
return to the previous window size or maximized view.

| Input | Open controls | Move | Select | Go back |
| --- | --- | --- | --- | --- |
| Controller | View + Menu together | D-pad or left stick | A | B |
| Keyboard | F10 | Arrows or Tab | Enter or Space | Esc |

Keep the player focused. You can use the selected controller to operate
the menu before enabling game input. While the menu is open, Studio
holds game output neutral. Release the menu buttons and center the left
stick to resume. To distinguish the shortcut from a single button,
Studio can hold View or Menu for up to 90 ms. Other buttons have no
chord delay.

Under **…**, you can also mute game audio, open **Settings**,
review **Feedback** or **Disconnect**. Settings lets you adjust volume,
check stream statistics, connect or disconnect controller output,
minimize the window and choose **Stop All**. Mute affects only game
audio. The player never opens your microphone by itself. To talk through
your Xbox, start your voice in **Audio & Captions** with [Xbox player](../voice/live-voice-effects.md#send-your-voice-to-the-xbox)
as the destination. Feedback shows what would go in the report. You can save it locally or open a draft and add
a note. You choose whether to send it from your email app.

You can also drag the picture or the dotted grip to move the window.
**F9** stops processing and disconnects.

## Optional native Home preview

Launch `AccessRelayStudio.exe --native-home` to try this option.
The usual launch still opens Studio. Native Home starts with standard WinUI
buttons, a console selector and the color-conversion setting. Open Studio is
the first keyboard stop, followed by Stop All. Once signed in, let the
console list load, check the selection and choose **Connect**. Connect the
controller separately.

Open Studio starts the editor in the same process. Use **Player Home** on
Dashboard to return. The session and player still belong to the same desktop
service. Return within five seconds to reuse the editor. After that, Studio
can release the hidden WebView and recreate it on the next visit. An unsaved
draft, detached viewer, training recording, pending request or unfinished
preference import can keep it open. Playback continues during this switch.
If a connection fails, check the account and network and retry. Use Stop All
before changing controller routes. An active window
capture must stop before switching to direct Xbox playback.

Verification mode does not sign in from native Home. Keep the previous
build available for rollback while trying the preview.

## How Studio remembers your console

Player Home and **Direct Xbox Remote Play** in Capture share a
selection. When you open either signed-in view, Studio checks the current
account's consoles automatically. It reuses a successful check for up to
30 seconds. After that, Connect rechecks availability. When direct Xbox
is the saved capture source, Studio also runs this check behind the startup
icon.

The first time, Studio selects a single available console for you. With
several consoles, choose one. After you connect successfully, Studio
saves a local fingerprint of its ID. Next time it selects that same
console even if its name or list position changed. The preference contains
no names, power states or credentials. Signing out or an expired sign-in
clears it. A missing console leaves the selection blank so you can choose
a different one. Selecting a console or failing to connect leaves the
last successful preference intact.

If the player was connected when you quit Studio, the next start reconnects
it to the same console. Studio tries once and leaves controller output off.
Otherwise, choose **Connect** or **Connect Xbox** to start each session.
**Refresh consoles** checks again immediately, for example after adding
a console or restoring your network. The list shows the last successful
check time. **Cancel** stops a pending check.

## Connect on Windows

1. Enable remote features on the Xbox and use its Microsoft account. For the first run, put the Windows PC and Xbox on the same LAN and end any existing Remote Play session on the console.
2. Install [Studio for Windows](../setup/windows-setup.md) or extract the complete **AccessRelayStudio-win-x64** build. Open **Marketplace** for optional game-specific features.
3. For direct playback, run the included `RemotePlay/Install-XboxRemotePlay.ps1` from an administrator PowerShell. It installs the complete official GStreamer 1.26.10 MSVC x64 runtime after checking the publisher’s SHA-256 digest. The same script is in `scripts/` in a source checkout. Restart Studio after installation.
4. Open **Capture → Capture source → Direct Xbox Remote Play**. If asked, choose **Sign in to Xbox** and enter the displayed code on the Microsoft page opened by Studio. The console list loads automatically. Check the selected console and choose **Connect Xbox**. Studio opens its **Xbox Remote Play** window and plays audio on the default Windows device. **Show Xbox player** brings the window back while connected. Closing the player ends the session. Choose **Connect Xbox** to reopen it.
5. Choose **Start capture** for preview, recording or live analysis. Select the physical controller in Studio and choose **Connect controller** in Capture to send its inputs to the console. If you deliberately disconnect or close the player and reconnect to the same console, Studio can restore the controller output you enabled. After a lost session, Stop All, sign-out or a change of console, choose **Connect controller** again. For optional controls and calibration, open the game card in **Add-Ons** and follow its guide.
6. Stop capture and finish any recording before changing source. **Disconnect Xbox** ends the native session. **Sign out** also removes the account’s refresh credential from Windows Credential Locker. To resume window capture, select the window title under **Capture source**.

## Choose streaming settings

Open **Settings** in the Xbox player. Press **F10** or **View + Menu** to show the controls. Use the arrow keys or D-pad to move, Enter or A to choose, and Esc or B to go back. Each choice is saved on this PC and takes effect the next time you connect. Changing a preference keeps the current game connected.

| Setting | Choices | How it works |
| --- | --- | --- |
| Preferred resolution | Automatic, 720p, 1080p, 1440p | Automatic keeps the original 1920 × 1080 client display declaration and lets Xbox pick the stream size. Selecting a resolution sends matching display dimensions and an explicit request to the console. |
| Preferred frame rate | Automatic, 60 FPS | Automatic leaves the frame rate up to Xbox. The 60 FPS option requests up to 60 frames per second. |
| Video decoder | Automatic, Hardware, Software | Automatic uses the default decoder order. Hardware prefers a compatible video chip and Software prefers the CPU. Studio can fall back to another available decoder. |

Choose **Advanced settings** in the same panel if you have a problem with the stream. The defaults suit most networks.

| Advanced setting | Choices | How it works |
| --- | --- | --- |
| Stream buffer | 15, 25 (default), 40, 60 ms | How long Studio holds the picture so late or resent video packets can still arrive. Try 40 ms if the picture stutters or freezes on Wi-Fi. A longer buffer shows you the picture later, and a lost packet can hold up vision for up to the same time. Otherwise vision receives frames without waiting for the buffer. Try 15 ms only on a wired network. |
| Audio buffer | Low delay (default), Smoother | Smoother gives Windows a larger audio buffer. Try it if game audio crackles or cuts out. Sound plays slightly later. |

Resolution, frame rate and decoder default to **Automatic**. The decoder preference is independent of the color conversion setting for capture. H.264 profile negotiation stays automatic.

## Interpret the numbers

**Current stream** shows what the PC is receiving. The resolution comes from the video decoder and can differ from the preference and the TV output. The player updates the decoded frame rate, received video bitrate, H.264 profile and level, active decoder, decode latency and network round trip about once per second. A dash means the measurement is unavailable. The first bitrate reading needs two samples.

The attempt diagnostics record the decoder’s factory name. On compatible Windows GPUs, video stays in Direct3D memory for display. Starting an observation opens a separate branch for vision, preview and recording. Windows audio uses the default output device with low-latency WASAPI settings. The internal preview has its own refresh cadence.

The video offer retains H.264 Constrained Baseline Level 4.2 on payload 96 and adds Main Level 5.1 on payload 98. Studio sets no fixed video bitrate. In `Diagnostics/XboxRemotePlay.log`, compare the requested size, the H.264 formats in the answer and the decoder’s actual dimensions and stream headers. They can differ. The answer summary includes only known payload numbers and six-digit hexadecimal profile identifiers.

Run `WindowsVerification --direct-stream` to check saved preferences and session requests. Run `WindowsVerification --xbox-webrtc-loopback` to check Automatic, add `--software` for software decoding or add `--main-1440p` on a PC with NVENC for the 1440p60 sender and hardware preference. These checks use local test data without connecting to a console.

With **Automatic** color conversion, Studio probes conversion, texture access, compute and partial readback before connecting. On a compatible D3D12 NV12 stream, a predictor using runtime contract 11 can classify colors across the full image on the GPU. Studio returns four bits per pixel plus a small sample for detecting frozen video. The predictor selects regions for original BGRA detail. Studio combines overlapping requests, reads additional pixels on demand and can fetch the rest of the frame for preview or recording. This works on compatible Direct3D devices without a vendor check. The predictor receives ordinary BGRA frames when the capability check fails or when **CPU** is selected. Window capture follows its own path.

### Checking decoder buffering during play

After ten seconds of video, look for `Decoder buffering` in `Run/Diagnostics/XboxRemotePlay.log`. Studio reads the H.264 sequence parameters and counts how many later compressed pictures have arrived when a decoded picture leaves the decoder. It pairs pictures by presentation timestamp. Only the numeric fields and aggregate timing counts go into the log. This works without recording a diagnostic clip.

* A high count in `0` means pictures usually leave before the next input arrives.
* A high count in `1` and a short mean time after the next input are evidence of a one-picture delay. At 60 FPS that can account for about 16.7 ms. Check whether the stream also declares `max_num_reorder_frames=0` and `max_dec_frame_buffering=1`. The header values alone do not establish the cause.
* `2+` includes longer waits or reordering. `unmatched` counts outputs that could not be paired reliably. An unavailable or unspecified header field is unknown.

The probe leaves the stream and decoder settings unchanged. It measures the time between software callbacks and cannot isolate time spent by the hardware decoder.

### Offline decoder comparison

On an NVIDIA machine with the GStreamer encoders and decoders installed, run `dotnet run --project src/AccessRelayStudio/WindowsVerification -c Release -- --xbox-decoder-benchmark`. The benchmark replays one 240-frame H.264 test card at 2560 × 1440 and 60 FPS, with no B-frames. Each route runs three times in rotating order, dropping the first 60 samples per pass from latency statistics. Presentation timestamps pair input, decoded output and publication. The display branch uses an offscreen sink. No network, console, controller or game is involved.

| RTX 2070, GStreamer 1.26.10 | Decoder median | Input to Vision publication, median / p95 | Delivered including warmup |
| --- | ---: | ---: | ---: |
| Automatic (D3D12), full BGRA | 3.46 ms | 7.95 / 9.42 ms | 718/720 |
| D3D12, full BGRA | 3.43 ms | 7.93 / 8.93 ms | 720/720 |
| NVIDIA with `max-display-delay=0`, full BGRA | 3.47 ms | 7.96 / 9.22 ms | 720/720 |
| D3D11 with CPU conversion, full BGRA | 0.29 ms | 13.90 / 14.92 ms | 711/720 |
| Automatic (D3D12), GPU color mask | 3.40 ms | 4.89 / 6.20 ms | 705/720 |

Every route published all 540 timed frames. A decoded surface may still require synchronization before its pixels are usable. The mask measurement ends before the predictor requests detail pixels or evaluates geometry. These timings exclude live transport, display and game response. Use `--xbox-gpu-regions` to check the mask, exact pixels, preview and fallback against a full download.

On supported Windows systems, Studio attaches a Direct3D 12 swap chain beneath the player controls. It uses the video’s native dimensions and scales the picture to fit the window while preserving its aspect ratio. If the runtime or graphics adapter cannot create or attach the swap chain, Studio uses the native window renderer. This decision happens before Studio opens a console session.

The player schedules video by its presentation timestamps. The display queue holds two to four frames, depending on the stream buffer, and drops the oldest if it fills. Vision receives the latest decoded frame on a separate path without waiting for display. Studio requests retransmission of missing video packets when the console supports it. After a disruption it requests a clean picture and skips damaged frames. If decoding stalls for 200 milliseconds, Studio can also request a fresh picture over the Xbox control channel, at most twice per interruption and at least a second apart.

`Diagnostics/XboxRemotePlay.log` identifies the renderer and reports the size of the composition surface. Each ten-second sample includes the average decoded and rendered FPS, longest gap between decoded frames, incoming video bitrate, packet loss and the number of times the display queue filled. Bitrate and loss use the available counter changes for that interval. The renderer's drop count excludes frames lost before decoding or discarded by the display queue.

When available, the DXGI counters show submissions, the most recent presentation count and its display refresh number. They are cumulative and can reset when the display changes. A frame submitted to Windows may still be skipped. Neither the renderer’s FPS nor the DXGI counters measure visible tearing.

Add-on replay reports and recorded examples live with their [Marketplace implementations](https://github.com/tuckthomas/accessrelay-marketplace). Use native frame and controller timestamps to compare processing paths.
With only physical attempt logs available, the portable verifier can also replay
the recorded predictions with an earlier arrival time. Pass the measured gain in
milliseconds and one attempt file per attempt.

~~~powershell
dotnet run --project src/AccessRelayStudio/Verification -c Release -- --p4-delivery-replay $gainMs $report @attemptFiles
~~~

| Measurement | Source |
| --- | --- |
| ICE RTT / LAN ping | The selected WebRTC pair’s RTT where available. Otherwise Studio can time an ICMP echo to the selected private host candidate. The UI labels a successful echo **LAN ping**. A missing or blocked response produces a dash. |
| Jitter | Inbound video RTP jitter in milliseconds. |
| Decode | Mean time from a complete H.264 access unit entering the decoder to decoded output, paired by presentation timestamp. |
| Direct frame age at decision | Time on the PC from decoder output through readback, conversion, frame delivery and vision processing. Studio already subtracts this age when it schedules a release. The console's render and encode times are outside this measurement. |
| FPS | Count of decoded frames divided by local elapsed time. |
| Packet loss | Change in lost packets divided by the sum of received and lost packet changes for the same video stream. The first interval has no baseline. |
| Controller writes | Local channel acceptance and rejection counts, plus median and p95 handoff time over the latest 256 accepted writes. These describe the C# call into the transport. |

Per-attempt diagnostics store the native sample, its local clock timestamp and its RTT source. Jitter, decoder variation, FPS and packet loss can pause learning even when RTT is unavailable. A missing decode/jitter/FPS sample pauses learning until recent evidence is available.

For actions with stream delay adaptation, a lasting ping change also moves the release. Studio saves the usual ping with each action's timing, taken from the first settled reading that timing was used at. Once five of the last six samples agree on another level, a release moves by the difference and learning resumes. Changes under 3 ms and single spikes move nothing. Learning waits while the ping is changing. The reading covers the network between the PC and the console only. Delay between the console and a game's servers is not visible to Studio.

The window source can read the Xbox app’s visible stats overlay with Windows OCR.

The `Diagnostics/Vision/attempt-*.json` files in the app folder carry the attempt evidence. The add-on also displays the location of its separate `ShotFeedbackHistory.jsonl`. When comparing the two capture sources, use the same console, PC, controller, shot, resolution and network, calibrate each source and keep separate sets of logs. Compare frame age, handoff timing, drops and shot outcomes over repeated trials.

## Stopping playback quickly

Press **F9** with the Xbox Remote Play player, native Home or Studio
editor focused. In the player you can also open the window menu with
**Alt+Space** and choose **Stop All**. Home, the editor and the native
recovery screen have Stop All buttons. The shortcut stays within Studio.
Stop All clears the route to the console. To
resume, reconnect and explicitly enable any capture or output you need.

## Troubleshooting

- **No consoles listed.** Confirm the console has remote features enabled for the signed-in account, then choose **Refresh consoles**.
- **Another session is active.** End the existing session in the Xbox app, then reconnect from Studio.
- **Xbox reports `WNSError`.** Xbox had trouble sending the start command to the console. If this happens before console sign-in, Studio releases the failed session, waits three seconds and checks the console list again. It retries once only if the same Xbox is on or in connected standby. Cancel stops the retry. If the error persists, wake the Xbox locally and make sure it is online before reconnecting.
- **Media runtime unavailable.** Studio recognizes the complete MSVC x64 runtime in `RemotePlay/GStreamer` beside the app, or in the standard Windows installation. A custom installation can supply its absolute root through `GSTREAMER_1_0_ROOT_MSVC_X86_64`.
- **Xbox can't start the session.** Check the reason shown in Studio. If Xbox reports that streaming is disabled, enable remote features on the console. If it reports a password prompt, finish signing in on the console. Then choose **Connect Xbox** again.
- **A connection fails before the picture appears.** The latest attempt is recorded in `Diagnostics/XboxRemotePlay.log` beside Studio. Look for `Home session state` and, when available, `Home session error`. Studio leaves out the full service message because it can include private identifiers. After provisioning, the log shows which audio, video and data tracks the Xbox accepted, how many network candidates Studio received, and whether ICE, DTLS and the Xbox channel handshake completed. It also records the first decoded picture and audio.
- **A connection drops during play.** Studio disarms assistance and ends the old observation. If signaling survives a media interruption, Studio also checks for eight consecutive seconds without audio progress, video decoding or presentation after both tracks have started. A gap in sampling resets this check. Reconnect, start capture and arm again.
- **Testing scope.** The automated player test exchanges audio, video and controller reports with a second native peer. The Windows loopback checks cover hardware decode, automatic and CPU conversion, player handoff and recovery. Audible playback, actual console sign-in, physical controller behavior and relative shot performance still require a Windows PC and console. Both conversion paths supply BGRA frames to vision.

[Studio checklist](../../.agents/plans/completed/xbox-remote-play-capture.md) · [Studio PR](https://github.com/tuckthomas/accessrelay-studio/pull/2) · [Marketplace PR](https://github.com/tuckthomas/accessrelay-marketplace/pull/1)
