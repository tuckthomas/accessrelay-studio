# Native vision worker interface

The [canonical Rust header](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/live_v3.rs) is the reference for field order and the numeric flags. Marketplace packages copy it into `native/src/live_v3.rs`. The package builder compares the files after newline normalization. The revision is separate from the installed pack schema, managed SDK contract and media DLL ABI.

## Setup and lifetime

Studio validates the installed pack and cached image first. The plugin root owns profiles, preferences and the profile-scoped evidence store. The engine borrows the verified `ar_vision_provider_v3` address and the exclusive root during setup. It pins that module from its address, compares every size in `Layout`, checks capabilities, and opens a new worker for each selected service. The setup input contains the profile ID and settings as UTF-8 JSON and is limited to 4 MiB. The DLL never owns the host's setup buffer. There is no provider lookup by DLL name, manifest path or search path after setup.

One worker has exclusive access to each child. No child borrows the root. Stop admitting frames before closing a worker. Join it before releasing the last module reference. Only the plugin that created a child may free it. Errors never unwind across the boundary. A missing or mismatched provider blocks the native session. A panic or corrupt reply stops the affected worker. The managed observation path remains a replay reference until parity is recorded.

## Observation

The C layout uses 64-bit little-endian pointers, byte lengths for UTF-8 and pixels, element counts for arrays, IEEE 754 doubles and signed 64-bit QPC timestamps. Zero denotes an absent optional timestamp. Source PTS uses nanoseconds and an explicit presence bit, so zero is a valid first timestamp. Optional numbers and regions require the corresponding presence flag. Strings carry the byte count and no embedded zero.

The caller lends one complete immutable BGRA surface with positive stride and optionally one classification word per eight pixels, rounded up within each row. It also lends up to 1,024 chronological movement samples, 64 people with 17 keypoints each, 256 detections and 256 recognized text lines. The input and writable ranges must be disjoint and remain valid until return. A plugin can copy numeric history and prior poses. It cannot retain any pointer. The host preallocates result slots for 96 tracks and 64 polygon vertices. The caller validates response counts, coordinates, flags, UTF-8 and finite values before consuming them. No heap allocations cross the interface.

- A predictor returns an observation plus at most one decision. A missing forecast leaves the prior decision alone. An invalidation cancels it. A replacement, withdrawal, continuation or absolute backup retains its original generation, token, capture time and sequence.
- Tracking can first request OCR, then return a search crop, then consume people from the exact same frame. A direct anchor can skip the plan. A loss of identity cannot silently pick another subject.
- Scene analysis labels the supplied people or provides a prior pose by value. Only current evidence in automatic mode can drive decisions. An observed empty list and an unavailable model have distinct states.
- A source change opens a new generation. A gap on the same source can request bounded timing advice. Reset clears temporal state without making an old sequence valid again.

## Rollout

Use both migration branches. Build the plugin into isolated artifacts and install only into Experimental after validation is authorized. Keep the enrolled package and its profile data separate. Record both candidate revisions with the replay results. Check forecasts, absence, identity, ordering, prior poses, deadlines, cancellation, malformed lengths and incompatible providers. The source comparison cannot establish what an already-built DLL exports. Runtime negotiation is mandatory even for a package staged with `--skip-build`.

## Feedback and environment

Revision 3.2 adds a separately negotiated policy table. It accepts a scoped run, profile and action identity during setup. The policy worker uses its own monotonic sequence. The host samples a heading between OCR reads, then submits only recognized lines with normalized local bounds for a grade. Environment checks borrow tightly packed BGRA from the requested crop. Confirmation counts apply to a single control and option pair. A new source clears candidates.

A grade belongs to one completed attempt and must start after completion. The provider can propose separate corrections. The controller validates each against the active generation, accepted output, current values and stream stability. A timed-out request cannot change the next attempt. Reviews reference the last completed attempt in the same session and use current values. Only the commit call can return a history document, bounded at 256 KiB. The host echoes the actual decision and correction. A 32-entry queue separates the reader from profile writes and reports overflow. A session-only decision never updates stored preferences.

Revision 3.3 adds a bounded, configuration-only `GRADE_CHANGE` message. It carries the run ID, profile ID, action key and the current feedback preferences. A provider must reject a different owner, a repeated sequence, image or line data, or more than 512 KiB of preferences. The host applies the newest edit on the feedback worker. A capture lease prevents a stale UI command from entering a replacement capture, and the controller checks the edit time again before accepting a proposed adjustment. A grade from before the change can still appear in history without replacing the new preferences. Frame observations use the original typed data path.
