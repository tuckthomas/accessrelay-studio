# Coral Edge TPU integration checklist

**Status** — Planned. No Coral runtime, driver, model, or device is required by Studio.

**Goal** — Test whether an optional Edge TPU can reduce host inference work or add useful observations without delaying controller output, pose tracking, audio, video, or shot timing. Keep RTMO on the selected CPU or CUDA provider. The first experiment uses a single device.

## 1. Establish the baseline

- [ ] Inventory each device by form factor, device path, serial number when available, runtime version, supported Windows driver, and USB controller or PCIe bus.
- [ ] For USB units, verify SuperSpeed negotiation, port power, and available bandwidth. Start with one directly connected device. Record whether the camera, controller, or audio interface shares its bus.
- [ ] Replay the same held-out gameplay clips with the same RTMO choice, capture resolution, provider, frame cadence, and background workload. Include crowded scenes, occlusions, motion blur, menus, and transitions.
- [ ] Record capture-to-observation and input-to-output p50, p95, and p99 latency, dropped frames, missed deadlines, audio underruns, CPU/GPU utilization, VRAM, and host memory. Save timestamps and counters without recording new personal footage by default.
- [ ] Separate time spent cropping, resizing, transferring, running inference, decoding, and consuming results. Establish run-to-run variance across at least three baseline passes.

## 2. Select one useful workload

| Candidate | First experiment | Comparison |
| --- | --- | --- |
| Ball localization | Train a small detector on labeled player and court crops. Include empty crops, crowd faces, and orange clothing as negatives. | Ball recall, false detections, center error and age against the current tracker |
| Player identity | Classify or embed player crops from the existing pose tracks. Include jersey changes, similar uniforms, and re-entry after occlusion. | Identity switches, reacquisition time and accuracy against appearance tracking |
| Possession | Combine ball location with wrist distance and track continuity. Abstain when evidence conflicts. | False possession changes, missed catches and delay against annotated transitions |
| HUD recognition | Test a bounded classifier for stable icon or digit regions before attempting general OCR. | Compare CPU time and recognition errors against the existing low-priority HUD reader |

- [ ] Start with ball localization in the game add-on. Keep detection separate from the controller decision until replay evidence supports integration.
- [ ] Treat a new detector as additional functionality. Claim an offload only if it replaces measured CPU or GPU work.
- [ ] Keep the game-specific crops, labels, models, thresholds, and fusion rules in Marketplace. Studio owns device discovery, scheduling, lifecycle, diagnostics, and generic inference contracts.
- [ ] Leave frame capture, RTMO, shot deadlines, and controller polling on their current paths. Do not route simple pixel tests through an accelerator.

## 3. Prepare and verify the models

- [ ] Choose a fixed-shape TensorFlow Lite model compatible with the Edge TPU. Existing ONNX files require a separate export or replacement.
- [ ] Split representative clips by session before training, calibration, and evaluation. Include different camera angles, outfits, environments, and lighting.
- [ ] Quantize to 8-bit integers using representative crops. Compare floating-point, quantized CPU, and compiled TPU outputs on identical held-out inputs.
- [ ] Compile on a supported Linux build host. Archive compiler output, operator placement, device runtime requirement, and peak memory. Measure any CPU fallback explicitly.
- [ ] Package version, license, SHA-256, byte length, input format, quantization scales and zero points, output schema, and supported devices. Verify before loading. Distribute the optional model separately from the shared RTMO weights.

## 4. Implement an optional backend

- [ ] Prototype the Windows x64 runtime with a small native interop layer or isolated worker. Verify device enumeration, runtime compatibility, and inference on each physical unit before integrating with Studio.
- [ ] Make the backend opt-in, with a per-task device selection and automatic return to existing processing on failure. Do not require DLLs on PCs without Coral hardware.
- [ ] Copy only the required region into a reusable buffer. Use a bounded queue with one pending frame per task. Replace old pending frames when a newer one arrives.
- [ ] Carry session generation, source generation, frame sequence, monotonic capture time, crop transform, and track ID. Reject stale, out-of-order, or mismatched observations before fusion.
- [ ] Publish results asynchronously. Never wait for a TPU on the frame, input, or release thread. Keep existing output when a result misses its deadline.
- [ ] Record queue drops, processing time, observation age, fallback reasons, device resets, and model ID. Expose status and a disable switch in Settings.
- [ ] Exercise disconnect, reconnect, suspend, shutdown during inference, model corruption, device contention, and missing runtime. Bound retries and release each device handle on shutdown.

## 5. Evaluate multiple devices

- [ ] Start with one resident model per TPU. Compare independent workloads on one and two devices, with shared and separate USB controllers where available.
- [ ] Measure transfer and CPU preprocessing overhead before assigning a third task. Compare end-to-end observation age as well as total throughput.
- [ ] Run a sustained test for at least 30 minutes. Check power, throttling, device errors, memory growth, audio continuity, and frame drops.
- [ ] Avoid splitting a single pose model across devices unless a separate experiment proves lower end-to-end latency.

## 6. Acceptance and rollback

- [ ] Alternate baseline and accelerated runs on the same replay set. Compare at least three paired runs with identical pose settings.
- [ ] Require no new missed controller or shot deadlines. Reject increases in p95 or p99 latency, dropped frames, or audio underruns beyond measured baseline variability.
- [ ] Require a reproducible reduction in host load or an improvement in a labeled game metric. Record false positives and regressions separately from overall accuracy.
- [ ] Validate on a PC without Coral and with every device disconnected mid-session. Confirm existing CPU and CUDA settings still work and persist.
- [ ] Keep the feature disabled by default until results, supported hardware, installation steps, and rollback instructions are documented.

## References

- [Coral USB Accelerator setup](https://coral.ai/docs/accelerator/get-started/)
- [Model requirements and supported operations](https://coral.ai/docs/edgetpu/models-intro/)
- [Edge TPU compiler and operator placement](https://coral.ai/docs/edgetpu/compiler/)
- [Multiple Edge TPUs and USB constraints](https://coral.ai/docs/edgetpu/multiple-edgetpu/)
- [Benchmark methodology](https://coral.ai/docs/edgetpu/benchmarks/)
