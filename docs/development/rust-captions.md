# Experimental live captions

The Experimental switch routes Live captions through the Rust media engine. Stable continues to use the managed pipeline. Both versions use the existing installation catalog, settings, Windows account protection for saved voices, accessible overlays and transcript export.

## Ownership and timing

* One native supervisor serializes start, replacement and stop. Xbox pre-volume audio and an explicitly selected PC playback loopback are mutually exclusive. The same subscription supplies a separate post-route outbound reference. Captions never start a microphone.
* The bounded tap supplies 16 kHz mono PCM and capture timestamps on the performance counter clock. Source discontinuities invalidate pending inference, discard partials and reset attribution. The audio worker segments 100 ms blocks with 200 ms pre-roll, 400 ms release and a maximum nine-second utterance. Final timestamps exclude release silence.
* A single-threaded CPU ONNX session evaluates the newest six segmentation frames of an 800 ms context. Missing or invalid segmentation degrades visibly to an adaptive energy gate. Self-speech matching uses waveform correlation over a 1.6 second reference history. The You option gives local speech a separate segmenter and removes its correlated echo from incoming clips.
* Up to eight queued phrases share one ordered model consumer. Newer prefixes replace queued prefixes with the same ID. Finalization fences late partial results. Only the same immutable prefix can reuse a transcription at finalization. Partial and final work expires after three and fifteen seconds of capture age, respectively.
* The isolated native speech host supports the two existing binary caption modes. Child startup has a 45 second deadline, an exchange has ten seconds, and resident workers retire after five idle minutes. The worker job terminates on cancellation or bad framing. Language selection remains in the audio.cpp transcriber. The CPU speaker module checks the version against the [Sherpa 2.0.4 C interface](https://github.com/k2-fsa/sherpa-onnx/blob/v2.0.4/sherpa-onnx/c-api/c-api.h) before opening the existing SpeakerHost runtime.
* Speaker samples require a final clip with at least 650 ms voiced audio and 8 dB estimated signal-to-noise ratio. Only two to twelve distinct sequential turns of at least 200 ms each with at most 60 ms overlap can trigger re-transcription. Concurrent speech keeps a single transcript line. Ambiguous identities preserve multiple visual labels.

## Video and privacy

The indicator worker requests one immutable lease from a matching active capture. It uses a separate slot from the predictor and releases the frame before OCR. A GPU-only surface stages the selected crop. Without a matching capture, the worker can open the selected HWND after verifying the process ID and visibility. Direct player fallback uses the adjusted video bounds. There is no desktop-wide fallback.

The worker yields to active shots and urgent OCR. It checks for a lit loudspeaker and rejects mute slashes and crosses before recognizing individual name rows. Windows OCR runs on the native worker with a 350 ms row deadline. Two of three votes confirm a label. Capture times determine onset, overlap, lead, lag and hold. Changing windows, profiles or capture generations clears the relevant timeline. Roster hints are optional.

The dispatcher passes setup and source changes, then polls display deltas at its existing 125 ms cadence. Each delta contains resolved lines, retained IDs and speaker display controls. The only vector export is the dedicated pinned-profile call for the Windows account storage adapter. The model key selects the saved profiles. A speaker model change clears the document before loading its own profiles. Raw audio, crops, OCR text and embeddings never enter the UI state, diagnostics or recording metadata through the caption service.

## Verification status

Source fixtures in the native captions module cover queue replacement, late generations, source gaps, self-speech, timestamps, speaker matching, overlap, aliases, hiding and pinning, crop geometry, voting, stale visual evidence, malformed replies and transcript limits. The Windows caption model verifier includes a native document lifecycle scenario when Experimental is selected.

The offline audio, fusion, document and native subscriber checks passed. Live worker probes, private caption OCR and full performance measurements remain open. Before production cutover, exercise both explicit audio sources, rapid toggles and model changes, dropped packets, device loss, unavailable OCR, slow or failed child processes, a stopped preview, simultaneous recording and recognition during timed gameplay. Confirm the selected backend and counters, final ordering, local echo handling, user-visible errors and absence of PCM or vectors in display snapshots. Compare CPU, managed allocations and latency against the same replay with captions disabled and enabled.

## Offline document check

After verification is authorized, place the matching Experimental `AccessRelay.MediaEngine.dll` beside WindowsVerification. The standalone `--rust-caption-document` option exercises the native document, synthetic pinned speaker import, editing, revision polling, persistence and reset. It uses the installed-only library resolver. The ABI probe checks graphics capabilities. The document check opens no audio stream and loads no speech or speaker model. The model and loopback checks remain separate.
