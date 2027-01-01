# Experimental speech and controls

The Experimental desktop selects the Rust paths through `AccessRelayStudio.Experimental`. Stable retains the managed implementations. A missing Experimental worker, model, microphone or route is reported to the caller. Starting another recognizer or sending audio to another output automatically would bypass the user's selection.

## Ownership

| Component | Responsibility |
| --- | --- |
| `RemotePlay/RustEngineSpeech.cs`, `Desktop/DesktopEngineSpeech.cs` and the desktop services | Validate user choices, submit settings, request playback or stop, and read status. Keep saved profiles, model installation, provider selection and explicit file operations in Studio. |
| `MediaEngine/src/speech/` | Own microphone framing for commands, recognition, model queues, speech playback, narration, shortcuts and cancellation. |
| `MediaEngine/src/control/voice.rs` and the controller worker | Grant a listener one controller epoch, sample fresh intents and compose pulses and sequences with physical input. |
| `MediaEngine/src/bin/accessrelay_speech_host.rs` | Run one local model or speech mode per child. The host also dispatches the [caption and speaker modes](rust-captions.md). |
| [Native audio](rust-audio.md) | Open WASAPI capture and playback. Own endpoint leases, microphone routing, mute barriers and the Xbox connection. |

Package `accessrelay_speech_host.exe` beside Experimental Studio. Keep the selected audio.cpp engine and models in their existing installation directories. Neural narration uses the packaged `Narration` runtime, CPU ONNX libraries, dictionaries and voices. Speaker detection uses `Assets/SpeakerDetection`. Windows speech uses installed desktop SAPI voices and recognizers. The existing standalone C++ converters and the isolated trained RVC environment retain their own model formats.

## Worker lifetime and limits

`speech/process.rs` validates the executable, mode and working directory before launching a hidden below-normal process. A Windows job terminates the child tree when the job closes. Each worker accepts one pipe transaction at a time. The supervisor checks deadlines and cancellation at intervals of up to 15 ms. It retires a worker after malformed, failed or timed-out exchanges. The Rust engine owns the pipes and the workers never write controller state. Model loading, inference and pipe reads run away from the controller and dispatcher.

Live conversion uses four reusable blocks of 7,680 mono samples at 48 kHz. Two can wait behind the active request while capture fills the next block. A slow model cannot accumulate an unbounded delay. Cancellation clears partial input and fences outstanding replies. Model startup allows up to 170 seconds, conversion up to eight seconds per exchange and recording tail drain up to five seconds. These ceilings handle worker failure. They do not describe expected latency.

Typed speech allows one active message. The native engine keeps the completed clip for replay or explicit save and releases an idle local model after five minutes. An optional remote provider still runs through its existing managed interface and transfers the decoded clip once. Profile and sound file operations can also transfer complete bounded clips. Routine UI status reads carry no PCM.

UI narration uses a separate asynchronous queue. New focus, status or preview requests supersede pending speech. A neural interruption sends a cancel packet after the text has flushed, drains the end marker and retires an unresponsive child after two seconds. At most twelve short completed phrases are cached per narrator. On-demand workers release idle models after 30 seconds. Ready mode can preload. Off mode needs no playback worker. Output uses the default multimedia endpoint. Narrator detection is scoped to the current Windows session.

## Commands and manual priority

- Listening requires explicit activation and a physical microphone. A one-shot personal sound recording has no controller lease.
- Capture produces 320-sample mono frames at 16 kHz with performance-counter timestamps. A 25-frame channel bounds backlog. Overflow, nonmonotonic timestamps, frames older than 250 ms or loss of the microphone stop the session. Restart requires user action.
- The segmenter retains two lead frames, trims six quiet frames and discards an overlong utterance. Personal templates use the saved v1 format, 20 bands and dynamic time warping. The best match must meet its threshold and lead the runner-up by at least 0.05. Phrase recognition uses a literal grammar for the selected installed recognizer and checks the returned phrase and confidence.
- The controller grants a listener only after neutral input, a live output and validation of mapped sequences. Profile or route replacement, mute, controller loss and incompatible control modes invalidate the grant. Enabling commands disarms previous automation.
- Each observation carries onset, utterance end and recognition timestamps. Both admission and sampling reject future or out-of-order times, utterances older than one second and results older than 250 ms. Generation, confidence and per-command refractory limits apply before insertion. The queue holds eight observations and delivers at most one per poll.
- A physical trigger takes precedence over a simultaneous spoken sequence. Pulses add the configured control to the current pad and preserve physical axes. Reported timings measure composition in Studio, without inferring console receipt.

## Soundboard

The controller can submit a script cue directly to the native board. Script entries retain a weak controller reference and epoch so an old profile cannot play a deferred cue. The board polls configured keyboard and XInput bindings only while shortcuts are enabled. It primes held keys before accepting an edge and sleeps on an event when polling is disabled. The script worker preserves up to 64 requests in call order per sample, including same-sample coroutine handoff. Script ingress and pending playback each have a 64-item limit. Excess requests and rejected submissions increment the controller's lost-event count. The v1 snapshot retains the latest accepted ID. See the [offline Lua comparisons](rust-lua-parity.md). Playback serializes clips, respects route ownership and handles stop and replacement through cancellation. Preview and saved sounds are limited to 30 seconds. The built-in Duck cue is synthesized locally.

## Interop references

The voice adapter follows the existing `tools/desktop/VoiceHost/AudioCpp.cs` ABI. The neural narration adapter follows the [Sherpa ONNX 2.0.4 C API](https://github.com/k2-fsa/sherpa-onnx/blob/v2.0.4/sherpa-onnx/c-api/c-api.h). SAPI interop follows the [Windows SDK speech declarations](https://github.com/microsoft/win32metadata/blob/main/generation/WinSDK/RecompiledIdlHeaders/um/sapi.h) and [.NET SAPI interop](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Speech/src/Internal/SapiInterop/SapiInterop.cs). Reconfirm the ABI layout before changing packaged libraries.

## Verification still pending

This is a source-only change. No builds, tests, model loads, endpoint sessions, worker fault injection or performance measurements were run for this work. The source includes cases for stale observations, generation loss, physical axes, queue limits, endpointing, ambiguous templates, invalid packets, worker deadlines, muted conversion, shortcut priming, pronunciation and ABI layouts.

When CPU-intensive work is authorized and the active Autopilot session is safe to interrupt, verify the following in an isolated Experimental installation.

1. Build the library and host, run their tests and inspect the packaged worker, optional runtimes and model paths. Confirm Stable still launches with its existing assets.
2. Exercise physical microphone selection, training, phrase and personal commands, simultaneous manual input, profile changes, disconnection and long stalls. Verify no command replays after recovery.
3. Inject delayed, malformed and failed worker responses during startup, inference, stop and replacement. Check child cleanup, deliberate restart, bounded memory and silence across mute and route changes.
4. Exercise keyboard, XInput and script cues, live conversion, typed speech, replay, explicit save and cancellation on headphones, the virtual microphone and Xbox.
5. Exercise Windows and neural narration with rapid focus changes, preview, pause, Narrator, on-demand release and missing assets. Compare CPU, managed allocations, latency and audio continuity under the same workload before rollout.
