# Experimental Studio audio

The `AccessRelayStudio.Experimental` switch selects the native voice path through the existing `VoiceSession` entry points. Stable keeps its managed voice path and raw virtual microphone protocol. The Experimental code uses the existing media DLL and optional virtual microphone package. No additional package is required.

## Ownership and timing

| Component | Owner and limits |
| --- | --- |
| Microphone and monitor | One MTA worker owns shared-mode WASAPI capture, conversion to 48 kHz mono float, effects and the optional monitor. WASAPI performs sample-rate conversion. A continuous 25-tap FIR decimates command and caption feeds to 16 kHz. |
| Signal | Preallocated storage retains 60 ms for a plain voice and up to 900 ms for a model. Overrun evicts the oldest samples. A partial monitor read fades the last 32 samples into silence and restores priming. |
| Effects | A single render owner applies pre-EQ, low cut, hum removal, gate, pitch, preset filters, prosody, spectral processing, harmony, dynamics, modulation, delay, reverb, post-EQ, wet mix, gain and limiting. The phase vocoder uses a 2,048-sample window and a 256-sample hop. Spectral processing uses a 1,024-sample window and the same hop. Filter, delay, FFT and working storage survive block boundaries. |
| Game media | Each media session has its own Opus worker and optional stereo renderer. The transport offers up to 16 compressed packets, prioritizes controller writes and sends paced 20 ms voice packets. The PCM and encoded voice queues each hold 12 frames. A packet older than 250 ms expires. |
| Xbox chat | A native lease selects the currently attached player. The existing signaling loop opens chat on demand. No captured speech queues for an unaccepted player. A live session follows reconnects and a finite clip stops on disconnect. A chat refusal can be retried by starting a new lease. |
| Virtual microphone | An exclusive writer sends 10 ms blocks through a bounded 32-block queue to the packaged USB helper. USB capture requests own the playback clock. The helper is primed with 60 ms for plain voice, 240 ms for converted speech or 120 ms for a finite clip. |
| One-shot playback | A finite clip opens only its destination. Xbox and virtual playback use a 120 ms lead. Narration reuses one default multimedia render client over a bounded stream. |
| Record and replay | A take holds up to 300 seconds of processed mono voice in memory. Capture opens no playback device in this mode. Finish drains model output and appends a one-second effects tail within the same limit. Replay uses the selected render endpoint. A later recording or disposal releases the prior take. |
| Captions | A subscription explicitly selects incoming Xbox audio before local volume or one render endpoint for loopback. Processed outbound voice is a separate reference stream. The 128-packet mailbox drops old data and counts contention, discontinuity and age losses. Packets carry independent stream generations and first/end QPC ticks. |

A generation change rejects stale controls. Stop signals cancellation immediately. A successor joins its previous writer before opening the next one. Disposal removes the handle and waits for owned workers. A capture fault ends the current stream and retains any completed part of a recording. Refresh devices and restart to choose a new physical microphone. Studio never changes the system volume, default device or driver installation from this path.

Mute and route changes clear signal history, endpoint queues, partial Opus frames, pending model replies and virtual microphone buffering. A running model receives four 160 ms blocks of silence to replace its lookahead. During that interval affected output remains silent. Audio already consumed by a physical device or sent over the network cannot be recalled. A replacement model warms separately while the old model owns the output. After startup the replacement has ten seconds to prime. Cancellation, overload or a device change during warm-up leaves the original model selected.

## Control interface

`RustEngineAudio.cs` sends UTF-8 JSON commands of at most 128 KiB. `ar_audio_open_v1` creates an opaque handle, `ar_audio_apply_v1` accepts a generation and command, `ar_audio_status_v1` reads a fixed 88-byte snapshot and a separate length-delimited UTF-8 status message, and `ar_audio_close_v1` retires the handle. The managed layer validates physical devices and confirms the bundled USB identity before native microphone capture. It never receives PCM from this control interface.

| Field | Interpretation |
| --- | --- |
| Phase | 0 stopped, 1 starting, 2 waiting for USB endpoint identity, 3 live, 4 finishing a take, 5 playing a take, 6 failed |
| Switch phase | 0 idle, 1 warming, 2 replaced, 3 rejected, 4 cancelled. The ticket identifies the request. |
| Flags | Bit 0 indicates recording and bit 1 indicates a saved take. |
| Measurements | QPC update time, input and output peak, buffered and recorded milliseconds, dropped samples, monitor underflows, late worker or destination blocks and capture discontinuities |
| `ar_audio_route_v1` | The managed peer lifetime lock protects the borrowed media handle. Mode 1 attaches, mode 0 reads counters and the current chat request, mode 2 detaches. The 32-byte snapshot contains the request, queued samples, rejected voice blocks and dropped inbound packets. |

## Optional microphone package

Package the helper built from this branch in `VirtualMicrophone/AccessRelay.VirtualMicHost.exe` beside the existing USB identity file and driver tools. The Experimental writer requests `ACCESSRELAY_MIC_PROTOCOL=2` and requires `READY V2` before sending bytes. It rejects a raw-only helper without sending any audio. The host accepts a one-byte reset record to discard queued audio and fade state while keeping the endpoint attached. See [the helper protocol](../../src/AccessRelayStudio/Audio/VirtualMicHost/README.md).

## Regression cases

The managed fixtures are comparison targets. The Rust cases below are source additions and remain unrun.

