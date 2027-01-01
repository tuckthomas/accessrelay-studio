# Offline controller parity

The isolated [controller replay](rust-verification-results.md#controller-replay) matched across 77,684 scheduler events. Physical accessibility devices, full script composition and output latencies on real routes require separate checks.

## Windows comparison

Place the matching Experimental `AccessRelay.MediaEngine.dll` beside the verification executable in an isolated directory. Run `WindowsVerification.exe --rust-control-replay` there. Record the Studio commit, engine build identity, command, exit status and first failure, if any. Keep the verifier separate from the Stable installation and an active play session.

[WindowsVerification](../../src/AccessRelayStudio/WindowsVerification/RustControlChecks.cs) feeds identical synthetic input, prediction, clock and handoff events to `ControllerOutputArbiter` and the size-checked [native replay export](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/control/replay.rs). It starts no live controller, network session, output route or model. The normal DLL compatibility check can probe D3D12 hardware. The scheduler cases and the included [Lua comparisons](rust-lua-parity.md) reuse the first successful probe. A failed validation still throws and is never cached.

The 50 controller timelines cover the following cases.

| Reference | Cases |
| --- | --- |
| `InputSchedulingVerification` | All 20 control IDs and eight stick directions. A sampled press precedes its poll by one tick. Manual release cancels the first attempt. A fresh activation completes the next stroke while preserving left-stick movement. |
| `InputSchedulingVerification.TapActivation` | Paddle pulse, right-stick direction and button taps. A second tap leaves the active shot intact. Completion returns to rest. A fresh attempt is cancelled on disconnect. |
| `VisionVerification` | All five stroke curves, on-time and late button releases, manual cancellation, stale shot token, mismatched session generation, out-of-order forecast, obsolete wake and physical release latch. |
| `VisionVerification.PredictionRejectionAndFreshness` | Invalid or non-finite confidence, uncertainty and timing, tracking loss, a pre-press capture, a future completion, stalled physical input and frozen video. |
| Virtual trigger | Releasing a virtual hold cancels its pending stroke without a physical press. |

The release timelines use a 10 MHz clock. The remaining timelines use one tick per millisecond. Compare every pad field, due tick, shot token and cumulative accepted, rejected, missed and cancelled counts exactly after every event. A prediction must also return the same decision. A mismatch includes the case, event index, tick and values from both implementations. The reference assertions fail independently if the scenario never exercises the intended behavior.

## Native cases

The Windows Rust library test filter `control::replay::` selects the following modules. The native cases use deterministic samples. The movement fixtures allocate a private control port with Windows synchronization events and a synthetic policy expiry. No reader, route or inference worker is attached.

- `tests` and `ownership` exercise a single release with a held-button latch, late wake, stale generation, Stop, failed handoff, device replacement and rejected clock order, flags and event kinds.
- `accessibility` follows `RuntimeAccessibilityChecks` for sticky buttons and triggers, smoothing reset, immediate deadzone return, reserved buttons and held input across suppression and reconnect. It checks navigation debounce, ambiguous presses, the 32-event history, reset generations and co-pilot ownership of axes, triggers and shared buttons.
- `movement` follows `MovementVerification` and `AutopilotVerification` for release before activation, left-stick takeover, fresh right-stick evidence after recentering, pose expiry, seven manual takeover channels, a wireless virtual hold, a wired disconnect and the 200 ms neutral and two-second stop thresholds.

## Companion disconnect

Two additional cases live outside the replay filter. `control::devices::tests::companion_loss_marks_only_the_same_primary_and_only_once` checks reader identity and rejects replacement devices, changes in keyboard ownership and companion-only buttons. `control::runtime::copilot_cases` checks the release gate after the companion drops. It keeps an existing primary A hold, releases the companion's stick, and rejects a simultaneous new B press, lost samples, suppression and reconnects.

The controller still retires the old command epoch and clears automation on companion loss. Only eligible digital buttons held by the same primary in both physical reports and present in the last accepted output can remain down. That set can only shrink until the controller returns to neutral. Menu chords, Guide, analog controls, sticky and scripted buttons remain outside this exception.

## Coverage limits

The Windows comparison uses the scheduling boundary. The accessibility and movement cases exercise production Rust state machines against expected values derived from the managed fixtures. They do not execute both implementations on one shared trace. The companion disconnect path through the actual reader, release gate and output writer still needs an end-to-end comparison.

Separate evidence is required for public Studio commands, switch focus and screen-reader feedback, physical and virtual device reconnects, F9 and Stop All during acquisition, real wireless sleep, simultaneous menu and script activity, capture gaps, randomized stroke variation, rumble, audio cues, delayed handoffs, and CPU or GC pressure. Keep the managed fixtures available until those checks have been completed.
