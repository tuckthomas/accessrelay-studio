# AccessRelay · Hearing-Impaired Live Game Chat Closed-Caption Checklist

**Status (31 December 2026) — In beta testing.** Live captions is built into Studio. Isolated checks below cover the component behavior. Real online calibration, performance and live acceptance remain open. The active Studio session and installed beta were left unchanged.

**Goal** — Give deaf and hard-of-hearing players real-time, low-latency closed captions formatted as `[username]: <spoken text>` by combining:

1. **Inbound Xbox spoken audio** tapped *before* local volume/mute attenuation so captions still run when speakers are muted,
2. **A local Speech-to-Text (STT) model** reusing Studio's installed `AudioModelCatalog.SpeechToText` families (`moonshine_asr`, `parakeet_tdt`, `qwen3_asr`),
3. **Bottom-left visual active-speaker detection** (volume/speaker icon + player name in online **in-game voice chat** — initial target is online team chat, with an optional user-calibratable ROI for other games or overlays), and
4. **An optional user-chosen speaker recognition model** (defaulting to Studio's bundled `3D-Speaker CAM++` + `pyannote segmentation 3.0` via `AccessRelay.SpeakerHost.exe`, with optional Marketplace/custom ONNX selection) to disambiguate overlapping speakers, bridge indicator lag or HUD fades, and identify speakers in games without an indicator.

> **Visual evidence note (31 December 2026).** Sampled `ball-detector-data` review frames (`open-run-8ee843-main`, `open-run-410f25-final`, `theater-a85fb9-g1`, `theater-a85fb9-g2`) confirm the online HUD layout (e.g., Theater scoreboard and player nameplates), but no player was actively transmitting in-game voice chat in those frames. Stage 1 starts by capturing active-voice online game-chat clips (plus optional Xbox Party Overlay samples if needed) to record exact bottom-left coordinates, animated vs. muted icon states, and OCR legibility.

## Non-negotiable rules

- [x] **Mute-safe audio tap.** Tap inbound Xbox audio *before* `playerVolume` / `muted` attenuation in both `GStreamerPeer.cs` (`decodedAudio` before `volume name=playerVolume`) and `MediaEngine/src/audio.rs` (`AudioEngine::decode_opus` before `volume_percent` / `muted`) so players who mute speakers still get full-scale audio into captions.
- [ ] **Zero blocking on real-time paths.** Use bounded drop-oldest audio ring buffers and frame-crop queues. Never block WebRTC audio/video decode, WASAPI render, RTMO pose, shot-release timing, or controller polling threads. Visual OCR yields whenever a shot is armed (mirroring `VisionHudOcrWorker.cs`).
- [x] **Studio ownership.** Studio owns the complete accessibility workflow, including the sidebar, caption pipeline, recognition, attribution, overlays and transcript. Marketplace may distribute models. Optional game-specific region and roster hints use the generic provider interface.
- [x] **Graceful degradation at every layer.** Work with visual indicator only (no speaker recognition model), speaker recognition only (no visual indicator / unsupported game, labeling `[Speaker 1]: ` until named or auto-enrolled), or STT-only fallback (`[Unknown]: ` or unprefixed when disabled).
- [x] **Privacy by default.** Captions, raw OCR text, and auto-enrolled session voiceprints stay in memory only unless the user explicitly opts into persistent voiceprint profiles or transcript export. Provide a one-click clear control.
- [ ] **Accessible output format.** Always render the `[username]: ` text prefix (never rely on color alone to distinguish speakers). Clearly distinguish interim (updating) from finalized captions, support configurable font size, contrast, opacity, and safe placement, and render on a non-activating click-through overlay so controller focus is never stolen.

## Ownership boundary

| Concern | Owner | Target files / notes |
| --- | --- | --- |
| Pre-mute inbound Xbox audio tap + optional WASAPI loopback | Studio (`AccessRelayStudio-Source`) | `RemotePlay/GStreamerPeer.cs`, `RemotePlay/MediaEngine/src/audio.rs`, `RemotePlay/RustMediaPeer.cs`; reuse `NAudio` capture patterns from `Audio/VoiceCommandSession.cs` |
| Self-speech / outbound voice correlation | Studio (`AccessRelayStudio-Source`) | `RemotePlay/GStreamerPeer.Voice.cs`, `Audio/VoiceSession.cs`, `Audio/SpeechPlayback.cs` |
| Persistent local STT worker (interim + final) | Studio (`AccessRelayStudio-Source`) | `tools/desktop/VoiceHost/Transcriber.cs`, `Audio/CaptionModels.cs`, following `Audio/NeuralVoiceWorker.cs` `READY` handshake |
| Speaker-recognition model catalog | Studio (`AccessRelayStudio-Source`) | `Core/AudioModelCatalog.cs`, `Core/InstalledAudioModels.cs` (add `SpeakerRecognition` purpose alongside `SpeechToText`) |
| Persistent live speaker-embedding worker | Studio (`AccessRelayStudio-Source`) | `tools/desktop/SpeakerHost/Program.cs`, `Audio/CaptionModelPipe.cs` (`--studio-speaker-embed-v1` alongside offline `--studio-speakers-v1`) |
| Low-priority bottom-left visual indicator & OCR | Studio (`AccessRelayStudio-Source`) | Reuse `Vision/VisionHudOcrWorker.cs` atomic crop slicing + `Windows.Media.Ocr`, yielding while a shot is armed |
| Click-through, non-activating caption overlay | Studio (`AccessRelayStudio-Source`) | `Desktop/DesktopGameNoticeWindow.xaml.cs`, `Desktop/DesktopXboxPlayer.cs`, `Desktop/DesktopCaptionOverlay.cs`, `Desktop/DesktopGameOverlay.cs` |
| Host contracts (runtime contract 39) | Studio | `Core/GamePackManifest.cs`, `Core/LiveCaptions.cs`, `Core/VisualSpeakers.cs` |
| Live Captions tab in Audio & Captions | Studio | `DesktopUi/src/pages/voice/CaptionsTab.tsx`, `Desktop/DesktopCaptions.cs`, `DesktopWindow.xaml.cs` |
| Audio-visual fusion, voiceprints, aliases, generic profiles | Studio | `Core/LiveCaptions.cs`, `Audio/LiveCaptionPipeline.cs`, `Vision/CaptionVisualWorker.cs` |

> **Review · Verify audio mixing on Xbox Remote Play early.** Remote Play delivers one mixed stereo 48 kHz Opus stream containing game audio, commentary/crowd SFX, and voice chat together. Stage 1 must measure how often game commentary triggers false captions so we know whether VAD + hallucination guards suffice or whether optional dialogue isolation (`Assets/DialogueSeparation/mrx.int8.onnx` or a separate PC chat loopback source) should be enabled by default.

---

## Stage 1 — Evidence capture, audio reality check & held-out benchmark

- [ ] Capture ground-truth online **in-game voice chat** clips (primary target, plus optional overlay fallback):
  - [ ] **Online game chat** in Theater, Rec, Park/City and Pro-Am.
  - [ ] *(Optional)* **Xbox Party Chat Overlay** positioned in the bottom-left corner (party chat can otherwise use a simpler party/API path separately).
- [ ] Ensure captured clips include all hard cases:
  - [ ] Single speaker talking continuously and short callouts ("cut", "switch", "dot").
  - [ ] Rapid back-and-forth between 2+ teammates.
  - [ ] 2–3 overlapping speakers talking simultaneously.
  - [ ] Muted / static icon vs. active / animated / lit speaking icon.
  - [ ] Bright and dark court/menu backgrounds behind the bottom-left HUD.
  - [ ] Loud game commentary, PA announcer, and crowd SFX mixed with voice chat (and pure game-audio segments with zero chat).
- [ ] Document exact normalized bottom-left ROI bounds across `1080p` and `1440p` (including multi-row stacking when 2+ players speak at once) and verify icon pixel geometry / animation cadence.
- [ ] Measure **visual-to-audio onset and offset skew** (expected ~100–350 ms between badge lighting up and acoustic speech arriving on the Remote Play stream).
- [ ] Audit the **mixed-audio challenge** on Xbox Remote Play (single mixed stereo 48 kHz Opus track):
  - [ ] Measure false-caption rate on pure game commentary/arena audio without voice chat.
  - [ ] Benchmark whether lightweight VAD + hallucination filters are sufficient, or whether optional voice/dialogue isolation (`Assets/DialogueSeparation/mrx.int8.onnx` / RNNoise-style speech gate) or separate PC chat capture (WASAPI loopback for Discord / Xbox Game Bar) is needed.
- [ ] Build a private replay benchmark (outside git) with ground-truth timestamps, speaker names, and verbatim transcripts to score:
  - [x] Word Error Rate (WER).
  - [x] Speaker Attribution Accuracy (SAA) — split by single-speaker visual present vs. overlap / no-indicator.
  - [x] End-to-end caption latency (`p50` / `p95`, speech end → finalized `[username]: ...` on screen).
  - [x] False captions per minute on pure game commentary / crowd noise.

> **Review · Keep benchmark media private.** Store recorded clips, extracted HUD crops, and transcripts outside both git repositories (matching `ball-detector-data/`).

---

## Stage 2 — Inbound audio capture & speech segmentation (`AccessRelayStudio-Source`)

- [x] Add a non-blocking, **pre-volume / pre-mute** 16 kHz mono PCM tap in `src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs`:
  - [x] Branch off `decodedAudio` *before* `volume name=playerVolume` using `tee ! queue leaky=downstream ! audioconvert ! audioresample ! audio/x-raw,format=S16LE,rate=16000,channels=1 ! appsink drop=true max-buffers=...`.
  - [x] Attach monotonic `CaptureTicks` aligned to `XboxFrameClock` / video `CaptureTicks`.
  - [x] Verify identical PCM amplitude when Studio player volume is set to `0%` or muted.
- [x] Mirror the exact same pre-volume / pre-mute 16 kHz mono PCM tap in `src/AccessRelayStudio/RemotePlay/MediaEngine/src/audio.rs` (`AudioEngine::decode_opus`) and `RustMediaPeer.cs` so GStreamer and Rust MediaEngine behave identically.
- [ ] Support an **optional secondary audio source** for players using external Xbox app / PC Xbox Party / Discord (WASAPI loopback or user-selected render/capture device, reusing `NAudio` patterns from `Audio/VoiceCommandSession.cs`).
- [x] Add **self-speech gating / tagging**:
  - [x] Correlate against Studio's active outbound voice, TTS, and soundboard streams (`RemotePlay/GStreamerPeer.Voice.cs`, `Audio/VoiceSession.cs`, `Audio/SpeechPlayback.cs`).
  - [x] Let the user choose whether their own speech is **suppressed** or labeled **`[You]: `**, preventing misattribution to a teammate.
- [x] Implement low-latency **Voice Activity Detection (VAD) & speech chunking**:
  - [x] Use Silero VAD ONNX or `pyannote` streaming segmentation combined with energy/hangover hysteresis.
  - [x] Maintain ~200 ms pre-roll so initial consonants/words are not clipped.
  - [x] Emit interim partial chunk ticks every ~500–800 ms for live partial captions.
  - [x] Close utterances on ~350–600 ms silence hangover, with a max segment cap of ~8–10 s to bound latency.
  - [ ] Add optional acoustic/MRX noise-vs-voice gating hook if Stage 1 shows game commentary causes frequent false triggers.
- [x] Ensure bounded drop-oldest ring buffers so a stalled or slow STT/speaker worker never blocks audio decode or WASAPI playback.

---

## Stage 3 — Persistent local Speech-to-Text (STT) worker (`AccessRelayStudio-Source`)

- [x] Extend `tools/desktop/VoiceHost/Transcriber.cs` alongside one-shot clip transcription with a **persistent request-loop mode**:
  - [x] Follow `Audio/NeuralVoiceWorker.cs` (`READY` handshake + length-prefixed binary/UTF-8 stdin/stdout protocol).
  - [x] Keep the `audiocpp` ASR session resident in memory across utterances (zero cold-start penalty per line).
  - [x] Handle clean cancellation, timeout recovery, automatic restart on crash, and idle unload (e.g., after 5 minutes when captions stop).
- [ ] Support all installed `AudioModelCatalog.SpeechToText` families:
  - [ ] `moonshine_asr` (Tiny 60 MB / Medium 316 MB, MIT) — lowest CPU latency, English.
  - [x] `parakeet_tdt` (Parakeet v3 916 MB, CC BY 4.0) — high accuracy across English and 24 European languages.
  - [ ] `qwen3_asr` (Qwen3-ASR 0.6B 1.2 GB, Apache-2.0) — multilingual including CJK.
  - [x] Expose user model selection and language setting (defaulting to the fastest installed model for live captions, distinct from `SpeechTranscriber.Installed()` which picks the largest for offline clips).
- [x] Emit structured **interim partial** and **finalized** utterance events containing:
  - [x] Utterance ID (so partial text updates in place without duplicating lines),
  - [x] `StartCaptureTicks` / `EndCaptureTicks`,
  - [x] Recognized text and confidence (when reported by the model),
  - [x] Inference latency telemetry (`ms`).
- [ ] Benchmark **CPU vs. Vulkan/GPU** execution with Xbox Remote Play decode and RTMO pose active concurrently. Default to **CPU** (matching `Transcriber.cs` design of leaving the GPU to the game and RTMO) unless GPU headroom is proven safe.
- [x] Add **hallucination & noise suppression guards**:
  - [x] Drop empty/whitespace outputs and silence-triggered filler hallucinations.
  - [x] Suppress repeated token/phrase loops and low-energy arena/crowd gibberish.

> **Review · Separate live STT model choice from offline clip transcription.** `SpeechTranscriber.Installed()` currently chooses `MaxBy(model => model.TotalBytes)`. Live captions should respect the user's explicit picker (favoring low latency like Moonshine or Parakeet v3 over the largest offline model).

---

## Stage 4 — Bottom-left visual active-speaker detector & OCR

- [x] Add a low-priority background **visual speaker-indicator worker** (reusing `Vision/VisionHudOcrWorker.cs` atomic crop slicing + `Windows.Media.Ocr`):
  - [x] Run at ~3–5 Hz only while live captions are enabled (and skip/slow down when audio VAD reports prolonged silence or use a cheap icon-change pre-check).
  - [x] Yield immediately whenever a shot is armed or shot-release timing is active (never contend with timing assistance).
- [ ] Implement the **configurable bottom-left ROI & presets**:
  - [ ] Calibrate the selected game's bottom-left preset using Stage 1 active-voice recordings. The initial normalized box is (0, 0.62, 0.34, 0.34).
  - [x] `Xbox Party Overlay` preset (default bottom-left position, adjustable if user moved it).
  - [ ] `Custom ROI` mode with live box preview so users can support other games or repositioned overlays.
  - [x] `Off (Audio only)` mode for games with no visual indicator.
- [x] Build the **icon + player name parser**:
  - [x] Detect active **volume/speaker icon** state per row (distinguish animated/lit talking icon from static/muted/crossed-out icon and non-chat HUD elements).
  - [x] Run OCR on the player name text to the right of each active icon, handling **multi-row stacks** when 2+ players talk simultaneously.
- [x] Add **player name stabilization & OCR cleanup**:
  - [x] Temporal voting window (2–3 frames) before switching/dropping an active speaker label.
  - [x] Edit-distance / homoglyph deduplication (`0`/`O`, `1`/`I`/`l`, `5`/`S`) so `[Im Tuck Da Duck]:` never flickers into `[Im Tuck Da Duek]:` mid-utterance.
  - [ ] Optional roster boost from the selected game's scoreboard, lobby or nameplates. The provider interface and roster matching are tested. A title-specific roster source remains optional.
- [x] Emit timestamped `VisualSpeakerSnapshot(CaptureTicks, ActiveSpeakers[], SourceKind, Confidence)` records into a bounded **~10-second ring buffer** so utterances can query who was lit across `[UtteranceStart - LeadSkewMs, UtteranceEnd + LagSkewMs]`.

---

## Stage 5 — Optional user-chosen speaker recognition model & audio-visual fusion

### Speaker recognition model catalog & persistent worker

- [x] Extend `Core/AudioModelCatalog.cs` and `Core/InstalledAudioModels.cs` with a new **`SpeakerRecognition`** model purpose (alongside `LiveVoice`, `TextToSpeech`, `SpeechToText`, `LanguageModel`):
  - [x] Register Studio's bundled **3D-Speaker CAM++** (`embedding.onnx`, Apache-2.0, SHA-256 `98daf9bcf1c8abf3db374fec4c27a5eda7c58705bb3f180d057b085a72a88bb5`) as the zero-download built-in default (paired with bundled `pyannote segmentation 3.0` `segmentation.onnx`, MIT, for optional turn splitting during overlap).
  - [x] Support optional downloadable, SHA-256-pinned ONNX alternatives (e.g., WeSpeaker ResNet34 / ECAPA-TDNN, NeMo TitaNet) with explicit license metadata, plus an optional custom verified ONNX slot.
  - [x] Provide a clear user toggle to **enable or disable** acoustic speaker recognition.
- [x] Add a persistent live embedding mode (`--studio-speaker-embed-v1`) to `tools/desktop/SpeakerHost/Program.cs` alongside the existing offline `--studio-speakers-v1` mode:
  - [x] Keep `embedding.onnx` (and optional `segmentation.onnx`) resident in memory across requests.
  - [x] Return an L2-normalized embedding vector per speech segment (minimum ~0.6–0.8 s voiced audio) in milliseconds, plus clean error/restart handling and idle unload.

### Audio-visual fusion & automatic voiceprint enrollment

- [x] **Case A — Single visual speaker active during utterance:**
  - [x] Attribute immediately to `[player name]: `.
  - [x] If speaker recognition is enabled and segment duration/SNR pass quality checks, update that player name's session voiceprint centroid (exponential moving average with outlier rejection so game commentary or brief crosstalk doesn't poison the voiceprint).
