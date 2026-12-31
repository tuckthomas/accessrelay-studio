# Model checks on saved gameplay

29 December 2026 · Task 5.3 · Codex · Local, offline measurement

The benchmark used real game footage. Both workloads used the same decoded frames, model files, settings and Studio inference routines. No saved model choice, profile, recording, label or gameplay setting changed. A live connection, controller decisions and recording were outside this test. Their costs belong to the live workload gate.

## Reference observations

A private 77-second game recording at 1280 × 720 and 15 fps supplied 1,155 frames. The benchmark selected 180 in temporal order at source indices `floor(1155 × (i + 0.5) / 180)` for `i = 0…179`. The paced arm presents the selected frames at the source cadence. It compresses the 77 seconds to 12 seconds and uses the most recent scheduled frame if a prior inference runs late. Its drops count unprocessed scheduled inputs. The unpaced arm processes every frame. Both exclude video decoding and model startup. The measured time includes input transforms and the Studio model call.

A visual review of every fifteenth selected frame, starting at zero-based index seven, supplied the reference labels before any model outputs were read. These are evaluation annotations by Codex, separate from user training labels. They describe one recording with game overlays. The 12 frames are related observations, so comparisons are descriptive and provide insufficient evidence for automatic model selection.

- **Body detection** uses 51 selected, individually visible player torso locations. A detection counts if its box center lies within 13 pixels in a 480 × 270 view. A maximum one-to-one assignment prevents double counting. Unmarked spectators and other detections are excluded. This is target recall. Body keypoint accuracy, precision and player identity were not evaluated.
- **Hand detection** uses eight visually identifiable hands in 48 × 48 patches at the source resolution. Four ambiguous patches were excluded from scoring before inference. During timing the nearest annotated patch was reused between sampled frames. Studio resizes to 224 × 224, normalizes RGB and uses the existing 0.25 confidence floor. This score measures the confidence threshold on visible positives. It does not evaluate hand landmark coordinates, side or live crop selection.
- **Text** uses a 132 × 66 scoreboard crop at (893, 644) in 12 frames. The text detector received normalized BGRA and the recognizer ran on detected regions. A hit requires the complete visible team name after normalizing case and stripping spaces and nonletters. The same name repeats. No claims extend to other vocabulary or screens.

## Results

The host used an AMD64 Family 23 Model 113 CPU with 16 logical processors and a GeForce RTX 2070 with 8 GiB, driver 610.88. The runtime was ONNX Runtime 1.31.1.0, CUDA provider with CPU operators. RTMO used Studio’s full-frame pose worker with aspect-preserving BGRA resize, padding to 416 for T or 640 for S, M and L and mapping back to the source. Each runner warmed up for 10 untimed calls. The isolated arm ran next, followed by its already-warm paced arm. The two add-on runners used the models in the 2.2.17 package.

The positive metric is specific to each task. Compare the four RTMO rows with one another. A paced score excludes annotations on skipped frames. The isolated arm covers all reference observations.

