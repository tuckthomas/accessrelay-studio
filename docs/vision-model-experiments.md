# Model experiments

Model design, dataset conversion, offline experiment commands and game-specific results are maintained by the [package authors](https://github.com/tuckthomas/accessrelay-marketplace). The host checks the model manifest, resolves a validated installation, measures native inference and retains local evidence. See the [host workflow](vision-model-workflow.md) for import and arming requirements.

## Recorded-window native probe

`tools/vision/Verification` also accepts
`--recorded-window <manifest> <float32-tensor> <cpu|cuda> <installed-runtime-root>`.
The runtime root explicitly selects the installed app's ONNX DLL rather than a
Windows/system copy. The tensor must exactly match the manifest's fixed input
shape. This observation-only probe loads the C# adapter, checks arming remains
blocked and measures 100 native calls after 10 warmups with reusable tensors.
Its JSON binds the model/input hashes and reports median/p95/p99 with host
transfers. Capture, tracking, preprocessing, stream latency and controller delivery
are excluded; this is not hardware acceptance.

`--import-observation-model <manifest> <saved-vision-settings>` uses the same
bounded, hash-checked model-library importer as the desktop app. It requires a
matching saved profile/camera and a manifest without release-validation evidence.
It does not select a live source, start inference or arm controller output.