- [ ] **Case B — Multiple visual speakers active simultaneously (overlap):**
  - [x] Score the segment embedding only against the enrolled voiceprints of the **currently lit** player names (narrow candidate set improves accuracy).
  - [ ] When `segmentation.onnx` detects a speaker turn inside the utterance, split and attribute each turn separately.
  - [x] If the lit players don't have reliable voiceprints yet, label `[UserA / UserB]: ` transparently instead of guessing.
- [x] **Case C — No visual speaker active (indicator lag, cutscene/loading screen, HUD off, or unsupported game):**
  - [x] Match against enrolled session (and optional saved friend) voiceprints using cosine similarity with tunable threshold + second-best margin.
  - [x] If matched, emit `[player name]: `.
  - [x] If unmatched, assign a stable session cluster ID (`[Speaker 1]: `, `[Speaker 2]: `) and **retroactively re-label** if that voice later speaks while a visual player name indicator is lit.
- [x] **Case D — Speaker recognition disabled by user:**
  - [x] Rely purely on the visual indicator timeline with a configurable holdover window (~500–800 ms) for brief icon flicker, falling back to `[Speaker]: ` when no indicator is visible.
- [ ] Support optional **persistent named voiceprints** (opt-in only for regular squadmates/friends), with display-name/alias override and one-click delete.