| Runner | Workload | Processed / 180 | Dropped | Positive hits | Miss rate | p50 / p95 / p99 ms | Process CPU ms | Peak working set MiB | Mean device load / peak MiB |
|---|---|---:|---:|---:|---:|---|---:|---:|---:|
| rtmo-t | Isolated | 180 | 0 | 23/51 | 54.9% | 27.68 / 55.65 / 83.11 | 4031.2 | 1561.4 | 27.2% / 1797 |
| rtmo-t | Paced | 180 | 0 | 23/51 | 54.9% | 29.78 / 59.53 / 83.61 | 4296.9 | 1566.6 | 24.1% / 1811 |
| rtmo-s | Isolated | 180 | 0 | 36/51 | 29.4% | 31.52 / 81.22 / 105.18 | 4640.6 | 1592.0 | 30.3% / 1988 |
| rtmo-s | Paced | 178 | 2 | 36/51 | 29.4% | 26.48 / 58.90 / 125.22 | 4453.1 | 1595.4 | 28.1% / 1947 |
| rtmo-m | Isolated | 180 | 0 | 38/51 | 25.5% | 31.30 / 47.83 / 63.19 | 5187.5 | 1627.7 | 49.5% / 2090 |
| rtmo-m | Paced | 178 | 2 | 38/51 | 25.5% | 32.66 / 71.24 / 118.42 | 5484.4 | 1627.7 | 34.7% / 2030 |
| rtmo-l | Isolated | 180 | 0 | 36/51 | 29.4% | 41.62 / 62.39 / 96.88 | 6796.9 | 1724.4 | 64.3% / 2285 |
| rtmo-l | Paced | 180 | 0 | 36/51 | 29.4% | 43.05 / 62.15 / 71.38 | 6687.5 | 1724.4 | 45.2% / 2237 |
| hand | Isolated | 180 | 0 | 0/8 | 100.0% | 6.00 / 18.67 / 27.87 | 1015.6 | 1724.4 | 12.4% / 1813 |
| hand | Paced | 180 | 0 | 0/8 | 100.0% | 6.32 / 21.37 / 29.95 | 1218.8 | 1724.4 | 11.6% / 1850 |
| text | Isolated | 180 | 0 | 0/12 | 100.0% | 7.48 / 18.38 / 27.13 | 1281.2 | 1726.8 | 17.0% / 1864 |
| text | Paced | 180 | 0 | 0/12 | 100.0% | 8.63 / 26.22 / 41.29 | 1500.0 | 1726.8 | 10.7% / 1931 |

Nearest-rank percentiles refer to processed calls. Process CPU covers each measured arm. Peak working set includes the preloaded frames and is cumulative across this single process. GPU samples came from NVIDIA’s device-wide counter every 250 ms and may include concurrent processes. These measurements cannot be compared as a regression against older CPU blank-input timing or earlier recordings. No preference override was applied.

## Reproduction

From the workspace root, use PowerShell 7 with the locally staged Windows libraries and CUDA runtime. The helper reads a local recording identified by the existing replay metadata. The ONNX models are checked by the staged host loaders. The raw input digest must match before evaluation proceeds. Commands leave the installed environment and the recording untouched.

```powershell
pwsh -NoProfile -File .verification/database-final/models/replay.ps1
python .verification/database-final/models/report.py
```

The private evidence directory contains the preparer, independent labels, C# runner, scoring code, raw outputs, GPU samples and summary. It is excluded from both source repositories. The first launch of the isolated runner required the staged tensor assembly. The successful build and full run used that dependency. No data from the setup failure contributed to the results.

| Input | SHA-256 |
|---|---|
| rtmo-t | `20aad6e2e42359cac1c5b4a0b2da00e29bfe91a72a782fdcf287d273a04c1b24` |
| rtmo-s | `d0703d40d19f3921da51ae725402d5fdae4d2478c7442072d3101bd396f370d8` |
| rtmo-m | `750d872151ff4652f02c738efc3a547e112ce9b688fe920bc17f948e8c3afdac` |
| rtmo-l | `090096ca90f29163cc4f67137dcc0cd4b2ee95ea0af11764fbfda88dd2ae1140` |
| hand | `9fcea307b52350eec3366cd6ad4eb11f89cff58f2a482a60ec8704d0e012e63a` |
| text detector | `ea07c15d38ac40cd69da3c493444ec75b44ff23840553ff8ba102c1219ed39c2` |
| text recognizer | `e8770c967605983d1570cdf5352041dfb68fa0c21664f49f47b155abd3e0e318` |
| Studio Engine | `f992ca1c7ab306afef1ee25d5488b22a79dbfb8cd2301781a5c6bdcc4ec20176` |
| Studio Runtime | `d9359781a24c05b35fff40217de91c35e28396f4cdee7e50d1f23e7667402114` |
| Evaluation labels | `6bb46f182d4112a8a4971db6b5e6e90cf3b89f02bada7c5739f50259e077647c` |
| Harness | `984320a079cbb041887261078f240949ffb8c4b8aeccc3cd4a1cee9c1ce83e34` |
| Measurements | `5821db20819d808b2320f54865f17847e87646e88a05d2c9789534c6c575eae5` |
| Source recording | `b101649ea5bee144825bee0642dd73d7f864e66e9dfcb707814b6f3273cd63be` |
| Decoded BGRA frames | `275cde89dc092ee183bfe2adcf0284226d30ccdc9aafec021c06e706a48d967d` |