| Area | Managed reference | Native cases |
| --- | --- | --- |
| Effects and buffering | [VoiceEffectsChecks](../../src/AccessRelayStudio/WindowsVerification/VoiceEffectsChecks.cs) covers live EQ, cleanup, echo and mute. | [audio/verification.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/audio/verification.rs) checks `live_eq_bypass_preserves_both_curves_and_combined_gain`, `echo_feedback_stays_sample_exact_across_packet_boundaries`, `mute_boundary_discards_echo_and_vocoder_history` and `queue_rejects_partial_blocks_then_fades_and_reprimes_after_underflow`. |
| Voice routing and conversion | [XboxVoiceLoopbackChecks](../../src/AccessRelayStudio/WindowsVerification/XboxVoiceLoopbackChecks.cs) exercises negotiated playback. [VoiceModelChecks](../../src/AccessRelayStudio/WindowsVerification/VoiceModelChecks.cs) compares converted signals. | [audio/media.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/audio/media.rs) checks `stale_voice_frames_cannot_cross_mute_or_disconnect`. [speech/conversion.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/speech/conversion.rs) checks `mute_barrier_discards_queued_replies_and_partial_samples`. These exercise queue behavior. End-to-end audio quality remains open. |
| Command recognition | [VoiceCommandVerification](../../src/AccessRelayStudio/Verification/VoiceCommandVerification.cs) compares two personal sounds, simulates a blocked recognizer and rejects stale observations. | [speech/checks.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/speech/checks.rs) checks `equal_duration_personal_sounds_are_distinguished_by_spectrum`. [speech/commands.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/speech/commands.rs) checks `microphone_gaps_and_backpressure_stop_before_a_command_can_be_spliced`. [control/voice.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/control/voice.rs) checks `stale_results_never_replay_and_physical_axes_are_preserved`. |
| Cues and narration | [SoundboardChecks](../../src/AccessRelayStudio/WindowsVerification/SoundboardChecks.cs) and [NarrationChecks](../../src/AccessRelayStudio/WindowsVerification/NarrationChecks.cs) cover bindings, lazy loading, interruption and playback. | [speech/board.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/speech/board.rs) checks `primed_keyboard_and_controller_require_release_before_retrigger`. [speech/narration.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/speech/narration.rs) checks `on_demand_has_no_device_or_thread_before_first_permitted_cue`. |
| Caption audio | [CaptionAudioChecks](../../src/AccessRelayStudio/WindowsVerification/CaptionAudioChecks.cs) exercises pre-roll, hangover, self correlation and pre-volume capture. | [audio/tap.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/audio/tap.rs) checks `loopback_changes_generation_before_delivering_a_post_gap_packet`. [captions/stream.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/captions/stream.rs) checks `preroll_hangover_and_correlated_self_audio` and `simultaneous_outbound_audio_does_not_suppress_an_unrelated_teammate`. |
| Models and attribution | [CaptionModelChecks](../../src/AccessRelayStudio/WindowsVerification/CaptionModelChecks.cs), [CaptionVisualChecks](../../src/AccessRelayStudio/WindowsVerification/CaptionVisualChecks.cs) and [CaptionFusionChecks](../../src/AccessRelayStudio/WindowsVerification/CaptionFusionChecks.cs) cover worker recovery, visual evidence and speaker identity. | [speech/process.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/speech/process.rs) checks `failed_or_expired_exchange_does_not_poison_a_new_request` with synthetic replies. [captions/models.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/captions/models.rs) checks `bounded_framing_and_phrase_guards`. [captions/checks.rs](../../src/AccessRelayStudio/RemotePlay/MediaEngine/src/captions/checks.rs) checks `native_identity_and_account_boundary`, `capture_time_onset_overlap_lag_hold_and_expiry` and `bounded_history_partial_replacement_and_stale_results`. |

An initial WASAPI discontinuity can occur before command capture has any samples. A later gap stops listening and requires an explicit restart. Caption loopback rotates its stream generation at the gap before delivering new audio. Both consumers receive the boundary for each packet, including gaps within a single drain.

## Verification still required

Reserve a separate validation window for physical endpoint loss, pre-volume capture, negotiated chat, real model failure and restart, narration interruption and performance measurements. The virtual microphone host fixtures and the media engine cases remain unrun.

Use an isolated Experimental session and obtain consent before capturing a physical microphone.

1. Compare the managed baseline and native output using the same permitted reference input. Include Clean, Warm, Bright, Deep, Radio, dual EQ, formant shift, noise suppression and a combined chain. Vary input blocks from 31 to 2,880 samples. Compare peak, RMS, spectral response, pitch, dry/wet alignment, onset latency and tail duration.
2. Capture CPU, native allocation count, working set, managed GC, dropout counts, callback timing and missed deadlines after warm-up. Compare 44.1 kHz and 48 kHz endpoints, timer stalls and an intentionally slow model. Inspect the status counters alongside actual captured output.
3. Test rapid mute and unmute, unplug, reconnect, cancelled startup, output changes, permission denial, a missing helper, a raw-only helper, repeated profile swaps and a failed replacement. Check for one writer and absence of stale speech after each transition.
4. Exercise Xbox chat refusal, retry, player loss and reconnect, including a controller-triggered soundboard clip. Confirm media continues, expired blocks are discarded and caption input remains independent of local playback gain.
5. Finish a recording normally and during model lookahead. Cancel while finishing, reach the five-minute limit, replay twice, record again and close Studio. Confirm the intended take survives cancellation during finish and no audio is written to disk.
