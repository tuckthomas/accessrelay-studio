# Xbox integration handoff checklist

**Closed December 22, 2026.** The remaining live checks are deferred to manual testing. The owner reports testing this personally. Items marked **Deferred to manual testing** have no recorded evidence here. Two items stay unchecked because they were not built: launching from inside the plugin, and optional detection before connecting.

**Current status** — AccessRelay Studio can recognize NBA 2K27 during native Xbox Remote Play, select the installed plugin and show its player menu. **Launching a game on a retail console** works from Studio's Library page through an unofficial Xbox service. It is built in Studio `9c44310` and opened NBA 2K27 on the owner's console on December 22, 2026 (see section 5).

This handoff was written against Studio `9e02141`, Marketplace `d9f2066` and retained local diagnostics. The boxes were reviewed on December 22, 2026 against Studio `eacb3f8` and the installed `XboxRemotePlay.log`. Checked items identify implementation or existing observations.

## 1. Detect the current game

- [x] Read messages ending in `/titleinfo` from the connected Remote Play session. The console supplies title ID and focus. No Xbox social presence polling is required for this path.
- [x] Parse numeric IDs as unsigned integers and string IDs as hexadecimal, with or without the `0x` prefix. Record both forms and focus transitions in `Diagnostics/XboxRemotePlay.log` beside the running Studio executable.
- [x] Identify NBA 2K27 on the observed console as **1731722945** decimal, **0x6737FEC1** hexadecimal. Use the decimal number in plugin metadata. This is a runtime title ID. A Store product ID or launch identifier may differ.
- [x] Package `plugins/nba2k27/xbox-title-ids.json` containing `[1731722945]` as `data/xbox-title-ids.json`. Studio accepts a unique match among active installed plugins. Missing or ambiguous matches do not trigger selection.
- [x] **Deferred to manual testing.** Confirm other editions or console generations separately before adding IDs. Capture focus while entering and leaving the known game. Add verified IDs to the source array and repackage. Never edit a signed pack in place.

## 2. Open the plugin and player menu

- [x] With the native player open, a focused, nonzero title can trigger plugin selection, an automatic player menu and navigation to the plugin workspace. The automatic menu leaves controller input with the game. Losing focus dismisses an automatically opened menu.
- [x] Protect unsaved edits and avoid switching away from another active session, armed plugin or training recording. The observer waits while the assistant is busy. A skipped selection may require a fresh focus change after clearing the blocker.
- [x] **Observed in existing logs** on December 21, 2026 at 23:28:52, 23:28:59 and 23:33:54 local time (UTC−05:00). The player reported success three times. Example from the first sequence, with timestamps shortened

  ```text
  23:28:51 Xbox title ID=1731722945 hex=0x6737FEC1 focused=True
  23:28:52 Xbox title 1731722945: selected nba2k27, overlay shown=True.
  23:28:56 Xbox title ID=1731722945 hex=0x6737FEC1 focused=False
  ```

- [x] **Deferred to manual testing.** Confirm visually that the workspace opens, the menu appears and gameplay retains input. The log reports the menu call's return value. It cannot confirm rendered pixels, pose graphics or whether assistance is armed.
- [x] **Deferred to manual testing.** Check Guide open/close, switching games, reconnecting with 2K27 already running and manually dismissing the menu. Confirm the Guide highlight clears and the menu stays dismissed until a new activation.

## 3. Verify Appear offline first

The user confirmed **Appear offline** during the earlier 5:26 PM launch. The retained successful sequences are from later sessions. Their title messages do not report social visibility. The stream-based approach makes this plausible, but the evidence does not yet establish it.

- [x] **Deferred to manual testing.** Keep the console connected to the network. Record Studio/plugin versions, local time with offset, and the profile visibility setting separately. Use the same console, account and game for both runs.
- [x] **Deferred to manual testing.** Start with **Appear online**. Open native Remote Play at Xbox Home, launch 2K27, return Home and refocus the game. Save the title, selection and blur lines and note the visible result.
- [x] **Deferred to manual testing.** Repeat with **Appear offline** set before connecting. Also reconnect while already in 2K27. Record the same evidence immediately, before log rotation. Check `XboxRemotePlay.previous.log` if needed.
- [x] **Deferred to manual testing.** Mark the offline case confirmed only when that recorded run shows the expected focused ID, the plugin selection and a visible menu. Share only relevant lines. Omit credentials, account IDs and connection details.