---

## Stage 6 - Closed-caption overlay and built-in Studio workspace

### Studio contracts and core sidebar page

- [x] Use runtime contract 39 for game-neutral interfaces in Studio:
  - [x] Live inbound audio / caption pipeline control and event streaming,
  - [x] Visual speaker indicator providers (allowing game add-ons to provide title-specific regions and roster names),
  - [x] Caption overlay state push.
- [x] Create the built-in Live Captions tab, under Audio & Captions in Studio, with:
  - [x] Master enable/disable toggle + quick toggle in Xbox player controls / optional hotkey.
  - [x] **STT model picker** (linked to Marketplace Speech-to-Text downloads) and language selector.
  - [x] **Speaker recognition** enable toggle + model picker (`Built-in 3D-Speaker CAM++` / downloaded ONNX / `Off`).
  - [x] **Visual indicator source** selector for game chat at bottom left, Xbox Party Overlay, Custom with preview and Off.
  - [x] **Self-speech mode** (`Suppress`, `Label as [You]:`, `Ignore`).
  - [ ] Live scrolling **Transcript** panel (`[username]: ...` with timestamps, search, copy, opt-in save/export).
  - [ ] **Session Speakers** panel (rename/merge speakers, pin friend voiceprint persistently, hide/mute noisy speaker from captions, one-click clear session).
  - [ ] **Caption appearance controls:** font size, font family, bold/outline, text & background color/opacity, max visible lines (2–4), fade timeout, placement preset (top-center, bottom-center above scoreboard, custom safe zone — avoiding the bottom-left speaker HUD and top/center timing indicator), and optional per-speaker name color accents (always keeping `[username]: ` text prefix).

