# Alternative gaming inputs in Controls

31 December 2026. The first increment is implemented. Device acceptance is pending. Studio core owns the input path. The first increment covers one keyboard-emulating switch interface at a time, including adaptive switches, foot pedals and sip-and-puff interfaces configured to emit supported keys. A gamepad is optional. Devices already recognized as gamepads continue to use Device & Input and Co-pilot controllers.

## First increment

- [x] Add an Alternative inputs card under Controls > Accessibility. Explain how to choose between a gamepad, a keyboard switch interface and Studio navigation.
- [x] Identify the intended device and key with an explicit, time-limited switch press in the editor. Use an opaque device identifier. Exclude Elite paddle keyboards, unrelated devices, text keys and Studio recovery shortcuts. Never record typed text.
- [x] Let users add, change and remove assignments to buttons, D-pad directions, stick clicks and full-pressure triggers. Reject duplicates and invalid settings. Provide accessible labels, connection status, save and discard.
- [x] Save local mappings separately from exported controller profiles. Require explicit enablement each launch. Keep ordinary input unchanged by default.
- [x] Share the existing Windows Raw Input registration. Preserve short taps, ignore auto-repeat and release held state on removal. Keep gameplay switches quiet while the editor has focus so setup and scanning remain usable.
- [x] Merge switch input with manual controller input before sticky controls, scripts and recording. Preserve stick axes, share held buttons, cancel conflicting D-pad directions and retain primary navigation and rumble ownership.
- [x] Protect recording sessions, clear stale input on reconfiguration and require release after stops. Avoid starting output just because a switch was configured.

## Verification and delivery

- [x] Exercise device isolation, key filtering, press/release, simultaneous inputs, disconnects, settings persistence and invalid configurations with automated tests.
- [x] Test the Controls workflow, run UI guardrails and document setup and limitations. All 32 Controls and guardrail tests passed. The ownership scan flagged unrelated database and caption plans.
- [ ] Publish the complete local working tree with the repository publisher and verify the installed beta.
- [ ] On hardware, test switch-only and mixed gameplay, reconnect while held, F9, keyboard scanning, Remote Play, and local virtual output. Check Narrator and high contrast.

## Later device coverage

- [ ] Evaluate unmapped HID joystick and button-box layouts with physical samples, including axis calibration and virtual-device exclusion.
- [ ] Evaluate pointer, head-tracking and eye-gaze inputs with dwell selection, recentering and an accessible pause action.
- [ ] Validate additional switch protocols and multiple simultaneous interfaces with players using the devices.
