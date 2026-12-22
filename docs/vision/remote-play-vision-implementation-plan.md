# Capture and inference architecture

The [desktop host](../development/desktop-architecture.md) accepts window capture and [Xbox Remote Play](../remote-play/xbox-remote-play.md). A user can start a preview with no installed game, model or controller output. Recording, live inference and controller output have separate start and stop actions.

## Responsibilities during a session

1. Studio identifies the source, timestamps each frame, and passes the selected profile and camera context to the [installed implementation](../extensions/installed-game-plugins.md). It keeps preview presentation separate from the capture lifetime.
2. The implementation selects the regions and interprets observations. Studio provides the [predictor contract](../extensions/live-predictor-sdk.md), frame processing, model loading and inference. A change to the source or model context invalidates incompatible calibration.
3. The controller service owns physical input, arming, scheduling and cancellation. A feedback session can propose a correction for a completed action. Studio checks the active session, receipt and correction bounds before applying it.
4. Studio keeps raw frames, input evidence and review decisions together. The package defines the labels and supplies its training workflow. Use the [model workflow](vision-model-workflow.md) for the shared tensor format and the [diagnostic recording guide](vision-diagnostic-recordings.md) for replay.

The original game implementation plan and experiments are maintained with the add-on in [AccessRelay Marketplace](https://github.com/tuckthomas/accessrelay-marketplace). See [host validation](remote-play-vision-validation.md) for independent checks.
