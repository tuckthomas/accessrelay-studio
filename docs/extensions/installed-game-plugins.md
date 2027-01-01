# Installed game implementations

Studio loads game implementations from installed Marketplace packages.
Studio owns the shared C# API, loader, capture/recording/review transport, inference
services, controller ownership and shared UI. A game owns its profiles, camera,
HUD and identity rules, tuning interface and offline training tools. No game
factory, UI import or game-source project reference is bundled into Studio.

Schema/API 1 Lua/controller packages remain supported. Schema/API 2 adds a
`runtime` declaration: assembly, `IGamePluginFactory` type, UI module, training
entry, optional audit/experiment entries and capture-model directory. Every DLL,
JavaScript module, Python file, model and notice has a checked path, size and SHA-256.
Unknown versions, path escapes, links, undeclared entry points and changed resources
are rejected. Changed packages require a new version.

For Library artwork, declare the same positive numeric `xboxTitleId` in the catalog
entry and package manifest. Several plugins can share one title ID while keeping
distinct `gameId` values for activation and profiles. Studio matches either Xbox
title ID reported by the signed-in player's Library and displays a placeholder
when art is unavailable. Only `data/xbox-title-ids.json` opts a package into
automatic selection on game launch. Keep game covers out of the package.

Implementation plugins are **trusted installed code with the user's permissions**.
The .NET loader and React host API are not a sandbox. Marketplace identifies these
packages with `nativeCode: true` and explains the runtime in package details.
Hashes establish integrity, not publisher authenticity. Schema-1 Lua restrictions
do not apply to schema-2 .NET/UI/Python code.

The custom assembly load context shares Studio's contract assembly. UI modules
receive Studio's React singleton, shared controls, theme and gameplay preview;
they bundle no duplicate React runtime or controls. Components receive command/state
props; capture and output start through the existing explicit application actions.

