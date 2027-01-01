# Live captions

**In beta testing.** Speaker attribution and latency are still being evaluated in online games.

Open **Audio & Captions** in the Studio sidebar, then **Live Captions**. Choose **Audio and Models** to select an installed speech-to-text model. If none are installed, **Browse speech-to-text models** opens Marketplace. Automatic selection uses the smallest installed model. Offline clip transcription keeps its own model selection.

Turn **Captions** on there, or use **Start live captions** in the Xbox player's settings. Captioning starts off. Stop All stops the caption workers.

## Choose an audio source

- **Xbox Remote Play** uses decoded audio before player volume and mute. Both media engines supply mono 16 kHz samples. Game commentary, crowd sounds and player chat can share this mix.
- **PC playback** listens to the default Windows playback device, including other applications. Switch to this source for an external chat app. It replaces the Xbox tap. It cannot recover speech silenced inside another app.
- **Own speech** can suppress matched echoes, transcribe Studio's outgoing voice as `[You]`, or ignore the outbound reference when assigning captions.

The transcript works without a visible player. For an overlay on an external window, select that window in Capture, enable window overlays and start capture.

## Match speakers

**Speaker Indicator** offers a bottom-left game region, Xbox Party Overlay, a custom region and audio only. The default game region is provisional. Preview a custom region on the video for 30 seconds and include every speaking icon and name. Keep unrelated text outside the box. An optional game provider can supply the region and a known roster. Caption OCR pauses during timing-sensitive actions.

If commentary is distracting, enable **Only caption voices with a visible indicator**. This also drops chat without a visible cue and cannot isolate commentary while someone is talking.

The built-in speaker model uses CAM++. Additional models are available under Marketplace voice models. A compatible custom ONNX file needs a trusted SHA-256 and license. Switching speaker models starts a new session. With matching off, captions use the visible name or `[Speaker]`. With matching on, an unknown voice can become `[Speaker 1]` and acquire its name later. When two names are lit and the voice is ambiguous, both names appear.

## Read and manage captions

Interim text is italic with an ellipsis. Final lines replace partial text. The optional screen reader announcement applies to new final lines while the page is open. Appearance controls apply to the player overlay.

**Transcript** holds the latest 500 lines in memory. Copy uses the visible search results. Export writes finalized lines to the chosen text file. **Speakers** supports renaming, merging, hiding and saving a voiceprint. Saving explicitly retains that voiceprint and name for the selected model, protected by the current Windows account.

**Clear session** removes temporary names, voices, transcript lines and pending recognition results. Saved voices remain until **Delete saved voiceprint** is selected. Clearing the session does not remove exported files or clipboard contents.
