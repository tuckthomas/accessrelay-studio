# AccessRelay database integration: contracts

The [original verification record](https://github.com/tuckthomas/accessrelay-studio/blob/38dbbda96809ea3819db41b348bf52b3223df411/.agents/plans/completed/database-integration/AccessRelay-Database-Phase0-Contracts.md) preserves the exact Marketplace package names, file paths and commands used at the time.

**29 December 2026 · Contract revision 3 · Phase 0E, task 0.6 · Owner Claude Code · Next is 0F, Gemini Neon, then 0G, Codex**

Studio stores history without knowing what it means. An add-on describes its own fields and names its own groups of rows, such as "green". Studio records, filters, counts and pages them. Play continues when the store is missing, full, busy or newer than Studio.

| Part | Where |
|---|---|
| Request, response and event types | contract.ts |
| Data dictionary: every table, field, source, unit and meaning of null | dictionary.ts |
| Worked examples with invented values | examples.ts |
| Reference rules, small enough to check by eye | reference.ts |
| Proposed C# types for runtime contract 34 | HistoryContract.cs |
| Check of all of the above | [verify-database-contract.mjs](scripts/verify-database-contract.mjs) |

These files are the contract. This document explains them. If the two disagree, stop and ask Claude Code. A changed field, ID or rule needs a new revision number before anyone builds on it. Nothing here is in either repository, and no Studio, Marketplace or settings file was changed.

## What changed in revision 3

[Codex's retest](AccessRelay-Database-Phase0-Codex.md#phase-0g-independent-retest-of-revision-2) of revision 2 passed 32 of 34 checks. Both failures reproduced, and both were right.

| Codex's finding | Revision 3 |
|---|---|
| A leftover link was enough to open a clip | Listing and opening now start from a saved row with the same owner. A link without its row gives an empty list, and opening it gives `badRequest` with `evidenceId`. |
| TypeScript and C# disagreed on six IDs | One rule decides whether a run and a receipt make an ID. New rows, import, review links and sessions all use it, in both languages. The rule is under [Identity](#identity). |

**Three choices to know about**

- **A link may arrive before its row.** A clip can be finished before its shot is saved. Studio keeps such a link and ignores it until the row exists. Refusing it would lose good clips.
- **A saved line with an unusable run or receipt is kept.** It is named after its own text, as lines without one already were. Under revision 2, two different shots with receipt 0 would have shared one ID, and the second would have been lost as a conflict.
- **A saved time needs a date, a time and an offset.** I found this while testing the ID rule. The time is part of a review's ID, and a time without an offset gave a different ID on a PC in another time zone. Such a line is now reported as malformed.

None of the 7,529 saved records has an unusable run, receipt or time, so none of their IDs changed.

## What changed in revision 2

[Codex's review](AccessRelay-Database-Phase0-Codex.md#task-05-independent-review-of-revision-1) of revision 1 passed 16 of 26 checks. All ten failures reproduced, and all of them were right.

| Codex's checks | Revision 2 |
|---|---|
| 1 and 2, add-on isolation | Every row and evidence link is stored with its owner. Pages, totals, detail, evidence and opening only see exact matches. `historyEvidenceOpen` now carries the caller's scope and checks the link again. |
| 3, hidden paths | `historyDetail` no longer returns the payload. It returns the visible fields of the row and its reviews. |
| 4 and 5, event metadata | Session, clock, ticks and payload version are kept on every row. Pages can ask for them. `sessionId` can be filtered in every table. |
| 6, old values | `runId`, `receiptId` and `tempo` may be null in imported rows. New IDs still refuse an empty run or receipt. |
| 7 and 8, clocks | `Clocks` holds each clock once. The new `ClockAnchors` table holds one row for each anchor. Imported sessions have no clock. |
| 9, missing start | `noConnection` is only for a missing connection. A known connection without a usable time is a `gap`. |
| 10, refusal reasons | The reasons are listed below. `timeZone` and `after` stay as they were, so Gemini Neon's two expected values change. |
| Combined verifier | It checks that the page and the contract pick the same shots, then applies the contract's order. Only shots with the same time may change places, and it reports how many did. |

| Codex's answers to the six choices | Revision 2 |
|---|---|
| 1. Attempt key without generation | Kept. Generation still starts a new session. |
| 2. Clocks and connections | Kept, with separate anchors and an unknown clock allowed on imports |
| 3. Bridge exemption | Narrowed to the four reads. Opening evidence stays a foreground command. |
| 4. Soft review link | Kept. Only attempts create imported sessions, which gives 222 in the fixture. |
| 5. Payload and clock limits | Kept, and both limits are now tested one step on each side |
| 6. Confidence | Median and sample count for each separate interval, null without samples |

**Found while fixing these**

- **Raw screen text.** Every saved record holds `rawText`, the text read from the screen. The checklist keeps raw screen text out of the database, but revision 1 would have copied it in with the payload. An add-on table now lists keys to `discard`, and Studio removes them before it stores or compares a row. The old file is not changed.
- **Timing changes.** With strict isolation, the timing add-on page could not have read its own timing changes for 3B. `CalibrationHistory` and `GameEvents` are now marked `perAddon`. Studio defines them, and each add-on reads only its own rows.
- **Session trends.** Groups now carry `firstUtc` and `lastUtc`. Without them, 3B could group shots by session but not put the sessions in order.
- **Rejected events** now have their own counter in `status.history`.

## Interface map

| Boundary | Today | Contract |
|---|---|---|
| Add-on declares its history | Nothing | Optional `IHistoryPlugin` next to the main add-on interface, so the timing add-on and Autopilot can both use it. Needs runtime contract 34. |
| Add-on sends its own events | Nothing | `GamePluginContext.History`, an init property like `Notifications`, with a default that answers `unavailable`. Existing add-ons keep loading unchanged. |
| Studio records attempts and reviews | `RecordOcrEntryLocked` appends JSONL inside `_ocrGate` | Studio offers the described entry and the receipt to `IHistoryWriter`. The add-on makes no call. File work leaves the lock. |
| Page asks Studio | `command(action, args)` becomes `vision.<action>` | The same function with five new actions. `GameUiHost.apiVersion` stays 1 and React stays shared. |
| Live view | `status.ocrHistory`, up to 100 mixed entries | `status.history`, with attempts and reviews as separate rows and the writer's counters |

**Actions.** `historyPage`, `historyAggregate`, `historyDetail`, `historyEvidence` and `historyEvidenceOpen`. A page checks `state.historyRevision` before using them. `feedbackHistoryRead` goes away when 3.2 replaces its only caller. No bridge between the two is kept.

**Two changes the bridge needs, both Codex's.** Every `vision.*` command now calls `ForegroundCommand()` and publishes a full snapshot (`DesktopWindow.xaml.cs`, near lines 645 and 680). Exempt exactly `historyPage`, `historyAggregate`, `historyDetail` and `historyEvidence` from both, when they succeed and when they fail. Otherwise paging through history keeps interrupting the assistant and redrawing the app. `historyEvidenceOpen` is something the player asked for, so it stays a normal foreground command.

**Scope.** The page passes the unscoped command to an add-on, and the add-on on screen may not be the selected one. Studio's own page therefore writes `pluginId` into every `history*` request and overwrites whatever the add-on sent. Studio then checks that the add-on is installed. Only rows with exactly that owner are read, counted, linked or opened. Null means Studio's own rows, so a Studio page that shows an add-on's rows asks with that add-on's ID. This keeps honest add-ons apart. It is not a security boundary, because installed add-ons are trusted code.

**Failures are answers.** The bridge can only return an error as text, so expected failures come back as a normal result: `unavailable`, `off`, `superseded`, `badCursor` or `badRequest`, with a short reason. A typing mistake never looks like missing data. The reasons are fixed:

| State | Reason |
|---|---|
| `badRequest`, unknown or forbidden name | The table, field or segment that was named |
| `badRequest`, bad value | The request key: `timeZone`, `id` or `evidenceId`. `id` is for `historyDetail` only. |
| `badCursor` | `after` |
| `superseded` | `group` |
| `off` | `disabled` |
| `unavailable` | `newerStore`, `corrupt`, `locked`, `diskFull` or `missing` |

A hidden field gives the same answer as one that does not exist. A bad value is never repeated back.

**Cancelling.** The bridge cannot cancel a call. A request can carry a `group`. A newer request in the same group replaces the older one, which returns `superseded`. A page must also ignore answers for a selection it has left.

## The four requests

All four run in the verifier. The full values are in examples.ts.

```ts
// 1. Record an event. The caller gets an answer at once and never waits.
writer.Offer(attempt)   // queued | sampleDropped | overflow | rejected | unavailable

// 2. Fetch a page: the newest graded shots for one profile and mode.
command('historyPage', { table: 'ShotAttempts', limit: 50, group: 'recent', withTotal: true, where: { all: [
  { segment: 'graded' }, { field: 'profileId', op: 'eq', value: profileId }, { field: 'gameMode', op: 'eq', value: mode } ] } })
// { state: 'ready', revision: 1, asOf, items: [...], next, total }

// 3. Aggregate a trend: green share for each day the player lived through.
command('historyAggregate', { table: 'ShotAttempts', where: { segment: 'graded' }, bucket: { unit: 'day', timeZone },
  measures: [{ name: 'graded', op: 'count' }, { name: 'greenShare', op: 'share', segment: 'green' }] })

// 4. Open evidence. A page only ever names an ID.
command('historyEvidence', { id: attemptId })                          // [{ evidenceId, kind, availability, offsetMs, bytes }]
command('historyEvidenceOpen', { evidenceId, as: 'player' })            // { state: 'ready', opened, availability }
```

Studio's page adds `pluginId` to each of these.

`limit` is held between 1 and 500. The three file paths, `Recordings.folder`, `MoveJobs.source` and `MoveJobs.target`, are marked `hidden` in the dictionary. They never reach a page, an export or an add-on. Studio finds the file from the ID, checks that a saved row of the caller links to it, and checks that the file still exists before opening it.

**Evidence belongs to a saved row.** `historyEvidence` with an ID that has no row gives `ready` and an empty list, the same as a row without clips. That covers a shot that was cleared and one that is not saved yet. If another saved row of the same owner links to the same clip, the clip still opens. The recording catalog is Studio's own, so clearing shots does not close it to Studio's pages. When 2.4 clears rows, it should remove their links too. Reading must not depend on that.

## Identity

| Row | ID | Why |
|---|---|---|
| Attempt | `attempt/<runId>/<receiptId>` | The receipt counter never restarts inside a run |
| Review | `review/<runId>/<receiptId>/<UTC, whole ms>` | Its own row, linked by `attemptId`. It never replaces or adds an attempt. |
| Setting change | `change/<source ID>/<setting>`, or `change/manual/<GUID>` | Points back to the attempt or review behind it |
| Connection | One GUID for each `XboxRemoteConnection` | A reconnect is a new connection with `previousConnectionId` |
| Session | `session/<runId>/<index>`, imports `session/<runId>/i<index>` | See below |
| Stream interval | Connection and index. 0 is the warm-up. | A missing index is a visible gap |
| Add-on event | `event/<runId>/<key>` | The add-on keeps its key unique inside a run |
| Recording and clip | Folder name, `clip/<recordingId>/<shot folder>` | Already the ID in the move list. It survives a move. |

- **IDs come from the content**, so a retry, a replay or a second import finds the same row. The same ID with the same payload is ignored. The same ID with a different payload is counted as a conflict and changes nothing.
- **`sessionGeneration` is a field and not part of the key.** Task 1.6 named it for deduplication, and Codex accepted leaving it out. Run and receipt are already unique in every saved attempt, and 1,376 of those rows have no generation. A key that needs it would depend on which build wrote the row.
- **Every ID is stored with its owner.** Two add-ons can use the same ID and each sees only its own row, reviews and clips.
- **A usable key** is a run and a receipt that pass this test. `hasKey` in TypeScript and `HistoryIds.IsKey` in C# are the same test, and nothing else decides it.
  - The run is text with at least one character that is not white space. White space is Unicode `White_Space` plus U+FEFF, because JavaScript and C# differ on U+FEFF and U+0085. The run is used exactly as written and never trimmed.
  - The receipt is a whole number from 1 to 9,007,199,254,740,991, the largest both languages hold exactly. `3` and `3.0` are the same receipt. The text `"3"` is not a receipt.
- **New rows need a usable key.** Studio asks `IsKey` before it builds an ID. Without one, the event is rejected and counted. The ID builders fail if they are called anyway.
- **A saved line without a usable key** is kept. It gets `attempt/import/<SHA-256>`, or `review/import/<SHA-256>` for a review. The hash covers the exact UTF-8 bytes of the line without its line ending. The current file uses CRLF, so both characters are left out. It has no such lines today.
  - Its run and receipt fields show what the line says. It belongs to no session, and it does not split one.
  - A review without a usable key has a null `attemptId`.
  - The same line twice is one row. Two different lines are two rows, even with the same bad receipt.
- **A malformed line** is reported by line number and not stored. It is not a JSON object, or its `timestampUtc` is not usable.
- **Clearing history** keeps the deleted IDs, or a cut-off time, so a later import cannot bring rows back. The method belongs to 2.4.

## Sessions and connections

- A connection holds any number of sessions. A session belongs to at most one connection. A window capture has none.
- A new session starts when any of these changes: connection, `sessionGeneration`, add-on, add-on version, Studio build, profile, profile revision, mode or configuration key. A missing value counts as a value, so "unclassified" and a named mode are two sessions.
- Changing back to an earlier profile starts another session. Sessions are never reopened.
- A session or connection still open at the next launch is closed with `interrupted`. Its end time stays null, and the last saved event shows how far it got.
- Only attempts with a usable key create imported sessions, in receipt order inside each run. A review takes the session of its attempt, and a review without an attempt has none. Gemini Neon's fixture gives **222** sessions.
- Imported sessions get no connection and no clock. The old file names neither.

## Time

- **UTC** is stored in whole milliseconds and sent as ISO text ending in `Z`. Fractions are cut off and never rounded. `timestampUtc` keeps its current meaning, which is when the result was recorded.
- **A usable saved time** has the form `2026-11-01T06:00:00.1234567+00:00`. The fraction is optional and has up to seven digits, and `Z` also works as the offset. It must be a real date from 1900 to 2099. 24:00 and 30 February are not usable.
- **Ticks** are raw `Stopwatch` values, stored with their `clockId` and frequency. There is one clock for each Studio process. Ticks from two clocks, or from an unknown clock, are never subtracted. Durations come from ticks and never from two UTC times.
- **The moment of an attempt** is when its action started: `ActualStartedTimestamp`, or `StartedTimestamp` for new rows where the start was not observed and Studio reports 0. The saved `captureTicks` is when the result was read, a median of 1.3 seconds later. It stays a separate field and is not used to match stream data.
- **Clock changes.** An anchor ties one tick value to one UTC time. Studio writes one when it starts. When Windows has moved the clock by more than 500 ms against ticks, in either direction, Studio writes a `clockStep` event and one more anchor. Exactly 500 ms does not count. Anchors are only ever added, and rows already written keep their times.
- **Days, weeks and months** use the IANA time zone in the request. A day can last 23 or 25 hours. Weeks start on Monday. Buckets without rows are left out.

## Order, pages and live results

- Rows are ordered newest first by UTC, then by store sequence. The store has one sequence, given when a row is committed.
- A cursor holds the revision, a fingerprint of the question, the last row and `asOf`, the newest sequence when page one was read. A cursor from another question returns `badCursor`.
- **A shot or review that arrives while someone is paging** gets a higher sequence than `asOf`, so it does not appear in the later pages and nothing shifts or repeats. It shows in the live view at once, and in the next fresh page.
- The page merges live and stored rows by `id`. The stored row wins.
- Attempts and reviews stay separate in the live view. Today `RecordOcrEntryLocked` replaces the attempt with its review, and the page drops reviews. From reading the code, a reviewed shot can leave the live dashboard until history is refreshed. I have not reproduced this in the app.

## Units and empty values

- A unit is part of the name: `Ms`, `Px`, `PxPerMs`, `Bytes`, `Ticks`. `Share` runs from 0 to 1.
- **Null means not measured or not known. Zero means measured as zero.** Every field that can be null says what null means in the dictionary.
- A share of no rows is null and never 0%. A predictor that runs no model has null inference time, although the current snapshot reports 0. A counter that runs backwards gives null and marks the interval `counterReset`.
- `confidenceP50` is the nearest-rank median of the valid observations in one interval, and `confidenceSamples` says how many there were. Without any, it is null. Intervals never overlap, and medians are never added up or averaged.
- NaN and infinity become null. Import invents nothing: an unknown mode, save outcome or actor stays null.
- A missing field and an explicit null both read as null. The stored payload keeps the difference, and it stays inside Studio.
- A comparison with null is false. The exceptions are `ne`, where null counts as different, `in`, which can list null, and `isNull`. No third "unknown" result exists, so a SQL version must handle null explicitly.
- Percentiles use the nearest rank, as in Codex's limits. `XboxStreamSession` averages the two middle values, so its median can differ slightly.

## Saved, lost and changed

- **Queued is not saved.** An event is acknowledged when its transaction commits. `status.history` shows the last committed sequence, the backlog and every loss.
- **Two lanes.** Attempts, reviews, changes and connection events use `keep`. Periodic counters use `sample` and are dropped first. A full `keep` lane returns `overflow`, adds to `lostEvents` and leaves a gap record. Nothing disappears silently.
- **Producers** hand over a finished UTF-8 payload that they no longer change. Up to 65,536 bytes is accepted. One byte more is rejected and counted. The largest saved entry is 9.5 KB. Nothing is serialized on the poller or release thread.
- **Power loss.** SQLite's documentation says that in WAL mode a committed transaction survives an application crash at any `synchronous` setting. With `NORMAL` it can be lost in a power cut. `FULL` avoids that at the cost of a sync for each commit. Codex chooses in 1.1 and records the choice.
- **Raw screen text** is removed before a row is stored. See `discard` in the dictionary.

| `saveOutcome` | When, in `HandleOcrFeedback` |
|---|---|
| `persisted` | The new value is in use and the settings file was written |
| `sessionOnly` | The new value is in use and the add-on asked not to save it |
| `saveFailed` | The new value is in use and writing the settings failed |
| `rejected` | The result or controller session had changed, so nothing was applied |

An attempt that proposed no change writes no `CalibrationHistory` row. Today this outcome exists only inside the message text, so Codex adds a field when the entry is built. `actor` is `autoTune`, `review`, `rollback` or `user`.

## Incomplete joins

| Case | Rule |
|---|---|
| Attempt and stream interval | Same connection, same clock, and the moment lies inside the interval gives `matched`. No connection gives `noConnection`. On a known connection, a missing time, another clock or a missing interval gives `gap`. The nearest interval and the time the result was read are never used instead. |
| Review whose attempt is missing | Kept, with its `attemptId`. This link cannot be a hard foreign key. |
| Clip and attempt | Joined by the run and receipt in the clip's report. No match is guessed from time. |
| Clip whose attempt is missing | The link is ignored while the row is missing. It cannot be listed or opened through that attempt. |
| Clip without a full recording | Allowed |
| Evidence file | `local`, `archived`, `offline`, `partial`, `missing` or `expired`. A missing path does not prove the file is lost. |
| Add-on removed | Its rows stay readable, because the store keeps the schema that wrote them |

## Versions

| Version | Now | Goes up when |
|---|---|---|
| Contract revision | 3 | A field, ID or rule here changes |
| Runtime contract | 33, then 34 | Studio gains `IHistoryPlugin`. 33 is the current maximum. |
| `GameUiHost.apiVersion` | 1 | Not in this project |
| Store schema, `PRAGMA user_version` | Starts at 1 | Studio's tables change |
| Add-on schema | Starts at 1 | The add-on's fields or segments change. Each row keeps the version that wrote it. |

A field whose meaning changes gets a new name. A store newer than Studio is not opened for writing or upgraded. Studio reports `unavailable` with `newerStore`, and play continues.

## File assignments

One writer for each file. Ask the owner for a change in someone else's file.

| Owner | Files |
|---|---|
| **Codex** | Studio: `DesktopVisionService.cs`, `DesktopWindow.xaml.cs`, `StudioRuntime.cs`, `Core/VisionGamePlugin.cs`, `Core/GamePluginPolicy.cs`, `Core/GamePackManifest.cs`, `Core/InstalledGamePlugins.cs`, new `Core/History*.cs` and `Desktop/DesktopHistory*.cs`, project files and migrations, `XboxRemoteConnection.cs`, `XboxStreamSession.cs`, `VisionSession.cs`, `VisionPerformance.cs`, SDK documentation and the publisher. Workspace: `scripts/verify-database-phase0.mjs`, `scripts/review-database-phase0.mjs` and the Phase 0 handoff. |
| **Claude Code** | Studio: everything in `DesktopUi`, including the add-on page wrapper, `GameRecorder.cs`, `RecordingMover.cs`, `DesktopRecordingFolders.cs`, `DesktopGameRecording.cs`, `ShotClipRecording.cs`, `VisionDiagnosticRecorder.cs`. Marketplace: add-on pages, the feedback session, a new Marketplace history schema, Autopilot events and packaging. Workspace: the checklist, this document, `scripts/database-contract/` and its verifier. |
| **Gemini Neon** | Workspace: `scripts/database-fixture/`, its Phase 0 handoff and standalone analysis. Offline training tools. |

| Task | Starts from | Returns |
|---|---|---|
| 1.1 to 1.3, Codex (1A) | `HistoryContract.cs`, `Clocks`, `ClockAnchors`, `Sessions` and the lanes above | A writer whose offers never wait, with visible counters |
| 1.4, Claude Code (1B) | The timing add-on part of `dictionary.ts` | A Marketplace history schema with the same fields and segments |
| 1.5, Codex (1C) | `contract.ts` | The same rows in the same order as `reference.ts`. It may work differently inside. |
| 1.6, Codex (1C) | Identity, sessions and null rules above, `importLine` in `reference.ts`, and `HistoryIds.Saved` and `KeyOf` in C# | An import that adds nothing when repeated |
| 1.7, Gemini Neon (1D) | `dictionary.ts` and its own fixture, not `reference.ts` | An independent count |

## Performance limits

I confirm [Codex's limits](AccessRelay-Database-Phase0-Codex.md#performance-budget-for-task-05) as the targets for implementation, with two additions that Codex accepted in 0G.

1. **Compare off with off first.** Startup alone varied from 1,889 to 2,725 ms between warm launches. If two runs with the database off differ by more than a limit, that measurement cannot show a pass. Report it as inconclusive.
2. **The Dashboard has no baseline yet.** Its startup and memory limits cannot be judged until one matched run with the database off succeeds. Native Home does not stand in for it.

## Evidence

Fixture and replay results. No live session, installed build or database was tested, and no speed was measured.

| Check | Result |
|---|---|
| Current source | UI API is 1, runtime contract 34 is free, all 74 fields said to exist in Studio were found in the code. 46 more are assigned to the task that adds them. |
| Gemini Neon's fixture | 5,407 records give 5,367 attempts, 40 reviews and 222 sessions. 4,908 graded, 1,225 green and 2,941 clean, as Gemini expects. Two places differ from the page's order because of equal times. |
| Saved history, replayed at 21:00 | 7,529 records are 7,500 attempts and 29 reviews. No ID collides, importing the file twice adds nothing, and 318 sessions come from 94 runs. |
| Meaning of graded, green and clean | Same answer as the current page on every saved record (6,260, 4,029 and 3,023) and on 26,880 combinations |
| Newest 50 graded shots | All 25 profile and mode combinations match. Five of them need records the current page cannot see. |
| C# and TypeScript | Same IDs and segment counts for both files. Same ID, or same refusal, for 118 lines with odd runs, receipts and times, for all 65,536 one-character runs, and at the payload and clock limits. |
| Leftover links | Refused before the row is saved, after it is cleared, and when only another shot or another owner has a row. A valid clip and Studio's own recording still open. |
| Deliberate mistakes | 42 of 42 broken versions were caught, 5 of them in the C# types. |
| Codex's checker, unchanged | 33 of 34 pass, including both findings. The last one compares the fixture's revision, 2, with 3. |
| Codex's checker, scratch copy that accepts 2 | 34 of 34 pass. This is my own test and does not replace Codex's retest. |

The game is still adding shots, so later runs show higher counts. Use the fixture for exact results.

```powershell
dotnet build ./scripts/database-contract/csharp/HistoryContract.csproj -c Release --artifacts-path $env:TEMP/history-contract -p:NuGetAudit=false
node ./scripts/verify-database-contract.mjs --history ./scripts/database-fixture/data/shot-feedback-history.jsonl --csharp $env:TEMP/history-contract/bin/HistoryContract/release/HistoryContract.dll
```

Leave out both options for the examples alone, or give `--history ./AccessRelayStudio/Run/ShotFeedbackHistory.jsonl` for the saved history. The check reads files only and prints counts, never names or IDs.

## Handoff

**0F, Gemini Neon.**

1. Set the contract revision to 3 and regenerate the manifest. All existing expected results stay the same.
2. Add saved lines with an unusable key, as attempts and as reviews: a run that is missing, empty, a space, U+FEFF or U+0085, and a receipt that is missing, 0, -1, 1.5, `"1"` or 9007199254740992. Each is kept under the hash of its line, has no session and splits none.
3. Add two different lines with the same run and receipt 0. They are two rows and no conflict.
4. Add `3.0` as a receipt. It gives the same ID as `3`.
5. Add a time without an offset and 30 February. Both lines are malformed.
6. Add links without a row, linked before the row is saved and left behind after it is cleared. Listing gives `ready` with no items, and opening gives `badRequest` with `evidenceId`. Keep a valid link next to them, and a Studio recording that still opens for Studio.

**0G, Codex, after 0F.** `review-database-phase0.mjs` passes 33 of 34 as it stands. The last check passes once the manifest says 3. No signature changed. `HistoryIds.IsKey`, `KeyOf` and `Saved` are new in C#.

Please look at the three choices under "What changed in revision 3". The rule for saved times goes beyond your findings.

**1A may not start yet.** It needs 0F and a recorded pass from Codex in 0G. I wrote these contracts, so I cannot approve them.
