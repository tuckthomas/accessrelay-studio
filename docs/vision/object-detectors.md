# Object detectors

A game can have one object detector. Studio runs it once per frame and gives the same result to every active add-on for that title. The detector is optional. With no detector, or with the mode set to **Heuristics only**, add-ons work exactly as before.

Open **Settings → Pose estimation → Object detection**.

## Modes

| Mode | What runs | What controls the game |
| --- | --- | --- |
| **Heuristics only** (default) | Nothing new | The add-on's own detection |
| **Shadow compare** | The detector, for comparison | The add-on's own detection |
| **Auto** | The detector | The detector. The add-on's own detection takes over for any frame without a current result. |

Set a mode for a game, then override it for a single add-on if needed. A change applies to the next frame, also while a detection is running. Autopilot's mode includes the Lockdown Defender tracking it runs inside its own session.

In **Shadow compare**, a table shows how often the detector and each add-on gave the same answer. Agreement is not accuracy. Only labeled gameplay can show which side was right.

## Import and benchmark

**Import detector** opens the manifest of an exported model. Studio checks the size and SHA-256 of each weights file, then keeps one copy under `.shared/vision/<sha256>/objects.onnx`. Import works for titles that have an installed add-on with object detection.

**Benchmark** times 100 detections on CUDA, then on the CPU when the manifest has full-precision weights. The CPU can take over from CUDA only when its 95th percentile fits `cpuBudgetMs`. Without that measurement a CUDA failure returns add-ons to their own detection.

## Manifest

```json
{
  "schemaVersion": 1,
  "kind": "object-detector",
  "id": "example-ball",
  "version": "1.0.0",
  "license": "Apache-2.0",
  "xboxTitleId": 123456789,
  "classes": ["ball", "rim"],
  "input": { "width": 640, "height": 640, "frames": 1 },
  "output": { "layout": "yolo", "scoreThreshold": 0.35 },
  "intervalMs": 30,
  "maximumSkewMs": 34,
  "maximumAgeMs": 150,
  "cpuBudgetMs": 30,
  "fp16": { "file": "objects-fp16.onnx", "bytes": 1, "sha256": "…" },
  "fp32": { "file": "objects-fp32.onnx", "bytes": 1, "sha256": "…" }
}
```

- Use `gameId` in place of `xboxTitleId` for a game without a title ID.
- Inputs and outputs of both ONNX files are 32-bit floats with fixed shapes. The half-precision file converts inside the graph.
- `yolo` is `[1, 4 + classes, N]` with centers and sizes in input pixels. `corners` is two outputs: `[1, N, 4]` with left, top, right and bottom, then `[1, N, classes]` with the scores.
- `frames` can be 1, 2 or 3. Add `spacingMs` and `toleranceMs` for more than one. The history restarts at a camera cut or a source change.
- `maximumSkewMs` is the largest difference between a detection and the pose it is matched with. `maximumAgeMs` is the oldest result that still counts as current.

Studio scales frames with **nearest-neighbor** sampling, places them at the top left and fills the rest with 114. Train with the same steps. A different scaler changes how a small ball looks to the model.

## Timing guarantees

- The capture thread copies one small image and returns. One frame waits at most. A newer frame replaces it.
- Results that are too old, out of order or from an earlier video source are dropped.
- Detection pauses while a shot is armed. Shot timing never shares the GPU with a new detector job. Add-ons use their own detection for those frames.
- Diagnostic recordings store the detector state and boxes for each frame.

## Checks

From `src/AccessRelayStudio/WindowsVerification`:

- `--object-detector-checks <studio-directory>` covers scaling, manifests, modes, import, fan-out, late and stale results, a stalled model, history, rollback and recovery.
- `--object-detector-live <studio-directory>` loads the half-precision fixture through CUDA and reports its times.

These checks use a tiny fixture model. They do not measure a real detector. Accuracy needs labeled gameplay.
