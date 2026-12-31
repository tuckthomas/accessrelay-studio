# Voice Designer MCP checklist

**Status** — Planned, 31 December 2026. Implementation and validation are pending.

**Goal** — Turn a reference sound, a description, or a relative change into a personalized, auditionable AccessRelay Studio voice preset. With a known target, Studio should measure the differences and correct them automatically. The user should only need to supply a short voice sample and choose whether to keep the result.

## 1. Choose the workflow

| Starting point | Example request | Expected behavior |
| --- | --- | --- |
| Reference matching | “Make this voice sound like Donald Duck.” | Use a selected reference clip, a voice library entry with audio, or a measured acoustic profile. Compare each render to that target and correct the remaining differences automatically. |
| Descriptive generation | “Deep, intimidating, and gravelly.” | Translate the description into ranges for pitch, resonance, texture, and dynamics relative to the user's voice. Offer distinct candidates where the description allows several interpretations. |
| Conversational refinement | “Less robotic, more raspy, slightly deeper.” | Start from the selected candidate or current preset. Adjust the requested qualities while preserving unrelated settings and any locked controls. |

- [ ] Resolve named targets against available local references. When only a name is available, label the result as a descriptive approximation and offer the option to supply a reference.
- [ ] Keep the dry sample, selected candidate, target, and revision history together. Allow switching workflows without starting over.
- [ ] Let an explicit preference override the corresponding part of a reference. For example, preserve the reference's texture while making the result deeper.
- [ ] When no reference or clear preference exists, offer contrasting previews. Use the user's selection to narrow the next search.

## 2. Capture one reusable sample

- [ ] Add a Studio-controlled **Record sample** action with microphone selection, level feedback, stop, retake, and clear. Support an existing clean speech clip as an alternative.
- [ ] Keep a dry copy before processing. Existing `VoiceRecording` takes contain processed audio. Preserve their playback behavior and avoid applying effects twice.
- [ ] Check both source and reference for sufficient voiced speech, clipping, background noise, and overlapping speakers. Explain any issue and request a replacement only when needed.
- [ ] Keep audio and derived features local and in memory by default. Pass opaque sample IDs and measurements through MCP. Clear temporary material on discard, expiry, or session end.

## 3. Measure the source and target

- [ ] Measure pitch distribution and variation, formants, resonance, spectral balance, harmonic structure, breathiness, roughness, and loudness dynamics. Record confidence for each measurement.
- [ ] Estimate nasality and articulation only where the sample supports them. Identify pronunciation or delivery differences that the effects cannot reproduce.
- [ ] Compare aligned speech segments when both clips use the same words. Otherwise compare distributions across similar voiced and unvoiced segments. Avoid scoring differences in wording, pauses, or recording gain as vocal differences.
- [ ] For descriptive requests, define a direction, acceptable range, and priority for each requested quality. Keep unmentioned qualities near the baseline. Never report reference similarity without a measured reference.

## 4. Optimize locally

- [ ] Use one local optimizer for all three workflows. Keep individual render and scoring iterations inside Studio so conversational round trips do not determine search speed.
- [ ] Read the current `VoiceSettings` and `VoiceEffects` limits, units, bypass states, dependencies, and mutually exclusive controls. Cover pitch, timbre, mix, gain, Cleanup, Character, Space & Tone, and both EQ stages.
- [ ] Measure the unmodified sample and current preset as baselines. Seed candidates from measured differences, then search broad adjustments before fine-tuning interacting controls.
- [ ] Render every candidate from the same dry audio through a fresh `VoiceSignal` and `VoiceEffectsProcessor`. Account for processing delay and effect tails. Match playback levels for comparison while checking actual output peaks separately.
- [ ] Score each requested quality by its weighted distance from the target range. Downweight uncertain measurements and penalize clipping, unintended dropouts, reduced intelligibility, and unwanted changes to preserved qualities.
- [ ] Automatically adjust, render, and rescore until the target tolerances are met, improvement stalls, the resource budget expires, or the user cancels. Retain the best valid candidate and report the stopping reason.
- [ ] Check the best result on a held-out phrase when available. Show the remaining differences and distinguish achievable DSP changes from limitations that may require additional processing or optional neural conversion.

## 5. Expose the MCP workflow

Studio's current settings adapter exposes stream tuning. Reuse the existing assistant permissions, draft review, expiry, and undo behavior. The following voice tools are proposed.

| Proposed tool | Responsibility |
| --- | --- |
| `read_voice_effects` | Return the active preset, supported controls, allowed ranges, dependencies, and available workflows. |
| `analyze_voice_sample` | Return measurements and confidence for a Studio-selected source or reference ID. |
| `draft_voice_preset` | Start a bounded search using the source, target or description, preferences, and locked controls. Return a job ID. |
| `preview_voice_preset` | Prepare a local preview for a selected draft using the retained dry sample. |
| `compare_voice_presets` | Compare baseline and candidate measurements, trade-offs, and remaining target differences. |
| `refine_voice_preset` | Create a revision from a chosen candidate and a relative instruction. Preserve the previous revision. |

- [ ] Add progress, cancellation, and result retrieval for long-running jobs. Reject stale sample IDs, changed profiles, invalid combinations, and expired permissions before applying a draft.
- [ ] Publish a Voice Designer skill, MCP prompt, and resource with examples covering all three workflows and transitions between them.
- [ ] Keep microphone activation, playback, applying changes, and saving under user control in Studio. Prevent previews from reaching Xbox chat, a virtual microphone, or an active stream.

## 6. Audition, save, and protect gameplay

- [ ] Add accessible controls in Voice for comparing dry, current, reference when available, and candidate audio using the same playback device. Support replay, switching candidates, and keyboard navigation.
- [ ] Show a concise summary of audible changes, changed controls, unresolved differences, and the reason optimization stopped. Allow users to lock settings and continue refining.
- [ ] Offer **Apply**, **Save as new voice**, **Discard**, and **Undo**. Preserve the original profile and existing routing. Require explicit selection before overwriting a saved voice.
- [ ] Run searches on a low-priority worker with configurable CPU, concurrency, duration, and iteration limits. Keep optimization off audio, controller, capture, and rendering threads.
- [ ] Pause or defer intensive work during gameplay. Preserve progress and support cancellation, permission revocation, and Stop All without interrupting unrelated sessions.

## 7. Acceptance checklist

- [ ] **Known reference** — Recover a target created with a known effects chain. Verify improved acoustic agreement over the baseline on a second phrase without requiring the user to diagnose the mismatch.
- [ ] **No reference** — Generate distinct candidates from a description and verify the requested changes against the source. Confirm that no measured match is claimed.
- [ ] **Refinement** — Select a reference match, request a darker variation, then reduce its intensity. Verify the direction of each change, unchanged locked values, and restoration through undo.
- [ ] **Difficult inputs** — Test different speakers and phrases, quiet input, noise, clipping, silence, short samples, missing references, and targets outside the available effects range.
- [ ] **Audio quality** — Compare loudness-matched previews with the live output. Check intelligibility, artifacts, latency, echo tails, and listening preferences across several microphones and voices.
- [ ] **Resource use** — Compare CPU usage, audio underruns, controller timing, and frame delivery before and during a search. Verify budget enforcement, pause, resume, and cancellation during gameplay.
- [ ] **Privacy and recovery** — Verify local-only previews, temporary sample cleanup, permission expiry, stale draft rejection, profile persistence, and recovery after cancellation.
- [ ] **Accessibility and evidence** — Test keyboard-only operation, screen-reader labels, and high contrast. Record measured results and listening feedback separately before marking the feature ready for beta testing.
