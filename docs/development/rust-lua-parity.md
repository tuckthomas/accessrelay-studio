# Offline Lua comparison

The opt-in Windows verifier and native unit fixtures share [a synthetic controller timeline and Lua examples](../../src/AccessRelayStudio/WindowsVerification/Fixtures/lua-parity.json). All inputs are checked into this repository. The fixture never enumerates saved user profiles or loads installed game add-ons.

## Entry points

Place the matching Experimental `AccessRelay.MediaEngine.dll` beside the WindowsVerification executable in an isolated verification directory. Run `WindowsVerification.exe --rust-lua-replay` there. The switch resolves only the local, non-linked DLL and calls the existing `ar_engine_rehearse_v1` export with size-checked input and result layouts. It skips the media capability probe, which can inspect GPU hardware. It never creates a live engine session, physical input reader, soundboard or output route.

The broader `--rust-control-replay` suite reuses these comparisons through the production wrapper and retains its existing ABI and hardware capability checks. The native `control::scripts::parity::shared_lua_rehearsal` unit case is marked ignored for explicit opt-in. Its adjacent tests cover multiple cue ordering, overflow and same-sample coroutine handoff. No extra rehearsal export ships with Studio.

## What to compare

- The shared timeline uses four millisecond polls with physical changes, a disconnect, a held button on reconnect and fresh presses on coroutine completion. Each example includes expected output and side effects at named timestamps.
- WindowsVerification compares the native pad against `LuaSimulation.Run`, the editor and MCP rehearsal implementation. Its trace contains changes only. The verifier also samples `MacroEngine` on every tick to compare control ownership, phase, elapsed time, completion, review, failure and virtual holds when the pad stays unchanged. A rejected script must fail on the same sample. Error wording can differ between interpreters.
- The saved profile uses the production `ProfileStore.Load` deserializer against one synthetic file. Built-in scripts and the new-script template come from Studio. For each persisted timing kind and a sparse recording, the verifier compares the original plan and its generated Lua representation on identical inputs.
- Additional samples cover trigger thresholds, paddle edge priority, manual overrides, practice triggers, cancellation, calibration claim flags, reset, tuning and a moved action supplied by an in-memory test provider with a deterministic pose signal.
- The v1 result reports the latest accepted sound ID. The native unit cases compare the complete ordered sequence, including two coroutines finishing and starting on the same tick. Each sample retains up to 64 requests. Additional requests and failed queue submissions contribute to the controller's lost-event counter. No audio plays during rehearsal.

## Remaining validation

The release verifier matched 34 comparisons over 1,206 samples. The shared Rust rehearsal, budget checks and cancellation cases also passed. See [VM pause timing](rust-verification-results.md#lua-timing). The examples use synthetic signals and practice flags. End-to-end calibration, plugin installation, live hardware, queue pressure under concurrent playback and parity on approved private recordings require separate validation.