### Overlay rendering & accessibility (`AccessRelayStudio-Source`)

- [ ] Render live captions on a dedicated **click-through, non-activating transparent layer** in:
  - [ ] `DesktopXboxPlayer` — working identically on both the XAML composed path and the HWND video path (mirroring `DesktopGameNoticeWindow.xaml.cs` / `DesktopXboxPlayer.Statistics.cs`).
  - [ ] `DesktopGameOverlay` — for external Xbox app / browser windows.
- [ ] Update interim captions in place smoothly without layout jitter or stealing focus; finalize cleanly with `[username]: <text>` formatting and auto-fade after the configured timeout.
- [x] Add polite **ARIA live-region** announcements in the Studio UI transcript view for finalized lines only (opt-in, never spamming screen readers during rapid partial updates).

---

## Stage 7 — Verification, acceptance gates & rollout

### Automated tests in Studio

- [x] **Audio tap:** Confirm full-scale 16 kHz mono PCM arrives when `muted = true` / `volume = 0` on both GStreamer (`GStreamerPeer.cs`) and Rust MediaEngine (`MediaEngine/src/audio.rs` / `RustMediaPeer.cs`). Verify zero audio callback blocking when the STT worker is stalled (drop-oldest).
- [x] **Resident workers:** Test persistent `VoiceHost` STT loop and `SpeakerHost` `--studio-speaker-embed-v1` loop for `READY` handshake, partial + final framing, crash/timeout recovery, idle unload, and clean shutdown with zero orphaned processes.
- [ ] **Visual indicator & OCR parser:** Test against synthetic and captured bottom-left crops covering single speaker, 2-speaker stack, muted/static icon ignored, bright/dark backgrounds, and fuzzy player name deduplication.
- [x] **Fusion state machine:** Cover Cases A/B/C/D, visual-to-audio skew alignment, overlap disambiguation, retroactive cluster-to-player name binding, self-speech suppression/`[You]: `, and voiceprint outlier/poisoning rejection.
- [ ] **Overlay & UI:** Verify non-activation, click-through behavior, layout and appearance in the composed, child-window and external-window paths. Hidden-window and geometry tests passed. Actual composited output is pending.