| Symptom | First place to look |
| --- | --- |
| No title lines | Confirm native Remote Play is connected and inspect the log beside the running executable. Window capture alone has no Remote Play title channel. |
| `Xbox titleinfo ignored` | Check the focus field and ID encoding in the parser. |
| `no unique installed plugin` | Check the installed pack version, packaged ID array and duplicate claims. Studio checks a local `<package-id>.xbox-title-ids.json` fallback only when the pack lacks the asset. |
| `skipped while editing or running another plugin` | Save edits or finish the conflicting work, then refocus the title. |
| `overlay shown=False` | Close other player panels, return to the collapsed grip, check that the plugin supplies a menu and refocus. Check the detached window if undocked. |

## 4. Decide how far to take the Xbox API

- [x] **Open the player** — Studio already uses `vision.xboxConnect` and `vision.xboxShowPlayer` to connect or bring forward the native player. The current home-stream request selects a console and sends an empty `titleId`.
- [x] **Research launching games** — No Microsoft-supported way was found for a third-party Windows app. An unofficial console command service does it for any installed game with a Store product ID. See section 5. Filling the stream request's `titleId` is not the route: Greenlight also leaves it empty for home streams.
- [x] Add a user-initiated launch action on the Library page (Studio `9c44310`). It reuses the player connection, skips the launch if the game already has focus, and confirms success from the matching focused title. On timeout or failure it leaves the player open and suggests starting the game on the Xbox.
- [ ] **Not built.** Add the same launch action in the plugin.
- [ ] **Optional, not started.** **Detection before connecting** — Only pursue this if the product needs it. Microsoft documents [Xbox Presence GET by XUID](https://learn.microsoft.com/en-us/gaming/gdk/docs/reference/live/rest/uri/presence/uri-usersxuidget?view=gdk-2604). Results depend on privacy and content isolation. Verify app eligibility, authorization, visibility and multi-device behavior before relying on it. No Presence integration was found in this activation path.
- [x] **Usable workflow today** — Connect the native player, start or resume 2K27 on Xbox, and let the focused title select the plugin. This remains the fallback if direct launch is unavailable.

## 5. Launch games from Studio

**Answer:** yes, very likely, for any game installed on the console and not only 2K27. The route is undocumented, so Microsoft can change or block it without notice. Studio's Library page now uses it, and it worked on the owner's console.

**Observed on December 22, 2026** (local time, UTC−05:00)

```text
22:33:18 Library: 151 games, installed list available.
22:34:41 WebRTC connected, ICE completed, DTLS connected.
22:34:44 Xbox title ID=0 hex=0x00000000 focused=False
22:34:45 Xbox title ID=1731722945 hex=0x6737FEC1 focused=True
22:34:46 Library: game on screen after 1 s.
22:34:46 Xbox title 1731722945: selected nba2k27, overlay shown=True.
```

The game appeared within a second, so it was probably still suspended on the console. A cold start has not been observed.

**Requests** (host `https://xccs.xboxlive.com`, headers `x-xbl-contract-version: 4` and `skillplatform: RemoteManagement`)

| Purpose | Request |
| --- | --- |
| Installed games | `GET /lists/installedApps?deviceId=<console>`. Entries carry `oneStoreProductId`, `titleId`, `aumid`, `name`, `contentType` and `lastActiveTime`. Keep `contentType` "Game". |
| Launch | `POST /commands` with `destination` "Xbox", `type` "Shell", `command` "ActivateApplicationWithOneStoreProductId", `sessionId` (new GUID), `sourceId` "com.microsoft.smartglass", `parameters` `[{"oneStoreProductId":"<id>"}]`, `linkedXboxId` `<console>` |

**Sign-in:** Studio's current Microsoft scope, `xboxlive.signin`, should be enough, with no new consent. `XboxHomeAccount` requests an XSTS token only for `http://gssv.xboxlive.com/`. These calls need a second one, from the same user token, for `http://xboxlive.com`, sent as `Authorization: XBL3.0 x=<user hash>;<token>`. Greenlight uses Studio's exact client ID this way to list consoles. The launch above confirms that this sign-in works.

**Console ID:** the `serverId` Studio already gets from the home console list. SeriousX passes the same value to this service.

**Evidence**

- [SeriousX](https://github.com/bizzehdee/seriousx/issues/212), another PC Remote Play client, recorded a successful game launch on its owner's console on December 22, 2026.
- [Home Assistant](https://www.home-assistant.io/integrations/xbox/) documents launching installed apps this way. A user reported it working in [October 2026](https://community.home-assistant.io/t/launching-xbox-games/1028307).
- It has broken before. [Response changes in August 2026](https://github.com/home-assistant/core/issues/179798) broke Home Assistant's parser, and an unreachable console now returns HTTP 200 with the error in the body.

**Requirements and limits**

- The console needs Remote features on. Waking it needs Sleep mode, not Shutdown (energy saving).
- Only installed games can start. An owned but uninstalled game needs a different card state.
- `oneStoreProductId` can be missing. Disc games and Xbox 360 titles are unverified.
- What the console does when another game is already running is unverified. Studio asks first when it recognizes that game.
- **Terms:** the [Microsoft Services Agreement](https://www.microsoft.com/en-us/servicesagreement/) (effective September 30, 2026) bars enabling access to its services through unauthorized third-party applications (section 8.b) and allows account action for violations (section 4.b). It does not name this service. Studio's existing Remote Play sign-in is also unofficial, so this extends an existing risk. This is a reading of the terms, not legal advice.

**Build and verify**

- [x] Request the second XSTS token and read the installed list. The log shows 151 games with the installed list available.
- [x] Connect the player first, then send the launch, so the console is awake and the stream shows the game starting.
- [x] Read `status.errorCode` even on HTTP 200 (`XboxLibraryClient.CheckStatus`, covered by `XboxLibraryChecks`). Known values include `RemoteManagementDisabled`, `XboxNotPaired` and `CurrentConsoleNotFound`. Parse tolerantly.
- [x] Confirm success from a focused `/titleinfo` whose ID matches the library entry. For 2K27, the entry matched 1731722945 and the existing plugin selection ran unchanged.
- [x] On timeout or failure, leave the player usable and suggest starting the game by hand. This is in the code and tested with simulated replies. No real failure has been observed.
- [x] **Ask before replacing a running game.** Studio asks first when it recognizes the other game. The first real launch has already happened.

## Source map

Paths are relative to the two repository roots. Studio paths below start at `AccessRelayStudio-Source/src/AccessRelayStudio/`.

| Responsibility | File or entry point |
| --- | --- |
| Library and launch | `RemotePlay/XboxLibrary.cs`, `Desktop/DesktopXboxLibrary.cs`, `DesktopUi/src/pages/LibraryPage.tsx` |
| Connection and title events | `RemotePlay/XboxHomeService.cs` → `OpenAsync`, `RemotePlay/GStreamerPeer.cs`, `RemotePlay/XboxTitleInfo.cs` |
| Logging and matching | `RemotePlay/XboxRemoteConnection.cs`, `Core/InstalledGamePlugins.cs` → `MatchXboxTitle` |
| Selection and activation | `Desktop/DesktopXboxRemotePlay.cs` → `ObserveTitleAsync`, `DesktopUi/src/App.tsx` → `automaticPlugin` |
| Player menu and Guide cursor | `Desktop/DesktopXboxPlayer.Controls.cs`, `Desktop/DesktopXboxPlayer.PluginMenu.cs` |
| Existing verification code | `WindowsVerification/DirectStreamChecks.cs`, `DesktopUi/src/App.test.tsx` |
| Marketplace mapping and packaging | `AccessRelayMarketplace-Source/plugins/nba2k27/xbox-title-ids.json`, `AccessRelayMarketplace-Source/tools/package_nba.py` |
