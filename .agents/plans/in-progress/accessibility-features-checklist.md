# AccessRelay Studio — New accessibility features

Planning only · 2026-12-31 · All work remains open.

Related plans · [Other workstream](ui-accessibility-ada-checklist.md) · [Marketplace counterpart](https://github.com/tuckthomas/accessrelay-marketplace/blob/main/.agents/plans/in-progress/accessibility-features-checklist.md)

Studio owns reusable input, processing, output and profile services. Marketplace owns optional devices, model providers and game-specific interpretations. Phase 1 is covered by the separate UI plan. Each phase below is a proposed development milestone.

## Phase 2 · Shared Rust runtime and accessibility events

- [ ] Reconcile existing switch scanning, sticky controls, tremor filtering, Co-pilot, voice commands, feedback, OCR, narration and [beta captions](../../../docs/voice/live-captions.md) with the Rust migration. Preserve current profiles and settings.
- [ ] Define a game-neutral provider contract for capabilities, timestamps, confidence, coordinates, source, session, expiry, cancellation and model health. Keep capture, inference, tracking, filtering and routing in Rust. Expose configuration and bounded status updates to the UI.
- [ ] Share capture frames and model outputs across subscribers. Bound queues, drop stale work, prioritize physical input and stop commands, and suspend unused models. Benchmark CPU, GPU, memory, frame drops and p50/p95 input and cue latency on the 3800X baseline.
- [ ] Route one event independently to speech, spatial sound, Braille, visual overlays, controller or wearable haptics, communication and authorized controller assistance. Support per-event priority, intensity, repetition, cooldown, interruption and mute.
- [ ] Replay a countdown threshold event through multiple outputs. Verify one detection, no duplicate announcements, correct expiry and cancellation after profile changes, disconnects and Stop All.

## Phase 3 · Personalized capability profiles and adaptive controls

- [ ] Offer a skippable guided assessment of finger and switch control, sustained holds, reaction time, stick range, strength, precision, head movement, facial gestures and repeatable vocalizations. Accept manual settings and rest breaks.
- [ ] Save comfortable ranges, reliable gestures, timing, preferred outputs and unavailable inputs. Generate per-game layouts for left hand, right hand or mixed devices. Preview conflicts, allow edits and restore prior settings.
- [ ] Coordinate with [alternative input work](alternative-gaming-inputs-checklist.md). Calibrate HID axes, button boxes, pedals, footboards, multiple switch interfaces and proportional sip-and-puff. Avoid virtual input loops.
- [ ] Add adjustable digital-to-analog ramps, trigger pressure, context-sensitive layers and accessible layer feedback. Release held actions on mode changes.
- [ ] Distinguish sudden involuntary motion from intentional movement. Compare spasm filtering and fatigue suggestions against existing smoothing. Require opt-in and reversible changes.
- [ ] Extend Co-pilot with invited remote caregiver assistance, scoped configuration and control permissions, visible session state, immediate local revocation and neutral output on disconnect.

## Phase 4 · Gaze, face and body

- [ ] Accept webcam and dedicated gaze coordinates for movement, menus, camera and targeting. Support dwell, confirmation, recentering, pause and calibration drift checks.
- [ ] Map head rotation, blinks, eyebrows, smiles, jaw and cheek gestures plus shoulder, elbow, wrist and knee motion. Calibrate available movements independently.
- [ ] Test accidental activation, low light, occlusion, glasses, lost tracking and recovery. Provide an independent stop action and avoid storing raw camera data by default.

## Phase 5 · Visual access

- [ ] Build a universal game reader using OCR for exact text and numbers, selected-item recognition for menus, object detection and temporal tracking. Read dialogue, inventory, objectives and notifications on demand or on change.
- [ ] Separate optional local vision-language descriptions from time-critical detection. Report unknown or stale observations and allow repeat, pause and interruption.
- [ ] Provide spatial landmarks, obstacle and objective cues, visual-to-haptic patterns and refreshable Braille output. Verify menu navigation without sight and without competing narration.
- [ ] Extract, magnify and relocate individual HUD regions. Support central placement for peripheral field loss, high contrast, object outlines and custom color transforms including protanopia, deuteranopia and tritanopia presets.
- [ ] Evaluate flash detection, brightness attenuation and reduced effects on controlled recordings. Measure delay and missed events and document display paths outside Studio's control.

## Phase 6 · Hearing access

- [ ] Preserve the existing 16 kHz mono caption path. Add a separate pre-downmix stereo or multichannel tap where available. Retain channel timing and omit direction when evidence is insufficient.
- [ ] Route footsteps, alarms, vehicles, whistles and other recognized events to direction and intensity indicators or distinct vibration patterns. Test overlapping sounds and mono fallback.
- [ ] Add caption translation, dialogue isolation, independent ear profiles, frequency remapping, dynamic range compression and visual transmission and speech-quality feedback. Verify channel balance, clipping, latency and chat routing.

## Phase 7 · Communication

- [ ] Provide an AAC tile board and eye-controlled keyboard with switch scanning, predictive phrases and contextual replies. Preview and confirm outgoing text or synthesized chat audio.
- [ ] Extend personalized sound vocabularies, atypical speech recognition, optional stutter processing and speech restoration. Compare recognition accuracy and preserved meaning with each participant.
- [ ] Support consent-based voice banking, reference voice recovery, deletion and selectable fallback voices. Test virtual microphone and Remote Play routing without feedback loops.
- [ ] Accept supported sign or gesture predictions as editable text with explicit confirmation before speech.

## Phase 8 · Cognitive support and shared control

- [ ] Provide simplified controls, sensory reduction, reading assistance, stepwise instructions and accessible prompts showing the user's actual mappings.
- [ ] Offer objective reminders, recent dialogue and location history, session continuity and adaptive tutorials with configurable retention and clear-history controls.
- [ ] Offer opt-in reaction-time assistance and shared control. Separate information, suggested action and authorized execution. Respect manual override and per-profile limits.

## Phases 9–10 · Research and acceptance

- [ ] Phase 9 — Evaluate surface EMG, tongue controls, wearable haptic navigation, partial-motion prediction and personalized fusion of gaze, muscle, facial, voice and physical inputs. Compare against each single input and reject ambiguous commands.
- [ ] Phase 10 — Prototype isolated BCI, silent speech and voluntary attention or neurofeedback interfaces using recorded data before player trials. Record feasibility, calibration burden, false activations and reasons to defer.
- [ ] For every phase, test representative players and devices, document comfort, task completion, false actions, latency and recovery. Require explicit consent for sensitive data, local processing by default and deletion controls. Verify loss of any provider leaves emergency controls available.
