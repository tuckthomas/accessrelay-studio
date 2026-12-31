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

## Integration checks from the source review

Baseline [Studio 35a1fa5](https://github.com/tuckthomas/accessrelay-studio/tree/35a1fa52545bea51d74388bc64de1572bd635cf9). Complete these alongside the indicated phases.

### Phases 2–3 · Ownership, persistence and recovery

- [ ] Map provider types to the [current extension contracts](../../../docs/extensions/installed-game-plugins.md). Identify missing interfaces for adaptive inputs, sensors and output devices before Marketplace packaging. Keep UI API 1 distinct from runtime contracts and test a neutral fixture without game-specific imports.
- [ ] Define which preferences belong to the person, attached device, controller profile, game or session. Reconcile [ProfileStore](../../../src/AccessRelayStudio/Core/ProfileStore.cs), device-bound gameplay switches, editor-local scan settings and per-profile voice commands. Test profile duplication, export, import on another PC, deletion and restoration without silently enabling devices or exporting biometric samples.
- [ ] Specify a precedence matrix for physical controls, Co-pilot ownership, gameplay switches, adaptive devices, sticky buttons, smoothing, scripts, voice pulses and vision output. Preserve physical tie-breaking and held buttons. Test opposing axes, simultaneous release, topology changes and neutral rearming against the [controller pipeline](../../../docs/controller/controller-accessibility.md).
- [ ] Define which raw, merged and assisted inputs appear in recordings and playback. Avoid recording a generated action twice or replaying assistance as fresh sensor input. Cancel interrupted takes and exclude unapproved caregiver or sensor data.
- [ ] Exercise PC virtual output to Remote Play handoff, streaming loss, reconnect, suspend, resume and unexpected provider exit. Prevent held commands from reaching the wrong destination. Give users an accessible stop independent of the failed input and require deliberate resumption.
- [ ] Extend [AccessibilityFeedback.cs](../../../src/AccessRelayStudio/Core/AccessibilityFeedback.cs) with bounded per-output scheduling. Preserve generation and connection invalidation, deduplication, played/dropped counters and the existing controller rumble ceiling. Test interference with game rumble, single-motor devices, unavailable motors, cue replacement and actual motor stop.

### Phases 4–8 · Capture, audio and communication

- [ ] Separate player-facing camera coordinates and permission from game capture. Reuse [pose selection and recovery](../../../docs/vision/pose-models.md) where appropriate. Benchmark simultaneous camera and game inference, camera mirroring, device changes, CPU fallback and loss of optional models.
- [ ] Reproject OCR, gaze, HUD and directional cues after crop, aspect ratio, resolution, DPI or monitor changes. Keep external overlays out of inference and recordings by default. Verify protected or unavailable frames suppress stale guidance.
- [ ] Test both Xbox media engines and PC playback independently. Document the pre-mute Xbox tap, default device changes and mixed desktop audio. Prevent synthesized chat, narration, feedback tones and translated captions from recursively triggering voice commands or captions. Retain recognition of deliberate clicks and hums.
- [ ] Define cue routing for private headphones, outgoing chat and local speakers. Offer a mono-compatible direction alternative, independent channel checks and prompt cancellation of queued AAC speech. Test a missing microphone, unavailable chat route and output device replacement.
- [ ] Separate temporary transcripts, saved voiceprints, voice banks and cognitive session history. Specify opt-in retention, clear and delete semantics, offline behavior and excluded exports. Verify model or language changes reset speaker attribution without losing unrelated settings.
- [ ] Establish per-device acceptance budgets from unassisted baselines. Record sensor-to-action and observation-to-perceived-cue delay separately, including physical audio and vibration tests. Confirm optional assistance can shed load without degrading primary input.