### Live acceptance gates on Windows (Xbox Remote Play + RTMO pose active)

- [ ] **Latency:** Speech end → finalized `[username]: ...` on screen **≤1.2 s p95** with Moonshine/Parakeet on CPU (interim partial **≤0.8 s**).
- [ ] **Speaker attribution accuracy (held-out online clips):** **≥95%** single-speaker with visual indicator present; **≥80%** indicator-absent / overlap with speaker recognition enabled.
- [ ] **No gameplay/timing regression:** Zero measurable increase in Xbox video frame drops, audio underruns, RTMO p95 frame time, or timing assistance shot-release deadlines.
- [ ] **Mute-safe end-to-end test:** Play an actual online match with Studio output muted (`0%` volume) and confirm captions still attribute and display `[username]: ...` accurately.

---

## Isolated verification on 31 December 2026

The Windows app and verification projects built in isolation with zero errors and zero warnings. All 61 targeted UI tests passed. The UI bundle includes the caption page. Chromium passed the accessibility and layout audit on all five tabs at 1440 and 1000 pixels wide. The token consistency check and the three replay-scoring tests passed. The repository ownership scan found four pre-existing references in completed database plans and none in the caption changes.

- All eight existing game.mp4 files are video-only 2560 by 1440 H.264. They cannot establish audio timing, word error rate or attribution. No private transcripts or clips were added to either repository.
- The GStreamer fixture measured 11582.5 RMS on 16 kHz mono PCM at full volume, mute and 0%. The Rust Opus fixture compared 1,600 identical samples at all three settings. Queue overflow, speech boundaries and local echo tests passed. The neural gate rejected silence and produced five partials and one final on a synthetic voice.
- The host harness verified repeated requests, process failures, timeout, cancellation, idle cleanup, SHA mismatch rejection and a custom model round trip. Built-in CAM++ produced a 512-feature vector and one turn. On an initial constrained two-thread CPU test, Parakeet v3 took 3,859 ms for a partial and 5,745 ms for a final. These are single synthetic inference times above target. The revised CPU cap permits up to four threads. No live latency percentiles were collected.
- Windows OCR matched all four synthetic single and stacked crops. Tests also cover muted symbols, timing skew, voting, fuzzy names, quality gates, overlapping candidates, session binding, speaker management, privacy and partial replacement. The built-in indicator region is provisional. The opt-in visible-indicator filter can exclude speech without a matching badge.
- WindowsVerification flags are `--caption-audio`, `--caption-visuals [private-crops.json]`, `--caption-fusion`, `--caption-models-check` and the optional offline comparison `--caption-models-vulkan`. A native model run requires the hosts, model store and speech assets alongside the verifier. The hidden-window check covers hit testing and non-activation without switching focus.
- UI checks cover missing models, enable, preview controls, appearance changes, partial updates, finalized-only announcements and clearing. WASAPI device playback, both live video presentation paths, external overlay rendering and the end-to-end online gates still need an independent test session.
- Unchecked implementation items include work present in source that still needs direct validation. Use the private replay scorer for the held-out measurements. Keep this plan in progress until live checks pass.

