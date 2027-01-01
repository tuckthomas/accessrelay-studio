# Whole-game recording in Experimental

The Capture page, player menu and optional whole-game diagnostics use one desktop recording lease. The lease exposes immutable status updates and a completion task to the UI and shutdown path. Recording starts asynchronously. A stop during startup cancels setup or closes the returned ticket if the writer has already started. The selected folder is protected from moves and deletion from startup through finalization.

## Source and controller ownership

The original engine ID and a per-recording ticket identify one native writer. An Xbox game receives compressed packets directly from the selected media session. A window game owns an independent Windows Graphics Capture observer bound to the selected HWND and process ID. Closing preview or stopping shot diagnostics leaves the game active. A closed video source ends the recording with the available media. A replacement Xbox session never takes over an existing video file.

The writer owns the input and video subscriptions. The process registry retains weak references to the live job and subscription guard, plus the final status and thread handle. When a controller owner changes, publication replaces only the input link. Late submissions from an older owner are discarded. Status and stop commands validate both original identifiers even after that engine has closed.

The version 1 manifest keeps the existing segment and CSV layout. Each segment identifies the encoder used. The manifest also records controller handoffs and controller timing gaps longer than 250 ms as performance-counter intervals. Status reports an active pause and the longest recorded gap. A gap describes elapsed time. Dropped-input counters count observed losses. Video keeps running during a controller handoff.

## Verification

The source fixtures in the native game recorder cover observer lifetime, video subscription retention, idempotent controller replacement, stale input rejection, gap reporting and release of old listeners. The isolated game recorder, pressure and round-trip cases passed. See [evidence and scope](rust-verification-results.md#recording). Full device and storage measurements remain open.

On an isolated replay, start a game from both the player and Capture page. Close and reopen preview, stop diagnostics, toggle the output route and reload a profile. Confirm the game ticket and original video source remain unchanged. Inspect both CSV timelines and the manifest, then verify playback across segment boundaries. Repeat with the selected window and both hardware encoder paths. Check source loss, a stop during startup, a denied destination, low disk space, a slow encoder, an immediate restart after finalization and application shutdown. Confirm that active folders remain protected from move or delete operations.