Checked UI resources use
`https://plugins.accessrelay.test/plugins/<package>/<manifest-hash>/...` with CORS
limited to `https://studio.accessrelay.test`. This is intercepted local content, not a public
server. The origin is unmapped because WebView2 does not raise `WebResourceRequested`
for virtual-host folder mappings.
See [Microsoft's request-interception documentation](https://learn.microsoft.com/en-us/microsoft-edge/webview2/how-to/webresourcerequested).

Model Training owns the gameplay-window selector and data/output folders. An
installed plugin supplies the game's workspace. Training scripts resolve from its
package and run offline; live capture remains native C#. Installation starts no
recording, inference or controller output.

[AccessRelay Marketplace](https://github.com/tuckthomas/accessrelay-marketplace) maintains package sources, tests and installation guides. Preserve existing per-user profile IDs, fingerprints, settings, clips, labels and manifest pins on upgrade. An enabling-only manifest cannot provide a runtime.

Clip scrubbing updates while dragging, keeps one image request in flight and
coalesces to the latest thumb position. Label buttons require the selected image to
finish loading. This changes review behavior, not recorded evidence or capture FPS.

## Extension responsibilities

An implementation registers through `IGamePluginFactory`. Its `IVisionGamePlugin` exposes profiles and optional services. The UI uses Studio’s existing React instance and shared components. An add-on can provide recording instructions and an action name to `ControllerTrainer`. The host never needs an import from the game repository.

- `CreateFeedbackSession` creates one `IVisionFeedbackSession` for an active predictor. The add-on chooses when to read, the search crop, how to interpret recognized text and whether to propose a correction. `UseSavedFeedback` controls whether a saved correction applies. No service means no feedback worker or adjustment.
- `IReplayPractice` supplies compatibility checks, preparation, feedback interpretation and confirmation requirements. Studio requires a fresh receipt, matching binding, unchanged script and immutable original samples. A plugin cannot use an adjustment to replace custom source.
- `IGameControllerPlugin` owns controller actions and any older client aliases. Studio routes them only to the active profile’s linked implementation.
- The host owns capture and OCR execution, device permissions, cancellation, timing bounds, storage and the final output decision. A recognized result alone cannot arm a controller.

These services are optional extensions to the shared SDK. Existing runtime contract versions 1–8 and UI API 1 remain readable. Update packages through **Marketplace** for feedback and replay practice. Installation and refresh preserve the exact version needed for a linked controller profile. Existing Lua stays available offline.

## Add-ons that supply audio

A schema/API 2 package without a `gameId` adds another way to get a clip on the Audio & Captions page, in **Create reference voice** and **Build from recordings**. Without such a package, both offer files only, from the file browser or dropped into the window.

- The package needs `contractVersion` 21. It declares `assembly` and `factory`, and sets `uiEntry`, `trainingEntry` and `modelDirectory` to `""`. It can only contain `runtime` and `data` resources. Its listing uses `"kind": "plugin"` with `"nativeCode": true` and no `gameId`.
- The factory implements `IAudioSourceFactory` and returns an `IAudioSourcePlugin` whose `Id` is the package id. Both are in `Core/AudioSourcePlugin.cs`.
- `Form` is the text of the input Studio shows. `Setup` describes anything the user has to agree to first, such as a download. `SetUpAsync` runs only when the user chooses **Set up**.
- `Key` checks the input and names the audio it asks for, so Studio can spot the same recording twice.
- `FetchAsync` writes one audio or video file to the folder it receives and returns the title and length. Studio deletes that folder when the clip is removed, the voice is saved or Studio closes.

Studio passes the input to the add-on and shows its messages. It does not know where the audio comes from. `--installed-audio-source <pack.json>` in `Verification` checks that a built package loads. `--audio-source <pack.json> <new folder> <input>` in `WindowsVerification` also sets it up, gets real audio, reads it and deletes it.

## Notifications

With `contractVersion` 22, an add-on can post to the same notifications as Studio. Its factory receives the service as `context.Notifications` (`Core/PluginNotifications.cs`), and both kinds of add-on have it.

```csharp
context.Notifications.Post(new("The video size changed, so the saved regions no longer match.")
{
    Title = "Calibration needed", Tone = NotificationTone.Warning, Key = "calibration", OffersPage = true
});
context.Notifications.Withdraw("calibration"); // once it is solved
```

- Each message pops up in Studio and stays under the bell. While the user is playing, it is also shown over the game or as a Windows notification, whichever they chose in **Settings > General > Notifications**.
- `Key` replaces the earlier message with the same key. `OffersPage` adds a button that opens the add-on's page.
- `Quiet` only keeps the message under the bell. `LiveOnly` is for results that matter only during play: it skips Studio's pop-up and the unread mark.
- Studio supplies the add-on's name, combines a message that repeats within 30 seconds and keeps the newest 40 from each add-on. The user can turn an add-on's pop-ups off.
- Both methods can be called from any thread and never throw.

An add-on's page has the same service as `host.notifications` in `createPlugin(host)`. It is absent in older versions of Studio, so call it as `host.notifications?.post({ message: 'Profile saved.', tone: 'success' })`. Use an inline `Notice` for guidance about the control beside it.

## Compatibility and enforcement

Legacy controller format names, input timing fields and phase decoding in `Core/LegacyInputFormat.cs` exist to replay and convert pre-Lua saves offline. Omitted fields retain their old wire values. New profiles start empty. Saved clip keys, controller training messages and historical public SDK member names remain stable. They do not register a game or supply new presets.

Run `python tools/architecture/check_game_ownership.py` before submitting changes. The Windows build runs the boundary tests and checks source, projects, documentation and published files. Game implementations, scripts, package resources, named game fixtures and gameplay instructions belong with their package. Use invented profiles in host contract tests. Historical engineering records are separate from the product documentation.

## Coordinated movement (contract 27)

A game add-on can request an active movement provider by calling
`GamePluginContext.ResolveMovement(id)` at session start. Only declared prerequisites
are eligible. An absent provider returns null. Resolve after activation, outside the
capture loop. Create a dedicated tracker with the provider's supported settings.
An `ICoordinatedMovementTracker` accepts a distance scale and reports current
screen and world observations separately from its movement decision. Reset the
tracker on ownership transitions. Forward only tracked, non-release movement
through the host's existing input safety checks. Manual holds own separate trackers.

## Right-stick movement and trigger taps (contracts 29 and 30)

Set `IVisionMovementPlugin.UsesRightStick` to direct X and Y to the right stick.
`MovementRegion` sets an optional pose crop. `VisionSceneInput.HorizontalFlicks`
reports the signed number of gestures since the previous observation.

Contract 30 adds an explicit `UsesRightTriggerPulses` opt-in for right-stick
trackers bound to LT. Set `VisionMovementDecision.RightTriggerPulse` to a
positive, increasing request number during a tracked hold. Send the same number
while the request remains valid. The next observation reports the last accepted
number in `LastRightTriggerPulse`. This indicates a controller tap started.
Use independent game feedback to determine its effect.

Studio limits taps to 50 ms with at least 200 ms between starts. It requires
physical and composed LT, neutral RT, no manual steering or flick, and a tracked
observation at most 125 ms old. Loss of eligibility cancels the tap. Releasing
LT discards the tracker and all requests for that hold.

## Player guides (contract 31)

An autopilot plugin can implement `IVisionGuideProvider` to expose independent
display toggles in its player menu. Return the same switches in `GuideControls`
and `DescribePlayerMenu`. Studio forwards changes to `UpdateAutopilotSettings`
without starting controller output. During manual play Studio samples the
capture through `MeasureGuides`. During automation implement `IVisionGuideSession`
to share the current analysis with the player.

Publish immutable paths in normalized capture coordinates with the original
frame dimensions and timestamp. Use `Estimated` for dashed lines and `Fill` for
hatched polygons. Return null when the scene is invalid. Studio clips paths to
the fitted video and drops frames older than 300 ms.

## Shared pose model (contract 32)

A game that consumes body poses declares a single capture-model asset at
`capture-models/pose.onnx` with `shared: true`, its byte count and its lowercase
SHA-256. This is a logical path. Studio derives the physical path from the digest
and never accepts a storage path or URL from a plugin.

The Marketplace stores one copy under `packages/.shared/vision/<sha256>/pose.onnx`.
Installation verifies an existing copy in the installed library or fetches the
model, checks its size and SHA-256, and atomically installs it under
`.shared/vision/<sha256>/pose.onnx`. Standalone imports keep the package tree
and its shared store together. Removing a game leaves the model available for
other games. Distinct digests can coexist for pinned packages.

The host resolves the pose asset independently from a game's optional hand and
text models. Movement and autopilot implementations must request the declared
pose digest. Plugins read this pinned contract directly from
`AccessRelayStudio.Core.VisionSharedModels` (`BodyPose` and `BodyPoseSha256`) in
`AccessRelayStudio.Engine`, so plugin projects do not need to link any external
shared vision source or model definition file. A model-only dependency does not
require a training adapter or a second game's plugin. The capture session owns
inference and the active tracker consumes its 17-keypoint observations.

## Moved controller actions (contract 36)

When an add-on takes over an action from another add-on, keep the action ID and
the script ID, and set `PluginControllerAction.FormerPluginId` to the previous
add-on's ID. Saved buttons already follow the script ID. Saved macros name the
add-on, so Studio uses this value to find the action. It never rewrites the
profile. With both add-ons installed, only the moved action is listed. A pose
signal is always read under the ID of the add-on that supplies the script.

## Shared object detector (contract 36)

An add-on can read objects such as a ball or a hoop from one detector per title.
Studio owns the model, the frame copy, inference and timing. The add-on owns
what the boxes mean. See [Object detectors](../vision/object-detectors.md) for
the model format and the settings.

Implement `IVisionObjectConsumer` on the object the game factory returns.
`ObjectClasses` lists the class names the add-on understands. The first one is
required. A title with no running consumer never starts a detector.

Read `VisionSceneInput.Objects` in a scene analyzer, movement tracker, autopilot
session or pose signal.

| Read | Meaning | Use |
| --- | --- | --- |
| `Drives` is true | A current result, and the player chose **Auto** | Act on the boxes. An empty list means the detector looked and found nothing. Do not run a color fallback for it. |
| `Observed` is true, `Drives` is false | **Shadow compare** | Compare only. Keep candidate state apart from the state that controls the game. |
| `Observed` is false | Off, missing, loading, late or failed | Use the add-on's own detection. |

One result can reach several pose updates. Compare `FrameSequence` before
counting it as new evidence, and measure its age from `CaptureTicks`.

Return totals from `Comparison` to show agreement in Studio's settings. Update
them with atomic operations, because Studio reads them from another thread.

A package can carry the weights as shared capture-model assets at
`capture-models/objects-fp16.onnx` and `capture-models/objects-fp32.onnx`, with
the manifest at `data/object-detector.json`. Studio stores each digest once
under `.shared/vision/<sha256>/objects.onnx`.

## Stream delay in the signal context (contract 33)

`VisionSignalContext.StreamDelayAdjustmentMs` is the current press's stream delay
above its usual level. `MinimumStrokeLeadMs` and forecasts returned as
`TimeToTargetMs` already account for it. A predictor that returns its own
`BackupAnchorTimestamp` should subtract any change since its reference when that
reference was measured from a frame. An interval measured from the button press
needs no change. The receipt reports the same value.

## Optional history (runtime contract 34)

Reference the shared `AccessRelayStudio.Engine` assembly. The public types are in
[`HistoryContract.cs`](../../src/AccessRelayStudio/Core/HistoryContract.cs).
Declare `runtime.contractVersion` 34 and implement `IHistoryPlugin` on the object
the game factory returns. Expose a stable `HistorySchema` with a positive version,
unique table names, field paths, summary fields and named segments. Increment the
version when a table, field or segment changes. Use `HistoryRole.Attempt` and
`HistoryRole.Review` for host-observed entries. Their mapping and import are
separate from the event channel. Keep UI API 1.

Keep the factory's `context.History` for game-defined events. For example, a
plugin that declares an event table named `rounds` can submit an already prepared
UTF-8 JSON object after activation.

```csharp
HistoryOffer result = history.Offer(new PluginHistoryEvent(
    "rounds", roundKey, observedUtc, payload) { CaptureTicks = captureTicks });
```

Use a key unique across event tables for that controller run. The host supplies
the verified owner, run and current matching session. Keep the payload within
65,536 bytes and relinquish the array after offering it. Prepare it off timing
critical threads. Omit credentials, media, private paths and screen text. The
worker removes `rawText` and declared `Discard` keys before saving or comparing
rows. A repeat with identical content is ignored. A conflicting retry preserves
the first row and increments the conflict count.

`Queued` means the event is in memory. The database commit makes it durable.
`Overflow` means the reserved lane filled. `Rejected` indicates invalid input.
`Unavailable` covers disabled history, older contracts, missing declarations,
inactive plugins, absent runtimes and storage outages. Continue gameplay for
every result. Never retry in a loop on a producer thread. Periodic host metrics
use a separate sample lane that can return `SampleDropped`.

The desktop exposes counters in `vision.status.history`. The SDK provides no
database handle or arbitrary query interface. See the
[integration and recovery record](../development/database-integration.md) for the
staged package, switches and recovery procedure.

### Reading saved events

Use the add-on page's existing command function. The page supplies the displayed
owner. Check the returned state before rendering totals. Treat `importing` as
partial, `superseded` as an obsolete request and `off` or `unavailable` as
missing history. A `badCursor` response requires restarting the filtered query.

```ts
const page = await command('historyPage', {
  table: 'rounds',
  fields: ['id', 'timestampUtc', 'sessionId'],
  where: { field: 'timestampUtc', op: 'gte', value: startUtc },
  limit: 50,
  group: 'roundList',
  withTotal: true,
})
```

Pass `page.next` as `after` on the next request with the same filters. Stop at a
null cursor. Reusing a group cancels an outstanding read for that owner and
group. A new filter needs a fresh first page. Use `historyDetail` with the table
and row ID for individual details, `historyAggregate` for declared segments and
`historyExport` to write the full filtered projection. Request evidence using
`historyEvidence` and the parent ID. Send only a returned evidence ID to
`historyEvidenceOpen`. Opening a stale link fails when the parent no longer exists.

For session comparisons, `historySessionContext` returns `ended` plus available
identity fields. Supply the actual configuration mode through `HistoryMode`.
Provide a verified game build and model hash via `HistoryGameBuild` and
`HistoryModelHash` when available. Return null for missing evidence. Never
substitute the add-on version for a game build.