## Evidence record

Fill in real measured values from the held-out online benchmark. Leave unknown cells empty or `Pending` — never fill unknowns with zero.

| Configuration (STT + Speaker + Visual + Isolation) | WER | Single-speaker SAA (visual) | Overlap / No-HUD SAA | False captions / min (game audio) | p95 latency (ms) | CPU / VRAM delta | Decision |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Moonshine Tiny + Off + Visual only + None | Pending | Pending | Pending | Pending | Pending | Pending | Pending |
| Moonshine Medium + Off + Visual only + None | Pending | Pending | Pending | Pending | Pending | Pending | Pending |
| Moonshine Medium + 3D-Speaker CAM++ + Visual + None | Pending | Pending | Pending | Pending | Pending | Pending | Pending |
| Parakeet v3 + 3D-Speaker CAM++ + Visual + None | Pending | Pending | Pending | Pending | Pending | Pending | Pending |
| Parakeet v3 + 3D-Speaker CAM++ + Visual + MRX / gate | Pending | Pending | Pending | Pending | Pending | Pending | Pending |
| Qwen3-ASR 0.6B + 3D-Speaker CAM++ + Visual + None | Pending | Pending | Pending | Pending | Pending | Pending | Pending |

---

## Key architectural decisions & open questions

| Decision / Question | Choice / Status | Reason / Trade-off |
| --- | --- | --- |
| Tap audio pre-volume / pre-mute | Decided | Deaf/HoH players often mute game speakers; tapping post-volume would silence captions. |
| Persistent resident `VoiceHost` & `SpeakerHost` | Decided | Spawning a process per utterance adds cold-start lag and kills real-time caption responsiveness. |
| Default STT compute backend | CPU (pending GPU benchmark) | Matches `Transcriber.cs`; preserves GPU budget for RTMO pose, Xbox decode, and timing assistance timing. |
| Caption speaker prefix format | Always `[username]: ` | Ensures clarity without relying on color alone; speaker colors are optional secondary accents. |
| Placement | Built into Studio | The sidebar and workflow run without a workspace add-on. Installed models and optional game hints remain interchangeable. |
| Voiceprint & transcript retention | Ephemeral in-memory by default | Protects player privacy; persistent friend voiceprints and transcript export are strictly opt-in. |
| Does mixed in-game arena commentary require MRX / voice isolation? | **Open (Stage 1)** | Needs real mixed-audio capture measurement before paying extra CPU for dialogue separation. |
| Priority when both game chat and Xbox Party Overlay appear | Select one source | The chosen region determines which rows are read. |
| Default safe caption placement across online modes | **Open (Stage 1)** | Must avoid bottom-left speaker HUD, bottom-right scoreboard, and top/center timing indicator & feedback banner. |

## Related docs

- [Live captions guide](../../../docs/voice/live-captions.md)

- [voice-models.md](../../../docs/voice/voice-models.md) — Studio STT models (`moonshine_asr`, `parakeet_tdt`, `qwen3_asr`), `audiocpp`, and MRX dialogue separation.
- [SpeakerDetection/README.md](../../../src/AccessRelayStudio/Audio/SpeakerDetection/README.md) — Bundled `pyannote segmentation 3.0` and `3D-Speaker CAM++` ONNX models and SHA-256 pins.
- [accessibility-platform-roadmap.md](../completed/accessibility-platform-roadmap.md) — Studio's accessibility roadmap and conventions.
- [Private replay scorer](../../../tools/captions/README.md)
