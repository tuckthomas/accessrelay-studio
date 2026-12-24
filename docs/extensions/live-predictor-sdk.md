# Live predictor and controller actions

An installed game implementation may create `IVisionLivePredictor` from its
selected profile. The host passes a captured BGRA frame, monotonic receipt QPC,
source generation and a physical-input snapshot. The plugin returns an acquired
region, optional target interval, quality/uncertainty and explicit invalidation.
Game rules and opaque `PluginAssistance` settings remain in the package.
Source-window selection, capture, device lifecycle and output remain in Studio.

### Saving a profile with its controls

From beta.58, `supportsProfileControls` in the Vision state lets a plugin send
an optional `controls` object with `profileSave`. Supply a stable `profile.id`,
`controls.configuration` and `controls.shootButton`. Studio configures the
saved profile against its own Vision settings. If validation or writing those
settings fails, Studio restores the previous profile and selection. For a new
profile with no assistance settings, `initialize: true` also applies the supplied
`videoDelayMs`, `inputDelayMs`, `minimumConfidence` and `maximumUncertaintyMs`.

For a controls-only edit, send `signalConfigure` with `controlsOnly: true`,
the selected `profileId` and the same controls fields at the top level. Studio
checks the selection and requires detection to be stopped. This path preserves
the model preprocessing backend, calibration and stream telemetry.

This path bypasses ONNX loading, player-region tracking, OCR and GPU preprocessing.
It runs in the existing native capture worker, not the WebView or a Python process.
Preview images carry the matching observation rather than drawing current regions
over an older image. Detached previews reuse the same native session.

`VisionControllerAction` selects a qualified button release or a right-axis stroke.
Qualification never buffers initial passthrough. Only a fresh physical hold opens
an attempt; no prediction creates a physical input. Source, session and attempt tokens,
frame age, input freshness, deadlines and conflicting automation are checked by
the existing single controller arbiter.

Timing is `frameReceipt + targetInterval - videoEstimate - inputEstimate + correction`.
The arbiter subtracts local frame age once, at submission. A stroke starts the
curve-inverted anchor fraction of its duration before the chosen anchor. Updates
can replace a pending plan; once movement begins, its absolute clock is fixed.
At start, a valid forecast must be no older than 25 ms (or the stricter configured
frame-age limit). Subsequent output steps retain freshness/lateness guards.
Completion returns neutral and latches the axis until physical neutral. Stop,
disconnect, manual override, stale input/capture or an active competing sequence
cancels the plan; an interrupted ramp returns neutral. The scheduler wakes the
runtime and never writes the controller itself.

An up endpoint is submitted before neutral even when the configured end hold is
zero or a late wake crosses the nominal end. A minimum 2 ms up report separates
those writes; configured longer holds start from the actual up submission.

Native action receipts support plugin calibration. Configuration edits cannot
manufacture receipts; the host supplies the latest native receipt and observation
to `ApplyLiveCalibration`. Failed/disconnected output clears the receipt. A receipt
records local scheduling, not the time Xbox applied the report. Plugin-owned
validation must distinguish user feedback, measured latency and accuracy evidence.

Studio supports runtime contracts 1 through 22. Contract 22 adds
[notifications](installed-game-plugins.md#notifications). Contract 21 adds
[packages that supply audio](installed-game-plugins.md#add-ons-that-supply-audio)
and changes nothing for a predictor.

Contract 20 adds the optional
`FeedbackDecision.Notify`. Studio calls it once after `Describe`, with the value
in use and the final status, and shows the returned text over the game or as a
Windows notification, whichever the user chose. The latest one also stays under
the bell. Return `null` to show nothing. The add-on owns which results its
user wants to see and saves that choice.

Contract 19 adds
`IVisionFeedbackSession.ReviewLast`. Studio calls it when the player asks to
re-examine the last shot, from an assigned script or the player's menu. The
context holds that shot's receipt and result again, always after `Evaluate`,
with `Receipt.CorrectionMs` set to the correction now in use. Studio checks
and saves the decision like any other. Return `null` if reviews are not supported.

Contract 18 adds
`IVisionCaptureProfile.CreateSceneAnalyzer`. A plugin can return an
`IVisionSceneAnalyzer` that follows people across pose samples, gives each a
`VisionSceneRole` and marks who is `Relevant`. Studio draws relevant people
and saves the scene with diagnostic frames. The analyzer runs away from the
capture thread. Its result never reaches a predictor or the controller, and an
error stops only the scene. `IVisionPosePredictor.SceneFocus` lets the plugin
request closer overlay scans around its player between presses. Studio still
scans the whole frame about twice per second. `VisionPoseRequest.Subject`
carries the plugin's marker for the tracked player. Older plugins keep the
unfiltered overlay.

Contract 17 adds
`FeedbackDecision.AcceptTimingSettings`. Studio calls this optional callback
under the feedback lock after accepting a durable shared correction for the
active profile. The plugin can publish its matching offsets and return the
updated plugin settings. Studio validates and saves both in one profile write.
Rejection skips the callback. Group-only decisions continue to use
`IVisionFeedbackSession.CaptureTimingSettings`.

Contract 16 adds per-profile
feedback preferences and pose controls. A plugin can implement
`IVisionCaptureProfile.ConfigureFeedbackPreferences` to save preferences
without changing the selected assistance setup or its learned timing.
`IsPoseDetectionEnabled` and `ConfigurePoseDetection` expose the profile's
pose setting. `IVisionPosePredictor.PoseDetectionEnabled` lets the host
skip the pose worker while detection is disabled. Older predictors default
to their existing behavior.

Contract 15 adds optional
`VisionTriggerSample.MovementHistory` to the live context and action receipt.
Each `VisionMovementSample` contains a host stopwatch `Timestamp`, signed
`ComposedLeftX` and `ComposedLeftY`, and byte-valued `ComposedLeftTrigger`
and `ComposedRightTrigger`. Samples cover up to 500 ms, oldest first through
the press, with a limit of 1,024 polls. The host freezes the list for the
press. A new session or loss of controller eligibility starts a new history.
Handle a missing list or a shorter window immediately after reconnecting.

Contract 7 added a distance field to feedback observations. Contract 8 adds `VisionControllerAction.ContinueAfterTriggerRelease`. When enabled, a fresh press starts one action. Predictors use the host’s `ShotToken` and start timestamp to track it after the control returns to rest. Hold-based actions remain the default.

Contract 6 adds
`VisionSignalContext.MinimumStrokeLeadMs`, the scheduler's current budget for a
complete stroke including frame arrival age. A predictor can set
`WithdrawPendingForecast` when fresh meter evidence contradicts a scheduled
stroke before it starts. The controller keeps the physical hold and accepts a new
qualified forecast on the same press. A started stroke keeps its deadlines.
The React/UI API stays at version 1.

Focused verification: `tools/vision/Verification --meter-scheduler`. Game detection
and calibration checks belong to the separate plugin repository.

The [optional plugin services](installed-game-plugins.md#extension-responsibilities) provide session-specific feedback recognition and replay practice. Define game terms, result matching, proposal rules and user instructions in the installed package. A prediction or proposed correction still passes through the host’s session, input, telemetry and deadline checks.
