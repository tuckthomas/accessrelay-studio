# Shared pose models

Open **Settings → Pose estimation**. Choose a default for the PC and an optional override for each installed game. **Use default** removes an override. **Automatic** on a game keeps that title benchmark-driven even when the global default is fixed. Changes take effect on the next capture session.

| Model | Square input | Role |
| --- | ---: | --- |
| RTMO-t | 416 | Required base model and recovery option |
| RTMO-s | 640 | Optional |
| RTMO-m | 640 | Optional |
| RTMO-l | 640 | Optional |

Studio groups add-ons with the same canonical Xbox title ID. An add-on without a title ID uses its game ID. A session shares the selected pose worker across the active features. Hand and text models remain with the original capture package.

## Automatic selection

1. Run **Benchmark all models** once per execution provider. This downloads missing [OpenMMLab body7 ONNX models](https://github.com/open-mmlab/mmpose/tree/main/projects/rtmo), checks the extracted length and SHA-256, and installs each once. Choosing a specific model also fetches it on demand.
2. Use a representative capture with assistance idle for a gameplay benchmark. Studio samples four frames into memory. With capture stopped it uses a synthetic frame, which can underestimate crowded scenes.
3. Each model receives ten warm-up runs and forty timed samples. The timer covers resizing the BGRA input, inference, decoding and coordinate mapping. It excludes model loading, video decoding, GPU frame retrieval, controller processing and game-specific tracking.
4. Automatic selects the largest installed model whose 95th percentile meets the applicable interval. Right-stick movement uses 30 ms, training profiles use 40 ms, and ordinary movement uses 80 ms. A concurrent shot predictor can tighten the movement budget. Diagnostic scheduling and release deadlines remain independent.
5. With no qualifying measurements, Studio uses RTMO-t. Eight consecutive completed inferences over budget step Automatic down one eligible level for that worker. A manual selection stays fixed under load. Failed loads fall back to a smaller eligible model or the base dependency.

Timings are separate for CPU and CUDA. Changing device, display driver or model digest invalidates the corresponding measurements. Rerun the benchmark after changing hardware or workload. A new complete run replaces the measurements for that provider. Canceling a test retains the previous report.

## Storage and verification

The shared library holds `.shared/vision/<sha256>/pose.onnx`, `selection.json` and per-provider `benchmark-*.json` reports under `.shared/vision`. The required tiny dependency remains pinned by the add-on manifest. Optional model metadata belongs to the Studio host. No download occurs on a frame or controller thread.

From the Studio project directory, run the Windows verification project with these arguments.

- `--rtmo-checks` checks ranking, isolation, persistence, image dimensions and corrupt input.
- `--rtmo-live-checks <studio-directory>` loads the four installed models through the CUDA worker and exercises fallback.
- `--rtmo-benchmark <studio-directory> <archive-directory> <frames.bgra> cuda` benchmarks 1–120 tightly packed 1280 × 720 BGRA frames in order. Use `cpu` for a separate CPU report. Supply the original archives for any missing models. This command imports missing models into the selected Studio installation and saves a report there. It times at least 60 samples and at least three passes after warm-up.

Detection counts include bystanders. Use labeled clips to assess correctness separately.
