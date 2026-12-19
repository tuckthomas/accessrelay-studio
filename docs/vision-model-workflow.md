# Capture, model validation and calibration

Start a window or direct stream preview in **Live Gameplay**. A preview needs no game package, trained model or controller output. To train, install a compatible add-on under **Add-Ons** and select its workflow in **Model Training**. The [Marketplace repository](https://github.com/tuckthomas/accessrelay-marketplace) contains the game-specific recording instructions, dataset conversion tools, model designs and offline evaluation commands.

## Choose an installed model

Use capture-only mode for observation or recording. Import a model through its manifest, then choose the model for the selected source, profile, camera and backend. The library checks the manifest and model bytes. A model can be valid for observation and lack the evidence required to arm output. Keep the original model, manifest, validation report and calibration together.

## Current runtime contract

- One fixed-shape `float32` input named by the manifest, normally `frames`, with shape `[1,T,3,H,W]` (NTCHW).
- `T` is 2–16 temporal samples, oldest to newest. Their interval is declared in milliseconds. Large gaps reset history; source/session/attempt changes reset it too.
- The operator explicitly selects the intended player's normalized region in the source window. The first version uses a fixed region plus model identity confidence. The installed workflow can also supply a region tracker. Reacquire the player when framing changes. Identity loss during an action invalidates that attempt.
- Preprocessing identifier: `bgra8-player-crop-nearest256-bilinear-rgb-unit-ntchw-v2`. First sample a canonical 256×256 BGRA player crop: each grid pixel maps to `floor((origin + (gridIndex + 0.5) / 256 * extent) * sourceSize)`, clamped inside the source. Then bilinear pixel-center resize that canonical image with edge clamping; convert BGRA to planar RGB; divide by 255; subtract `rgbMean`; divide by `rgbStandardDeviation`. The live processor evaluates the virtual 256×256 grid directly without allocating it. Offline preprocessing uses the same explicit four-neighbor arithmetic, not Pillow antialiasing or an interchangeable framework resize.
- One `float32` output, normally `observation`, shape `[1,5]`: player identity confidence `[0,1]`, action confidence `[0,1]`, time-to-target milliseconds `[0,maximumPredictionHorizonMs]`, uncertainty milliseconds in that range, and normalized action phase `[0,1]`.
- Time-to-target is relative to the game state represented by the newest frame, not prediction completion time. The output arbiter accounts for measured local processing and calibrated video/input delay.
- Output uncertainty is a learned estimate that must be checked against observed held-out error. It is not a mathematically guaranteed error bound.
- `VisionModel` reuses `OrtValue` buffers. With CPU preparation, CUDA inference uploads/downloads host buffers and inference timing includes those transfers. Optional experimental GPU preparation binds D3D11/CUDA device memory directly, while the small result returns to CPU; it remains observation-only. See [GPU preparation and measured scopes](gpu-rgb-preprocessing.md).
- `ShotTracker` compares the actual preprocessed player-region pixels with one reusable previous-frame buffer. An unchanged region exceeding `MaximumFrameAgeMs` emits a negative player observation that cancels an existing release deadline, even if browser overlays outside the region keep repainting. Changed player pixels require a fresh temporal history; the controller arbiter still requires physical release/new press after a cancelled attempt. Exact equality is a conservative freeze heuristic, not proof that every changing image is current gameplay.
- Selecting CUDA requires CUDA registration and strict `session.disable_cpu_ep_fallback=1`. Unsupported GPU graphs fail visibly. Selecting CPU is a separate explicit mode and does not initialize CUDA. Capture-only operation remains available without a model. Validation evidence must name the actual selected provider as `CPUExecutionProvider` or `CUDAExecutionProvider`; missing legacy provider metadata cannot arm output.

The native ONNX Runtime 1.31.1 Windows CUDA provider used during implementation imports CUDA **13** cuBLAS DLLs. Use the actual provider's dependency checks rather than older documentation assuming CUDA 12. The GPU Windows NuGet replaces the CPU-native package; do not load two incompatible `onnxruntime.dll` builds in one process. Existing CPU audio inference can use the same GPU runtime's CPU execution provider.

For an experimental publish with scoped NVIDIA redistributables already installed, `scripts/Start-VisionExperiment.ps1 -AppPath <published-exe> -CudaRuntimeRoot <redistributable-directory>` adds DLL directories to the child process's search path. It checks required cuBLAS/cuDNN DLL names and does not modify the global PATH, install a driver or start Python. Installed DLL names alone do not prove load/inference compatibility; the actual CUDA-only warm-up check must pass.

## Record clips and label them

Choose a profile in the installed workflow, check the source and framing, and start **Record training clip**. Recording and diagnostic capture are mutually exclusive. Training disarms assistance. Wait for finalization before changing profiles, closing the source or opening a clip for review. Interrupted recordings retain their incomplete status.

Keep original pixels, capture timestamps, configuration and input evidence together. The add-on defines which regions to identify, what feedback means and how to prepare data for its trainer. Use the shared review timeline to mark intervals against the captured frames. Physical input timestamps alone cannot establish a target phase. The [evidence guide](vision-training-evidence-design.md) describes the portable checks and historical label keys.

## Offline training and export

The host resolves the workflow declared by the selected verified package. Select local training and output folders and review the provider and run settings. The add-on supplies its own Python entry point and dependencies. A candidate import never starts capture or enables output. Keep evaluation footage independent of the training and validation sets. See [model experiments](vision-model-experiments.md) and [GPU preprocessing](gpu-rgb-preprocessing.md).

## Arming evidence and hardware trials

A deployment manifest's optional `validation` object declares **locked** report thresholds and sample-count requirements, `datasetId`, calibration procedure, report filename and SHA-256. `VisionValidationEvidence` and `VisionValidationReport` in `VisionModelManifest.cs` are the authoritative schema-1 field definitions. The example manifest intentionally omits validation.

Runtime acceptance requires all of the following:

1. Model SHA-256 and report SHA-256 match the files.
2. Model version, profile fingerprint, game/camera configuration, actual selected execution provider, dataset and calibration procedure match. Manifest evidence and report must both explicitly name the same provider. Old reports missing this field remain observation-only.
3. The report is a final held-out evaluation with meter off, no mandatory player icon, locked matching thresholds, sufficient target/negative samples, acceptable coverage, identity accuracy, prediction error and false-release rate.
4. A separately reviewed actual hardware report establishes the virtual-controller route, the configured local-deadline miss rate, sufficient attempts and at least the declared hardware session duration (minimum 30 minutes).
5. The source dimensions and selected player crop match the validated report. Runtime settings cannot weaken its confidence, uncertainty or freshness thresholds.

Merge verified hardware measurements into the report only after actual trials, then recalculate the report hash and update the manifest. Keep the underlying evidence and measurement scope. Do not mark `hardwareValidated=true` merely to unlock the UI. Hashes detect mismatched/changed files; they do not authenticate the truth of self-authored accuracy claims or replace human review.

Treat CPU and CUDA as separate deployment contexts. Switching the UI backend must not inherit the other provider's live hardware acceptance; collect and bind matching evidence before arming again. Numerical equivalence on offline clips is useful but does not prove equal live latency or jitter.

Calibration helper `VisionCalibration.Estimate` accepts reviewed **measured signed millisecond errors**, where positive means late. It proposes `newCorrection = previousCorrection - medianError` and reports residual p95. Five samples produce only a provisional estimate, not a release gate. Coarse early/late labels are rejected. Bind saved calibration to manifest hash, source size/crop, animation, game/camera and procedure; invalidate after those change.

In the UI, observe the selected source with the candidate manifest, then stop observation and use **Export calibration template**. The JSON envelope contains `schemaVersion`, `modelManifestHash`, `animationProfile`, `gameVersion`, `cameraConfiguration`, `executionProvider`, `captureWidth`, `captureHeight`, `crop`, `previousCorrectionMs`, `estimatedVideoDelayMs`, `estimatedInputDelayMs`, `procedureVersion` and `attempts`. Fill in the actual measurement procedure and reviewed attempts such as `{ "shotId": "unique-id", "reviewed": true, "hasMeasuredSignedError": true, "signedReleaseErrorMs": 12 }`. **Review measured calibration** rejects mismatched context, including a missing or different provider, and requires confirmation of the resulting estimate before saving. Raw unbound attempt arrays are not accepted. Changing the source, model, provider, crop, activation control or delay settings clears the previous correction; manually entered correction values are tuning settings, not validated accuracy evidence.

## In-app performance measurements

Start observation to populate the **Live vision performance** panel. It shows the actual inference provider and model context, processed frames/rate, model decisions/inferences, replaced capture frames, automated releases and missed deadlines. Capture-only mode can measure local capture/processing; model-decision and inference statistics remain unavailable without their respective samples. A stale/frozen-region policy rejection that runs no inference counts only as frame processing, not a model decision or a sample toward the 100-decision comparison gate.

Five timing rows report samples, latest, p50, p95, p99 and maximum milliseconds over bounded recent windows of up to 2,048 samples: local frame age when processing starts, frame to model decision, processing of all frames, player preprocessing, and inference including transfers. Frame age begins at the PC's capture timestamp, not the Xbox render time. Budget exceedances use the same recent decision window. Worker allocated bytes and observed process GC counts help investigate jitter; collection counts do not measure GC pause lengths. Helper output handoff remains a latest queue-to-pipe-flush estimate with no percentile sample history, and does not establish Xbox receipt.

Use **Save performance run** to write a local JSON snapshot with configuration context, and **Load performance run** to select a baseline. Comparisons require at least 100 model decisions in each run and matching non-provider context; selecting a different backend is allowed for comparison. Preserve the same model, source/crop, action profile, camera and timing settings. Different live scenes remain uncontrolled inputs, so reported p95/p99 changes are observed differences, not a controlled benchmark or gameplay-accuracy result. Capture-only snapshots cannot establish model performance. Raw gameplay frames are not part of a performance snapshot.

The intended-player tracker is not implemented by these metrics. Legacy inference uses a manually selected fixed crop; new acquisition retains the full scene for tracker development. A future camera-aware tracker needs resolution/scale-relative body regions, temporal stabilization, identity-loss cancellation and matching per-frame dataset provenance before its performance or accuracy can be compared fairly.


## Verification

~~~powershell
dotnet run --project tools/vision/Verification/VisionModelVerification.csproj -c Release
dotnet run --project src/AccessRelayStudio/Verification/Verification.csproj -c Release -- --vision-only
~~~

The portable checks cover the model contract and controller arbitration. End-to-end timing claims require a measured target system and a validated add-on. For raw captures and device observations see [diagnostics](vision-diagnostic-recordings.md).
