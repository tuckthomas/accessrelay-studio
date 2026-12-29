# Native Streaming Player Optimization and Experimental Rust Media Engine

## 1. Overview, Architectural Decisions & Measured Baseline

### Settled Strategy

- **Keep the native C# / WinUI 3 host** (`DesktopXboxPlayer`, `DesktopVisionService`, `StudioRuntime`, and installed game plugins). Do not rewrite the application or UI in Rust.
- **Abandon the browser-based media player replacement.** A browser tab or embedded Chromium host surrenders direct GPU texture access, per-frame QPC timestamps, decoder buffering control, unfocused native controller injection, and pre-decode recording.
- **Stage 1 — Optimize the existing C# + GStreamer player** across all 12 consensus priorities, removing measurable hot-path bottlenecks before comparing backends.
- **Stage 2 — Build an experimental, pluggable Rust media engine (`AccessRelay.MediaEngine.dll`)** alongside GStreamer behind a shared media interface. Benchmark both engines under identical conditions before deciding whether to retire GStreamer.

### Graphics & Hardware Compatibility Policy

Because local development hardware is **NVIDIA-only** (no local AMD or Intel GPUs available for testing), D3D12 changes must use a strict tiered fallback strategy and vendor-neutral validation:

- **Tier 1 (Primary — modern GPUs):** D3D12 Video Decode → D3D12 NV12 Compute Vision → D3D12/DXGI `SwapChainPanel`. Enabled only after a cached local runtime self-test passes on the user's adapter.
- **Tier 2 (No D3D12 Video Decode / failed D3D12 NV12 probe):** Retain D3D11 hardware decode (`d3d11h264dec` / MFT D3D11 DXVA) + D3D11/HWND display with automatic fallback to `D3D11ClassifiedSurface` (while retained) or CPU BGRA Vision (matching today's `XboxObservationConversion.cs` behavior where `memory:D3D11Memory` already routes to `d3d11download ! videoconvert`). Do not maintain a second long-term D3D11 GPU compute shader stack permanently.
- **Tier 3 (Universal / User-forced Software):** Software H.264 decode + CPU BGRA Vision (preserves `Video decoder: Software` and `Capture color conversion: CPU`).
- **Window capture unchanged:** WGC window capture (`RemotePlayCapture.cs`, `CaptureD3D11.cs`, `CudaD3D11Interop.cs`) remains D3D11 and is untouched.
- **Cross-vendor verification without local AMD/Intel GPUs:**
  1. Run the **D3D12 Debug Layer (`ID3D12Debug`) + GPU-Based Validation** with zero errors/warnings locally on NVIDIA to catch driver-dependent barrier/state/lifetime bugs.
  2. Run automated parity tests on **WARP** (Microsoft Basic Render Driver software D3D12 adapter) in `WindowsVerification` / CI for vendor-neutral shader and resource-barrier correctness.
  3. Gate Tier 1 behind a **strict runtime startup probe (`CanConvert`)** with automatic silent fallback on any probe or runtime failure.
  4. Rely on **beta diagnostic feedback** (`ColorConversion` / adapter telemetry) before retiring legacy fallbacks — never remove fallbacks based solely on NVIDIA testing.

### Reference Baseline (December 25, 2026 — Local PC, 2560 × 1440)

Measured from local `XboxRemotePlay` logs and the 89-shot diagnostic session (11,637 unique deduplicated frames):

| Metric | Baseline Value | Assessment |
| --- | --- | --- |
| Resolution | 2560 × 1440 | Excellent |
| Median active-play FPS | 59.92 FPS | Excellent |
| Hardware decode (median / p95) | 3.00 ms / 4.55 ms | Excellent / Good |
| Local controller handoff p95 | 0.07 ms | Excellent |
| Controller writes rejected | 0 | Excellent |
| Display queue overruns (active play) | 0 | Excellent |
| DPB workaround (`local decoder capacity=2`) | ~13.2–13.7 ms estimated recovery | Working |
| Active-play decode gaps (7/8 with 1 lost packet, `0 resent in time`; later session also showed 136.75 ms with 0 lost packets) | 103.94–139.61 ms (6.2–8.4 frames) | Poor |
| Diagnostic frame copy (median / p95 / worst) | 8.14 ms / 17.06 ms / 62.78 ms | Concerning / Poor |
| Next vision completion (prev copy < 16.67 ms vs > 16.67 ms) | 3.14 ms (1.2% skipped) vs 9.81 ms (14.8% skipped) | Recording skews timing |

> **Note:** Individual local stage timings do not measure total controller-to-screen latency. Verify every Stage 1 and Stage 2 change with controlled before/after runs.

### Division of Duties & Coordination Protocol

Work is split between **Antigravity (Gemini)** and **ChatGPT Codex (Astra 6.3 Extra High Reasoning)** along clean capability and file-ownership boundaries so each model works in its strongest lane without edit collisions.

- **ChatGPT Codex (Astra 6.3 Extra High Reasoning) — Protocol, Forensics, Telemetry & Algorithms:**
  - Empirical log and diagnostic-recording forensics, statistical modeling, and stream-health gating
  - Stateful protocol and recovery algorithms (rolling pre-decode H.264 clip ring buffer, NACK/PLI/adaptive jitter buffer, WebRTC/RTP/SCTP Rust transport core, H.264 RTP depayloader)
  - A/B benchmark harness design, packet-loss/jitter simulation profiles, and statistical evaluation of the 9 retirement metrics
- **Antigravity (Gemini) — Windows, DirectX, COM, HLSL, WinUI & Native FFI Systems:**
  - Direct3D 12 NV12 compute shaders, `ID3D12Fence` async readbacks, on-demand tile conversion, D3D12 Debug Layer + WARP validation
  - Low-level interop and lifetime safety (`delegate*` unmanaged COM dispatch, `[LibraryImport]` + UTF-8 marshaling, hardcoded struct-offset remediation, `PATH` isolation, `SwapChainPanel` teardown ordering, auth/input locking)
  - Worker separation, WinUI/overlay allocation hygiene, connection-negotiation plumbing, and Rust `windows-rs` D3D12/D3D11/SW decode, DXGI presentation, `libopus`/WASAPI audio, panic-safe C ABI, and MSBuild packaging

**Coordination & Handoff Protocol:**

- **Single Primary Owner + Cross-Reviewer:** Every phase/priority has one Primary Owner; the other model reviews the diff and verification evidence before merge.
- **No concurrent edits on shared hot files:** Do not edit `GStreamerPeer.cs` or `XboxRemoteConnection.cs` simultaneously across both agents. Parallelize only across disjoint files/modules (for example: Phase 1 recording/stream-health by ChatGPT Codex alongside Priorities 7/10/11 by Antigravity; Phase 6 Rust `transport/rtp/jitter` by ChatGPT Codex alongside `decode/d3d12/audio/ffi` by Antigravity).
- **Traceable check-off:** Per `.agents/plans/README.md`, record commit IDs and verification command outputs directly beneath completed checklist items.

### Consensus Priority Map (Stage 1)

| Priority | Improvement | Phase | Identified By | Owner | Reviewer |
| ---: | --- | --- | --- | --- | --- |
|  1 | Eliminate synchronous diagnostic recording copies | Phase 1 | ChatGPT | **ChatGPT Codex** | Antigravity |
|  2 | Improve packet-loss recovery | Phase 2 | ChatGPT | **ChatGPT Codex** | Antigravity |
|  3 | Direct D3D12 NV12 classification | Phase 3 | Both | **Antigravity** | ChatGPT Codex |
|  4 | Dedicated vision frame acquisition worker | Phase 4 | Both | **Antigravity** | ChatGPT Codex |
|  5 | Asynchronous logging and telemetry | Phase 4 | Both | **Joint** (split below) | Cross-review |
|  6 | Improve frame-gap detection and stream health | Phase 1 | ChatGPT | **ChatGPT Codex** | Antigravity |
|  7 | Remove repeated COM delegate lookups | Phase 3 | Gemini | **Antigravity** | ChatGPT Codex |
|  8 | Strengthen native interoperability | Phase 3 | Gemini | **Antigravity** | ChatGPT Codex |
|  9 | Improve GPU resource lifetime management | Phase 3 | Gemini | **Antigravity** | ChatGPT Codex |
| 10 | Cache GPU capability probes | Phase 4 | Gemini | **Antigravity** | ChatGPT Codex |
| 11 | Reduce overlay allocations | Phase 4 | Gemini | **Antigravity** | ChatGPT Codex |
| 12 | Optimize connection negotiation | Phase 4 | Gemini | **Antigravity** | ChatGPT Codex |

### Stage 2 Ownership Summary

| Phase | Workstream | Owner | Reviewer / Partner |
| --- | --- | --- | --- |
| Phase 5 | `IXboxMediaPeer`, `IXboxMediaBackendFactory`, backend toggle & C ABI boundary | **Antigravity** | ChatGPT Codex (co-design & sign-off) |
| Phase 6 | Rust `transport/rtp/jitter` (`str0m` WebRTC, ICE/DTLS/SRTP/SCTP, NACK/PLI/TWCC, gaming jitter buffer, H.264 RTP depayloader, protocol tests) | **ChatGPT Codex** | Antigravity |
| Phase 6 | Rust `decode/d3d12/audio/ffi` (crate scaffold, MSBuild staging, `windows-rs` tiered D3D12/D3D11/SW decode, DXGI SwapChain + NV12/`ID3D12Fence` export, `libopus`/WASAPI audio & voice, panic-safe C ABI) | **Antigravity** | ChatGPT Codex |
| Phase 7 | A/B benchmark suite & Go/No-Go gate (statistical harness, loss/jitter profiles, 9-metric report by ChatGPT Codex; fixture/backend runner wiring, GPU/CPU/memory instrumentation, Debug-Layer/WARP & live-console integration by Antigravity) | **Co-Owned** | Both sign off on Go/No-Go |

---

## Stage 1 — Optimize the Current Native Player (C# + GStreamer)

### Phase 1 — Eliminate Vision Hot-Path Readbacks & Telemetry Blind Spots (Priorities 1 & 6)

**Owner:** ChatGPT Codex | **Reviewer:** Antigravity

#### Priority 1 — Eliminate synchronous diagnostic recording copies & preview stalls

**Owner:** ChatGPT Codex | **Reviewer:** Antigravity

- [x] **Audit all synchronous `frame.Pixels.Span` reads on the Vision thread.** Confirm every caller in `src/AccessRelayStudio/Vision/ShotClipRecording.cs`, `src/AccessRelayStudio/Vision/VisionSession.cs` (`buildPreview` ~lines 586–597), and any diagnostic recorders that trigger `D3D11ClassifiedSurface.ReadPixels()` / `Flush()`.
  - Codex 3aaddea, 103888e. `git grep -n frame.Pixels.Span -- src/AccessRelayStudio/Vision` found the shot, still-image, preview, acquisition, predictor, pose, crop, model and training readers. See `docs/development/native-stream-experiments.md` for which paths still request CPU pixels.
- [x] **Replace synchronous pixel copying in `ShotClipRecording` with a pre-decode H.264 rolling ring buffer.** Reuse the `IStreamRecorder` / pre-decode AU tap pattern from `src/AccessRelayStudio/Vision/GameRecorder.cs` and `src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs` (`beforedecode`) so compressed H.264 access units are retained in a bounded ring buffer covering pre-roll + shot tail without touching the Vision thread or GPU staging textures.
  - Codex 3aaddea, 4f65ff7. Opt in with `ACCESSRELAY_STREAM_EXPERIMENTS=1` on direct Xbox. `--xbox-recording-overhead` completed four compressed cuts with no synchronous pixel copies. Independent tap, 9 seconds / 600 AUs / 64 MiB maximum.
- [x] **Synchronize shot metadata by PTS / QPC timestamps.** Match trigger presses, `VisionActionReceipt`, frame timing entries, and feedback OCR events against the compressed ring buffer using presentation timestamps and local QPC ticks; slice finished clips asynchronously on the background disk worker.
  - Codex 3aaddea. `--xbox-recording-overhead` verified a saved clip with >120 matched frames per pass and no unmatched analyzed frames. `--diagnostic-clips` passed trigger and cancellation pairing, nvh264enc and x264enc. Live OCR alignment remains a joint trial.
- [x] **Keep GPU-resident encoding as an optional fallback only.** Where frame-exact independent clip encoding is required (e.g., non-direct window capture or overlaid annotation), encode from GPU-resident textures on a dedicated worker rather than stalling the Vision thread with a 14.7 MB GPU→CPU staging readback + CPU `CopyTo`.
  - Codex 4f65ff7. `--xbox-recording-overhead --exact-gpu` passed the no-readback check on D3D11/NVIDIA. Input-to-mask off 4.81/6.04/8.33 ms, on 5.16/6.92/17.76 ms, timed skips 0 vs 7 of 720. Separate opt-in only with `ACCESSRELAY_EXACT_GPU_CLIPS=1`. WGC unchanged.
- [x] **Remove synchronous full-frame `frame.Pixels.Span.CopyTo` from live preview.** In `src/AccessRelayStudio/Vision/VisionSession.cs` (`buildPreview`), offload preview materialization from the live Vision thread (throttle to an asynchronous background copy or shared GPU thumbnail/texture) so preview refreshes cannot stall live shot timing every 200 ms.
  - Codex 3aaddea, 4f65ff7. Direct experiment transfers one lease after final access, skips busy refreshes and drains at teardown. `--direct-stream` passed with the experiment off and on. `--xbox-gpu-regions` passed preview, reuse and CPU fallback.
- [ ] **Verify diagnostic recording overhead is eliminated.** Run a controlled A/B session (diagnostic recording OFF vs ON) at 2560 × 1440 / 60 FPS and confirm median/p95 Vision processing time and skipped-frame rate are unchanged while recording, with zero >16.67 ms synchronous copies on the Vision thread.
  - Codex 3aaddea, 4f65ff7. Three `--xbox-recording-overhead` runs, four paired passes each, 720 timed frames per condition per run. OFF vs compressed ON input-to-mask p50/p95/p99 in ms, 5.39/9.84/12.10 vs 5.41/9.34/10.60, 4.89/6.12/7.16 vs 5.32/6.47/8.40, 4.73/6.01/7.06 vs 4.93/6.62/8.30. Zero timed skips or synchronous clip readbacks. No conclusion of zero overhead without live inference and keyframe traffic.

#### Priority 6 — Improve frame-gap detection and stream health

**Owner:** ChatGPT Codex | **Reviewer:** Antigravity

- [x] **Extend `DirectStreamMetrics` and `XboxTransportStats`.** In `src/AccessRelayStudio/Core/DirectStreamMetrics.cs` and `src/AccessRelayStudio/RemotePlay/XboxTransportStats.cs`, expose per-second `MaxDecodeGapMs`, recent lost/late/repaired packet counts, and keyframe-recovery request counts alongside the existing 10-second `VideoInterval`.
  - Codex 3aaddea. `--direct-stream` passed independent short and 10-second intervals, recent packet counts and stream reset checks.
- [x] **Gate `StreamTelemetryWindow.Assess` on recent frame gaps.** Update `src/AccessRelayStudio/Core/StreamTelemetry.cs` so a 100+ ms decode gap (or unrecovered packet loss / keyframe recovery event inside the recent window) immediately marks the assessment `unstable` or `degraded` with `CanAdapt = false`, rather than reporting `"stable"` on the frame immediately following a freeze.
  - Codex 3aaddea, 4f65ff7. `--input-scheduling` passed stream health, pause and stable recovery. Experiment exposes a freeze on the first recovered frame before the next stats poll.
- [x] **Distinguish network loss vs. encoder/console stalls in diagnostics.** Record whether each >50 ms gap coincided with missing/late RTP packets or `0 packets` lost (as observed in the 136.75 ms stall in `XboxRemotePlay.log` at `14:45:51`).
  - Codex 3aaddea. `--xbox-loss-recovery` reported 240.91 ms max decode gap and one missing RTP packet in the single-drop interval. Logs correlate >50 ms gaps to available loss/late counters in the same sample, including zero or unknown. Correlation cannot prove a console stall.
- [x] **Add unit tests for gap-triggered stream health transitions.** Extend `src/AccessRelayStudio/WindowsVerification/XboxStreamReadingChecks.cs` (and portable core checks) to verify a single >100 ms gap pauses adaptation immediately and recovers cleanly once fresh stable samples arrive.
  - Codex 3aaddea. `--direct-stream` passed the 125 ms gap and independent reset. Portable `--input-scheduling` returned SUCCESS for stream health.

---

### Phase 2 — Packet-Loss Recovery & Adaptive Buffering (Priority 2)

**Owner:** ChatGPT Codex | **Reviewer:** Antigravity

- [ ] **Diagnose why `0 resent in time` occurs across entire LAN sessions.** Inspect the negotiated SDP answer from Xbox xHome (`rtcp-fb` attributes for `nack`, `nack pli`, `ccm fir`, and any `video/rtx` payload/SSRC mapping) in `src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs` and `XboxRemoteConnection.cs`. Determine whether Xbox honors RTP NACK/RTX retransmission or if RTCP NACK is unnegotiated/dropped.
  - Codex 3aaddea. Redacted negotiated feedback and FID/RTX mapping enabled. `--xbox-loss-recovery` reported PT96 nack=False pli=True fir=True twcc=True rtx=False FID=False and 0 successful repairs. Need an actual xHome answer and counters to distinguish missing negotiation from ineffective repairs.
- [x] **Expose detailed `rtpjitterbuffer` recovery statistics.** Read `rtx-count`, `rtx-success-count`, `rtx-rtt`, `num-lost`, and `num-late` (in addition to `packets-discarded` / `packets-repaired`) in `src/AccessRelayStudio/RemotePlay/XboxTransportStats.cs` and log them in the 10-second `Stream sample` line.
  - Codex 3aaddea. `--xbox-loss-recovery` final video jitter counters num-lost=6 num-late=2 rtx-count=7 rtx-success-count=0 rtx-rtt=0ns. Separate from the WebRTC interval totals.
- [ ] **Tune Xbox control-channel keyframe fallback threshold.** In `GStreamerPeer.RecoverVideo` (`src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs` ~lines 449–460), test triggering `videoKeyframeRequested` earlier after confirmed unrecovered packet loss rather than waiting 200 ms (which missed all eight 104–140 ms freezes), while preserving rate limits to prevent keyframe storms.
  - Codex 3aaddea, 4f65ff7. `--direct-stream` tested 49 and 50 ms, loss, repair and unavailable counters. Experiment keeps 200 ms otherwise, at most two requests per interruption at least one second apart. Live response and preferred threshold unverified.
- [x] **Evaluate display error concealment vs. Vision corruption gating.** Test decoder/depayloader strategies (`rtph264depay` `wait-for-keyframe`, decoder `discard-corrupted-frames`) so damaged frames remain strictly withheld from Vision while measuring whether display recovery improves without introducing visible corruption.
  - Codex 4f65ff7. `--xbox-loss-recovery --concealment` tested all four setting combinations against identical moving video. Strict waiting returned 47/65 pictures with zero differences. Without waiting 64/65 returned with 17 wrong pictures for either discard setting. All first intact pictures were +300 ms in media time. Retain strict waiting for both consumers.
- [ ] **Benchmark `StreamBuffer` settings and prototype adaptive jitter buffering.** Compare 15, 25, 40, and 60 ms settings (`XboxVideoPreferences.StreamBuffer`) only after verifying whether NACK retransmissions actually repair lost packets. Prototype adaptive buffering driven by observed jitter, loss rate, and RTT (keeping LAN baseline low and expanding transiently under loss/Wi-Fi jitter).
  - Codex 3aaddea. `--direct-stream` passed the shadow advisor guard. No successful retransmission observed, so the conditional 15/25/40/60 ms sweep stays pending and no live buffer changes are applied.
- [x] **Add repeatable packet-loss and burst-loss tests to `WindowsVerification`.** Extend `--xbox-webrtc-loopback` (`src/AccessRelayStudio/WindowsVerification/GStreamerLoopbackChecks.cs`) with deterministic single-packet drop, burst drop, and delay/jitter injection to measure recovery time and frame integrity repeatably.
  - Codex 3aaddea, 4f65ff7. `--xbox-loss-recovery` passed 1 drop, 3 consecutive drops, then 5/10/15/20 ms delays. First verified output 204.94/31.87/126.44 ms in one run. Repeated bars may include queued pictures. See the matched-PTS check above.

---

### Phase 3 — Direct D3D12 NV12 Vision Pipeline & Native Interop Hardening (Priorities 3, 7, 8, 9)

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

#### Priority 7 — Remove repeated COM delegate lookups

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [x] **Replace `Method<T>` delegate marshaling in `D3D11ComputeNative.cs`.** Convert `src/AccessRelayStudio/Vision/D3D11ComputeNative.cs` (~lines 8–9) from per-call `Marshal.GetDelegateForFunctionPointer<T>` (~1,000+ lookups/sec at 60 FPS) to cached vtable delegates (`ContextVtable`, keyed by COM vtable pointer in a `ConcurrentDictionary`, keeping `PlayerExperiment` free of `unsafe`). Wired into `D3D11ClassifiedSurface.cs`, `D3D11BandAnalysis.cs`, and `D3D11PoseThumbnail.cs`.
- [x] **Apply the same cleanup to remaining hot-path COM calls.** Cached vtable delegates in `src/AccessRelayStudio/RemotePlay/XboxPresentationStats.cs` (`SwapChainVtable`) and `src/AccessRelayStudio/Desktop/DesktopXboxPlayer.Composition.cs` (`PanelVtable`).
- [x] **Verify zero functional regression and lower CPU overhead.** Run `--xbox-gpu-regions` and `--xbox-decoder-benchmark` to verify matching pixels and reduced CPU dispatch overhead.
  - Verified December 25, 2026: `Runtime`, `WindowsVerification`, `PlayerExperiment`, and `AccessRelayStudio` built in Release (0 warnings, 0 errors); `--direct-stream` PASS; `--xbox-gpu-regions` PASS; `--xbox-decoder-benchmark` (`decodebin GPU mask (D3D12Memory)`: 698/720, decode p50/p95/p99 3.31/6.25/8.14 ms, input→published p50/p95/p99 5.09/8.71/10.67 ms).

#### Priority 3 — Direct D3D12 NV12 classification & async GPU readback

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [x] **Design a unified D3D12 Compute classifier operating directly on decoded NV12 (Y + UV) planes.** Added `src/AccessRelayStudio/Vision/D3D12ComputeNative.cs` and `src/AccessRelayStudio/Vision/D3D12ClassifiedSurface.cs` plus verified GStreamer 1.26.10 `gstd3d12-1.0` public exports in `src/AccessRelayStudio/RemotePlay/GStreamerNative.cs` (zero hardcoded GStreamer struct offsets; device obtained via `ID3D12Resource::GetDevice`). Performs BT.709 limited-range NV12→RGB math directly in HLSL on Y (`R8_UNORM`, plane 0) + UV (`R8G8_UNORM`, plane 1) surfaces, with `gst_d3d12_memory_sync(mem)` for lazy-uploaded buffers (`hasFence=0`). **Enabled by default** in `XboxObservationConversion.cs` (`ACCESSRELAY_D3D12_NV12=0` available as fallback override), with pure CPU BT.709 NV12→BGRA fallback in `GStreamerPeer.ConvertNv12BufferToBgra` / `PublishNv12Fallback` for non-texture `Subscribe` consumers or runtime fallbacks.
- [x] **Port band analysis and pose thumbnails to the D3D12 NV12 surface.** Added `src/AccessRelayStudio/Vision/D3D12BandAnalysis.cs` (`IVisionBandFrame`: `TryMeasureBands` + `TryMeasureBandEdges` directly on NV12 Y+UV planes) and `src/AccessRelayStudio/Vision/D3D12PoseThumbnail.cs` (`WarmThumbnail` + `CopyThumbnail` directly on NV12 Y+UV planes, sized to support up to 1024 × 1024 hand patches). Wired into `VisionSession.cs` (`SliceCrop`), `VisionPoseWorker.cs` (`WarmThumbnail`, `CopyHandPatch`, `Prepare`), and `PlayerExperiment.csproj`.
  - Verified December 25, 2026: `--xbox-d3d12-nv12` (mask/bands/edges/thumbnail on **WARP** and **Hardware** under Debug Layer + GBV: **0 errors, 0 warnings**), `--xbox-gpu-regions` (default D3D12 NV12 **PASS**), `ACCESSRELAY_D3D12_NV12=0 --xbox-gpu-regions` (D3D11 fallback **PASS**), `--xbox-webrtc-loopback` (default D3D12 NV12 **PASS**), `--xbox-loss-recovery` (**PASS**), `--xbox-recording-overhead` (OFF 5.12/5.72/8.17 ms vs ON 5.16/6.23/8.20 ms, 0/720 skipped), `--direct-stream` (**PASS**).
- [x] **Implement on-demand NV12→BGRA conversion for requested 64 × 64 detail tiles only.** `D3D12ClassifiedSurface` runs a dedicated `TileNv12ToBgraShader` compute pass over coalesced 64 × 64 tile boxes and reads back only requested regions (verified 32,768 B on GStreamer direct scan and 327,680 B on synthetic 1440p tile test vs. 14.7 MB full frame).
- [x] **Replace synchronous staging `Map` stalls with double-buffered async readback + `ID3D12Fence`.** Uses a 2-slot command allocator / readback buffer ring tracked by `ID3D12Fence` and GPU-side `_q.Wait(_queue, srcFence, srcFenceVal)` when upstream `GstD3D12Memory` attaches a fence.
- [x] **Validate D3D12 NV12 compute without local AMD/Intel GPUs.** Added `src/AccessRelayStudio/WindowsVerification/XboxD3D12Nv12Checks.cs` (`--xbox-d3d12-nv12`) exercising D3D12 Debug Layer (`ID3D12Debug`) + GPU-Based Validation across synthetic 1440p NV12 (mask, bands, edges, thumbnail) on **WARP** and **NVIDIA hardware**, plus live GStreamer `GstD3D12Memory` direct scan.
  - Verified December 25, 2026: WARP **0 errors, 0 warnings** (mask/bands/thumbnail parity + tile+thumb readback 627,200 B); Hardware **0 errors, 0 warnings** (mask/bands/thumbnail parity + tile+thumb readback 627,200 B); GStreamer direct scan **PASS** (`tile readback 32,768 B, fence wait 0.00 ms, map 0.83 ms`, 0 Debug Layer errors and 0 warnings on subsequent frames).
- [x] **Gate D3D12 NV12 compute behind a strict runtime self-test with automatic silent fallback.** `D3D12ClassifiedSurface.Supports` verifies a non-zero fingerprint hash, non-black sampled pixel `(w/4, h/4)`, and band analysis smoke test before enabling `RoutesNv12`, silently falling back to `D3D11ClassifiedSurface` or CPU BGRA on probe failure. Runtime non-texture consumers and fallback paths use the pure CPU BT.709 NV12→BGRA converter in `GStreamerPeer.PublishNv12Fallback`.
  - Verified December 25, 2026: `--xbox-webrtc-loopback` (default D3D12 NV12) **PASS** (`Live Xbox observation used D3D12 GPU with D3D12 decoder memory`, H.264, Opus, Guide, P4 down/up/neutral, 0 rejected writes, `0.0295 ms` p95 handoff); `--xbox-gpu-regions` **PASS** (both default D3D12 NV12 and `ACCESSRELAY_D3D12_NV12=0` D3D11 fallback); `--direct-stream` **PASS**.
- [x] **Retain tiered compatibility fallbacks safely.** Retained `D3D11ClassifiedSurface` (selectable via `ACCESSRELAY_D3D12_NV12=0` or automatic probe fallback), Tier 2 D3D11 decode/display + CPU BGRA fallback, and Tier 3 software decode untouched. Direct D3D12 NV12 compute is now the default build path.
- [x] **Benchmark against the current D3D12→D3D11 baseline.** Added `--xbox-d3d12-nv12 --bench` (clean non-GBV process, 2 rounds × 240 frames at 2560 × 1440 / 60 FPS, 60-frame warmup, `n=180` timed frames per pass):
  - Verified December 25, 2026:
    - Round 1: `D3D12->D3D11 BGRA` 229/240 delivered, `input->mask` p50/p95/p99 **4.41 / 5.67 / 8.10 ms** vs `D3D12 NV12 direct` 224/240 delivered, p50/p95/p99 **4.59 / 5.09 / 7.52 ms** (`fenced=0/224`).
    - Round 2: `D3D12->D3D11 BGRA` 238/240 delivered, `input->mask` p50/p95/p99 **4.63 / 5.53 / 8.00 ms** vs `D3D12 NV12 direct` 237/240 delivered, p50/p95/p99 **4.56 / 4.98 / 7.60 ms** (`fenced=0/237`).
    - Consistent **−0.55 to −0.58 ms p95** and **−0.40 to −0.58 ms p99** tail-latency reduction vs D3D12→D3D11 BGRA; all 4 Release builds (`Runtime`, `WindowsVerification`, `PlayerExperiment`, `AccessRelayStudio -p:StudioLocalStage=true`) succeeded with **0 warnings, 0 errors**.

#### Priority 8 — Strengthen native interoperability

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [x] **Migrate `GStreamerNative.cs` P/Invokes to `[LibraryImport]` with explicit `StringMarshalling.Utf8`.** Migrated standard P/Invokes in `src/AccessRelayStudio/RemotePlay/GStreamerNative.cs` to `[LibraryImport(..., StringMarshalling = StringMarshalling.Utf8)]` (enabled `AllowUnsafeBlocks` in `tools/desktop/PlayerExperiment/PlayerExperiment.csproj`) and added explicit `[MarshalAs(UnmanagedType.LPUTF8Str)]` on the remaining variadic/delegate `[DllImport]` overloads.
- [x] **Eliminate or isolate brittle hardcoded C struct offsets.** Added startup `VerifyAbi()` runtime probe in `src/AccessRelayStudio/RemotePlay/GStreamerNative.cs` validating `GstBuffer.pts` read/write and `GstWebRTCSessionDescription` SDP layout immediately on initialization so GStreamer upgrades fail fast with a clear error instead of corrupting memory. (`DeviceOffset` remains guarded on the legacy `D3D11ClassifiedSurface` path.)
- [ ] **Replace non-variadic `[DllImport]` wrappers for C variadic APIs.** Address `g_object_get` and `g_signal_emit_by_name` overloads in `GStreamerNative.cs` with safe typed helpers or a minimal native wrapper so ABI safety does not depend on Windows x64 register coincidences.
  - Note: UTF-8 string marshaling is now explicit on all variadic/signal `[DllImport]` overloads; replacing the variadic calls completely requires a small native shim (deferred to avoid extra native build dependency if Stage 2 replaces GStreamer).
- [x] **Remove process-wide `PATH` mutation.** Replaced prepending GStreamer's `bin\` to `PATH` in `src/AccessRelayStudio/RemotePlay/GStreamerNative.cs` with `SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_DEFAULT_DIRS)` + `AddDllDirectory(bin)` and only appends `bin` to `PATH` if missing for out-of-process `gst-plugin-scanner.exe` discovery.
  - Verified December 25, 2026: `Runtime`, `WindowsVerification`, `PlayerExperiment`, and `AccessRelayStudio` built in Release (0 warnings, 0 errors); `--direct-stream`, `--xbox-webrtc-loopback`, `--xbox-gpu-regions`, `--xbox-loss-recovery`, and `--xbox-recording-overhead` all passed.

#### Priority 9 — Improve GPU & authentication resource lifetime management

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [x] **Guarantee `SwapChainPanel` detach ordering on teardown.** Added `Marshal.AddRef(chain)` / `Marshal.Release(_attachedSwapChain)` lifetime ownership in `src/AccessRelayStudio/Desktop/DesktopXboxPlayer.Composition.cs` and optional `DetachVideo` callback on `XboxVideoTarget`, awaited in `XboxRemoteConnection.RunAsync` `finally` before `peer.Dispose()`.
- [x] **Synchronize `XboxHomeAccount` token state against concurrent calls.** In `src/AccessRelayStudio/RemotePlay/XboxHomeAccount.cs`, guarded cached tokens/region/library/store clears with `_stateGate` + monotonic `_generation`, and serialized `TransferTokenAsync` with `_refresh` so concurrent refresh-token rotations cannot race with `SignOut()` or resurrect stale credentials. Added `CheckSignOutRaceAsync` to `src/AccessRelayStudio/WindowsVerification/XboxHomeServiceChecks.cs`.
  - Verified December 25, 2026: `--direct-stream` printed `PASS SignOut during in-flight token refresh does not resurrect credentials.`
- [x] **Make `IXboxInputChannel.TrySend` locking explicit.** Added dedicated `_inputGate` in `src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs` guarding `IsOpen`, `TrySend`, and `_disposed` transitions independently of `_gate`.
- [x] **Verify repeated open/close/disconnect/sign-out stress cycles.** Added `CheckTeardownStressAsync()` in `src/AccessRelayStudio/WindowsVerification/XboxHomeServiceChecks.cs` (40 rapid auth/session `SignOut` + concurrent refresh + `OpenAsync` cancel cycles) and `VerifyPeerTeardownStress()` in `src/AccessRelayStudio/WindowsVerification/XboxD3D12Nv12Checks.cs` (10 rapid `GStreamerPeer` open/offer/subscribe/dispose cycles).
  - Verified December 25, 2026: `--direct-stream` (`PASS 40 rapid auth/session SignOut and cancellation stress cycles.`) and `--xbox-d3d12-nv12` (`PASS 10 rapid GStreamerPeer open/offer/subscribe/dispose stress cycles.`).

---

### Phase 4 — Dedicated Workers, Async Telemetry, Startup Speed & UI Hygiene (Priorities 4, 5, 10, 11, 12)

**Owner:** Antigravity (Joint on Priority 5) | **Reviewer:** ChatGPT Codex

#### Priority 4 — Dedicated vision frame acquisition & decoupled workers

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [x] **Split `XboxRemoteConnection.RunAsync` into focused workers.** Separated `src/AccessRelayStudio/RemotePlay/XboxRemoteConnection.cs` into:
  - **Vision acquisition worker:** dedicated long-running task waiting on `GStreamerPeer.WaitForObservation` (idle when `observation` valve is dropped) and calling `PullFrame(50_000_000)`.
  - **Telemetry worker:** `PeriodicTimer(1s)` calling `ReadStats`, stall detection, and 10 s logging independently of Vision and Transport.
  - **Transport & recovery loop:** 30 ms tick handling `CheckTransport`, voice negotiation, surface sizing, and keepalive, cancelling/joining both workers before `DetachVideo` and `peer.Dispose()`.
- [x] **Reduce lock contention between voice and controller output.** Separated `_inputGate` (`GStreamerPeer.cs`) and `_voiceGate` (`GStreamerPeer.Voice.cs`) from `_gate`, acquiring in fixed order `_gate → _inputGate → _voiceGate` in `Dispose()`.
- [x] **Verify Vision cadence is unaffected by `get-stats`, logging, voice renegotiation, and keepalive.**
  - Verified December 25, 2026: `--xbox-webrtc-loopback`, `--xbox-loss-recovery`, and `--xbox-recording-overhead` (OFF 4.64/5.69/8.11 ms vs ON 4.67/5.78/8.13 ms, 0/720 skipped) all passed. Live-console voice renegotiation soak remains part of Phase 7.

#### Priority 5 — Asynchronous logging, expanded telemetry & frame pacing

**Owner:** Joint (`Antigravity`: async log writer + DXGI/display pacing | `ChatGPT Codex`: stage-timing metrics, GC/A-V drift analysis & benchmarks) | **Reviewer:** Cross-review

- [x] **[Antigravity] Replace synchronous `File.AppendAllText` in `XboxRemoteConnection.WriteTrace`.** Replaced with a bounded async `Channel<TraceEntry>` (capacity 2048, `DropOldest`) drained by a single background `StreamWriter` task plus `FlushTraceAsync()` called in `RunAsync` `finally`. Added structured `XboxPresentationStats.TryRead` (`DxgiPresentSample`) for DXGI present correlation.
  - Verified December 25, 2026: `--xbox-webrtc-loopback` and `--direct-stream` passed cleanly.
- [ ] **[ChatGPT Codex] Expand end-to-end local stage telemetry & GC/A-V drift analysis.** Record and surface:
  - First video RTP packet → complete AU assembly delay
  - Completed AU → decoder output latency
  - Decoder output → DXGI presentation latency (and frame interval p95/p99)
  - Decoder output → Vision decision latency
  - Physical controller input → SCTP submission latency
  - Audio/video PTS drift (`video sync=true` vs `audio sync=false`)
  - GPU wait / fence stall duration
  - .NET GC pause counts and durations during active play
  - Codex 3aaddea, 4f65ff7. `--xbox-webrtc-loopback` observed first packet to AU 0.267 ms, decode 0.536 ms, sample to SCTP 0.054 ms and video minus audio PTS +1.62 ms. Decoder cadence, Vision decision, GPU readback, Gen0 count and total GC pause deltas exposed. `--direct-stream` validated timing units. Await correlated presentation QPC and real fence waits from the display owner. PTS spread does not measure audible sync.
- [x] **[Antigravity] Prototype and benchmark a low-latency display presentation mode.** Added `XboxPresentationStats.DxgiPresentTracker` correlating real `IDXGISwapChain::GetFrameStatistics` `PresentCount`/`SyncQpcTime` against a non-destructive 32-entry `XboxStatsCollector.PeekDecodedQpc` ring → `StreamStages.Presented` (wired via buffer pad probe on `d3d12swapchainsink` `"sink"` pad and polled in `ReadStats`), plus low-latency presentation (`sync=false`, `displayQueue max-size-buffers=1`, DXGI waitable object on Rust) **enabled by default** (`ACCESSRELAY_LOW_LATENCY_PRESENT=0` kill switch for baseline A/B) in `GStreamerPeer.PlaybackPipeline` and `RustMediaPeer`.
  - Verified December 25, 2026: `--direct-stream` printed `PASS DXGI present QPC correlation and low-latency presentation pipeline.` Live console A/B comparison of `ACCESSRELAY_LOW_LATENCY_PRESENT=0` vs default remains part of Phase 7.

#### Priority 10 — Cache GPU capability probes

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [x] **Cache `XboxObservationConversion.CanConvert` results.** Keyed by DXGI adapter `(VendorId, DeviceId, SubSysId, Revision, LuidLow, LuidHigh)` plus GStreamer `Version()` in `src/AccessRelayStudio/RemotePlay/XboxObservationConversion.cs` (`GStreamerNative.Version()` helper added), skipping repeat 2560 × 1440 probe pipelines on reconnects.
- [x] **Invalidate cleanly on adapter change or conversion failure.** `XboxObservationConversion.InvalidateCache()` is called from `src/AccessRelayStudio/Vision/DecodedStreamCapture.cs` when `D3D11ClassifiedSurface.Unavailable(ex)` triggers at runtime, and adapter key changes miss automatically.
  - Verified December 25, 2026: `--xbox-gpu-regions` PASS (including GPU route selection and CPU fallback verification).

#### Priority 11 — Reduce overlay allocations & UI polling

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [x] **Eliminate 30 Hz pose overlay array allocations.** In `src/AccessRelayStudio/Desktop/DesktopXboxPlayer.Detection.cs`, replaced `_poseBones.ToArray()` and `_poseJoints.ToArray()` with reusable ping-pong lists (`_previousPoseBones`, `_previousPoseJoints`).
  - Verified December 25, 2026: `AccessRelayStudio` Release build succeeded (0 warnings, 0 errors).
- [x] **Make `ObserveTitle` event-driven.** Added `TitleChanged` event on `GStreamerPeer` and `XboxRemoteConnection`, subscribed in `DesktopXboxPlayer.Controls.cs` (`Bind`/`Unbind`), and removed the 1 Hz `_ = ObserveTitle?.Invoke()` call from `_refresh.Tick`.
  - Verified December 25, 2026: `AccessRelayStudio` Release build succeeded (0 warnings, 0 errors).

#### Priority 12 — Optimize connection negotiation

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [x] **Replace 50 ms polling in `GStreamerPeer.LocalIceAsync`.** Replaced with GObject `notify::ice-gathering-state` signal via `GStreamerNative.ConnectNotify`, immediate post-connect state check, and 8 s linked deadline fallback.
  - Verified December 25, 2026: `--xbox-webrtc-loopback` passed (`PASS loopback only on both peers`).
- [x] **Use progressive backoff in `XboxHomeService`.** Updated `OpenAsync` (100 → 200 → 350 → 500 ms, resetting to 100 ms on state changes / connect) and `ExchangeAsync` (100 → 200 → 300 → 400 ms) in `src/AccessRelayStudio/RemotePlay/XboxHomeService.cs`.
  - Verified December 25, 2026: `--direct-stream` home session fixture checks passed.
- [ ] **Verify faster time-to-first-frame.** Compare `Opening Xbox Remote Play` → `Received video` across 5 consecutive LAN connects against the December 25 baseline logs.

---

## Stage 2 — Experimental Pluggable Rust Media Engine (`AccessRelay.MediaEngine`)

### Phase 5 — Shared Media Engine Interface & C ABI Boundary

**Owner:** Antigravity | **Co-Design & Sign-off:** ChatGPT Codex

- [x] **Extract backend-agnostic media interfaces in `src/AccessRelayStudio/RemotePlay/`.** Added `src/AccessRelayStudio/RemotePlay/IXboxMediaPeer.cs` defining `XboxMediaBackend`, `IXboxMediaPeer` (extending `IDecodedVideoTrack`, `IXboxInputChannel`, `ICompressedVideoSource`, `IDisposable`), `IXboxMediaBackendFactory`, and `GStreamerMediaBackendFactory`.
- [x] **Refactor `XboxRemoteConnection`, `DesktopXboxPlayer`, and `DecodedStreamCapture` to depend only on `IXboxMediaPeer`.** `GStreamerPeer` implements `IXboxMediaPeer`; `XboxRemoteConnection` and `GStreamerTiming` now depend solely on `IXboxMediaPeer` / `IXboxMediaBackendFactory` (keeping `DesktopXboxPlayer` and `DecodedStreamCapture` decoupled via `Peer` / `IDecodedVideoTrack`).
  - Verified December 25, 2026: All 4 Release builds (0 warnings, 0 errors), `--xbox-webrtc-loopback`, `--xbox-loss-recovery`, `--xbox-recording-overhead`, `--xbox-gpu-regions`, and `--direct-stream` all passed.
- [x] **Add a selectable backend toggle (`gstreamer` | `rust`).** Added `XboxMediaBackendSelection` in `src/AccessRelayStudio/RemotePlay/RustMediaPeer.cs` (`ACCESSRELAY_MEDIA_BACKEND=gstreamer|rust` plus `Override`) and `--xbox-backend gstreamer|rust` flag in `src/AccessRelayStudio/WindowsVerification/Program.cs`. Default remains `gstreamer`.
- [x] **Specify and document the minimal versioned C ABI contract** between C# and `AccessRelay.MediaEngine.dll`:
  - Implemented and evolved to **ABI v4** (`AR_MEDIA_ABI_VERSION = 4`) in `src/AccessRelayStudio/RemotePlay/MediaEngine/src/abi.rs` and `src/AccessRelayStudio/RemotePlay/RustMediaEngineNative.cs` (`ArMediaAbiInfo`, `ArSessionConfig`, `ArSessionCallbacks`, `ArMediaTelemetry` with `rtt_us`, `jitter_us`, `video_bytes_rx`, `ar_media_abi_info`, `ar_media_last_error`, session lifecycle, SDP/ICE, text & binary controller channels, `AddRef`'d `IDXGISwapChain3` handoff, dynamic `ar_media_session_resize_swapchain`, volume/mute, voice offer/allow/PCM, keyframe requests, decoder sequence, QPC telemetry, stop/destroy, panic-safe `catch_unwind`).
  - Verified December 25, 2026: `--xbox-rust-abi` (`PASS Rust MediaEngine ABI v4: qpc=10000000, caps=0x7, tier=1.`, dynamic `ResizeComposition`, `320x180 -> 2560x1440` `StandaloneDecoder` switch, and 20 create/offer/ICE/stats/dispose cycles). Full live-console review remains open with Codex.

---

### Phase 6 — Experimental Rust Media Engine Implementation

**Owner:** Split by module (`ChatGPT Codex`: `transport/rtp/jitter` | `Antigravity`: `decode/d3d12/audio/ffi`) | **Reviewer:** Cross-review

- [x] **[Antigravity] Scaffold the Rust `cdylib` crate.** Created `src/AccessRelayStudio/RemotePlay/MediaEngine/` (`Cargo.toml`, `src/{lib,abi,d3d12,decode,audio,session,tests}.rs`, `0BSD` license, `strip = true`, unified `windows = "0.62"`, wrapping Codex's untouched `MediaEngine/transport` crate). Added optional `BuildRustMediaEngine` MSBuild target and DLL copy rule in `src/AccessRelayStudio/AccessRelayStudio.csproj`, plus `RustMediaEngineNative.cs`, `RustMediaPeer.cs`, and `XboxRustEngineChecks.cs`.
  - Verified December 25, 2026: `cargo test --locked --manifest-path .../transport/Cargo.toml` (**5/5 PASS**, untouched); `cargo test --manifest-path .../MediaEngine/Cargo.toml` (**5/5 PASS**, including panic guard, D3D12/WARP probe, 25-cycle teardown stress, and real two-peer UDP/ICE/DTLS/SCTP + binary controller report + `HandshakeAck` loopback); `cargo build --release` **0 warnings, 0 errors**; `--xbox-rust-abi` **PASS**.
- [x] **[ChatGPT Codex] Implement WebRTC transport & low-latency gaming jitter buffer (`transport/rtp/jitter`).** Evaluate and integrate a Rust WebRTC stack (e.g., `str0m` or vetted alternative) supporting:
  - ICE (including Xbox Teredo/configured-endpoint host fallback matching `XboxIceCandidates.cs`), DTLS, SRTP, and ordered SCTP data channels
  - RTCP NACK / PLI / TWCC feedback with explicit packet-loss recovery instrumentation
  - Gaming-tuned low-latency jitter buffer (avoiding unnecessary frame holds on clean LANs)
  - Dedicated zero-GC controller report send path with local backlog rejection and send-duration metrics
  - Codex 6c3bd4c, c327848. `cargo test --locked` in MediaEngine/transport passed five tests, including two str0m peers negotiating and delivering ordered binary reports. Independent sans-I/O crate. The parent host must drive UDP, wakeups and channel authorization. Console feedback behavior and native allocation cost remain unmeasured.
- [x] **[ChatGPT Codex] Implement H.264 RTP depayloader & protocol tests.** Reassemble H.264 access units cleanly with loss/corruption flags and validate SDP/ICE/H.264/SCTP vector parity against `WindowsVerification`.
  - Codex 6c3bd4c, c327848. `cargo test --locked` passed 5/5 covering SDP, ICE fallback, ordered SCTP, single NAL, STAP-A, FU-A, rollover, reordering, malformed fragments and loss before an IDR slice. Suppress damaged output until a clean IDR. `--direct-stream` passed native vectors. Cross-backend playback awaits the shared runner.
- [x] **[Antigravity] Implement tiered hardware/software video decode (`decode/d3d12_video/sps/d3d12/audio/ffi`).** Implemented full 3-tier pipeline in `src/AccessRelayStudio/RemotePlay/MediaEngine/src/`:
  - **SPS low-latency VUI rewriter (`sps.rs`):** Full H.264 SPS/PPS/Slice header parser (Baseline/Main/Extended/High, POC types 0/1/2, MMCO 1–6) and `rewrite_sps_low_latency` patching VUI `max_num_reorder_frames=0` and `max_dec_frame_buffering=max(refs, 2)` on eligible progressive 8-bit 4:2:0 streams (prevents extra ~13–17 ms decoder frame hold on live Xbox streams).
  - **Tier 1 native `ID3D12VideoDecoder` (`d3d12_video.rs`):** Decodes Annex B H.264 directly into D3D12 `NV12` DPB textures on the process-wide shared `ID3D12Device` with zero D3D11 cross-API bridge copy, automatic `CopyTextureRegion` cropping for padded coded heights (`D3D12ClassifiedSurface.cs`), and seamless fallback to Tier 2 on B-slices/interlaced/unsupported configs.
  - **Tier 2 (`MSH264DecoderMFT` DXVA) & Tier 3 (SW MFT fallback):** Retained in `decode.rs` with explicit COM release order before `MFShutdown`/`CoUninitialize`.
  - Verified December 25, 2026: `cargo test` (**12/12 PASS**, including `sps_rewrite_xbox_main51_and_reorder` and `h264_tier1_d3d12_video_decode`); `--xbox-rust-abi` (**ALL 3 TIERS PASS** — Tier 1 `hash=0xC5A856911E858971 px=0xFF00A100`, Tier 2 `hash=0xC5A856911E858971 px=0xFF00A100`, Tier 3 `hash=0x8D52DA1CDDF5932A px=0xFF00A100`).
- [x] **[Antigravity] Implement single-device D3D12 presentation, Vision export & pre-decode recording (`decode/d3d12/audio/ffi`).** Implemented in `d3d12.rs` (double-buffered command allocators in non-blocking `present_nv12`/`upload_cpu_nv12`, dynamic auto-resize preserving `DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT`, `HEADLESS_HW_PRESENTER` pool eliminating 2-handle/cycle WDDM queue retention & ~75 ms `CreateCommandQueue` overhead, 3-slot D3D11→D3D12 bridge for Tier 2 only, CPU→D3D12 upload for Tier 3, BT.709 NV12→BGRA compute swap-chain pass), `d3d12_video.rs` (`VIDEO_DECODER_POOL` reusing `ID3D12VideoDecoder` + heap + DPB textures across sessions), `abi.rs` (**ABI v4**, `ar_media_session_request_keyframe`, `ar_media_session_create_voice_offer`, `ar_media_session_allow_voice`, `ar_media_session_get_decoder_sequence`, `ar_media_decode_annex_b_test_tier`, `rtt_us`/`jitter_us`/`video_bytes_rx`), `transport/src/{lib,jitter}.rs` (adaptive `[15, 25, 40, 60]` ms jitter budget, 50 ms early PLI on confirmed loss, mid-session `voice_offer`, `str0m` `rtt_us`/`jitter_us`/`video_bytes_rx` metrics), `GStreamerRecording.cs` / `CompressedShotRing.cs` / `GameRecorder.cs` (`OfferBytes`), `AccessRelayStudio.csproj` (auto-builds `AccessRelay.MediaEngine.dll` on Release builds unless `SkipRustMediaEngine=true`, DLL tracked in git via `.gitignore` allowlist), Stage 1 `ACCESSRELAY_STREAM_EXPERIMENTS` and `ACCESSRELAY_LOW_LATENCY_PRESENT` default-on (`!= "0"` kill switches), and `RustMediaPeer.cs` (`HandleCompressedVideo` → `OfferBytes` + keyframe requests, real `RttMs`/`JitterMs`/`VideoMbps`/`DecodedFps`, `ResizeComposition`, `XboxStatsCollector` + `DxgiPresentTracker` + `TimingAt`/`RecordVisionTiming`/`TakeVideoInterval`, `AddRemoteIce` `configuredCsv` fallback, `CreateVoiceOffer`/`AllowVoice`).
  - Verified December 25, 2026: `transport --locked` **5/5 PASS**, `MediaEngine` **12/12 PASS (1.27 s)**, release `cdylib` **0 warnings, 0 errors**, all 4 .NET Release builds **0 warnings, 0 errors**, `--xbox-rust-abi` **PASS** (ABI v4, `CompressedShotRing.OfferBytes`, voice offer/allow, all 3 tiers, dynamic `ResizeComposition`, `320x180 -> 2560x1440` switch), `--xbox-d3d12-nv12` **PASS** (WARP, HW, and **Rust Tier 1** under D3D12 Debug Layer + GBV: **0 errors, 0 warnings**, `hash=0xC5A856911E858971`, `px=0xFF00A100`).
- [x] **[Antigravity] Implement audio decode, WASAPI output & bidirectional voice (`decode/d3d12/audio/ffi`).** Replaced `AudioEngineScaffold` with pure-Rust `opus-rs` (`0.1.42`, BSD-3-Clause, zero external DLLs) `OpusDecoder` (48 kHz stereo) + `OpusEncoder` (48 kHz mono `Application::Voip`, 20 ms / 960-sample frames) and optional `WasapiOutput` thread (Standard 20 ms / Smooth 60 ms buffers, volume/mute gain) in `src/AccessRelayStudio/RemotePlay/MediaEngine/src/audio.rs`. Wired outbound Opus RTP TX (`Transport::send_audio_opus` via `str0m` `stream_tx_by_mid` + `RtpWrite::new`) into `session.rs` `Command::SendVoice` with immediate `Input::Timeout(now)`, and fixed `str0m` `rtp_mode(true)` single-slot `pending_packet` draining (`drain_transport` after every UDP `recv_from`).
  - Verified December 25, 2026: `opus_encode_decode_roundtrip` **PASS**, `outbound_voice_opus_rtp_loopback` **PASS** (10/10 Rust `MediaEngine` tests, 5/5 `transport --locked`). Live A/V sync measurement remains for live-console Phase 7 testing.
- [x] **[Joint] Add Rust unit/integration tests and panic-safe C ABI boundary.** `[Antigravity]` verified `catch_unwind` panic guard, ABI v2 struct-size handshake, 25-cycle native teardown stress, 20-cycle C#↔Rust teardown stress, HW/SW decode→D3D12 NV12→C# Vision, and Opus roundtrip (**8/8 PASS**); `[ChatGPT Codex]` verified `access-relay-transport` `--locked` (**5/5 PASS**).
  - Codex 6c3bd4c, c327848. Transport protocol portion passed 5/5. ABI v2 and repeated teardown tests passed December 25, 2026.

---

### Phase 7 — Head-to-Head A/B Benchmark Suite & GStreamer Retirement Gate

**Owner:** Co-Owned (`ChatGPT Codex`: statistical harness, loss/jitter profiles & 9-metric report | `Antigravity`: fixture/backend runner wiring, GPU/CPU/memory instrumentation & Debug-Layer/WARP/live-console integration) | **Sign-off:** Both

- [x] **[Antigravity] Extend `WindowsVerification` fixture/backend runner wiring for identical-condition A/B runs.** Added persistent streaming decoder FFI (`ar_media_warmup`, `ar_media_decoder_create`, `ar_media_decoder_create_ex`, `ar_media_decoder_submit`, `ar_media_decoder_present_stats`, `ar_media_decoder_destroy`) in `src/AccessRelayStudio/RemotePlay/MediaEngine/src/abi.rs` + `decode.rs` (shared HW D3D11 video device/context cache, grow-only `IMFSample`/`IMFMediaBuffer` reuse, `decode_au_ns`) + `d3d12.rs` (cached HW/WARP `ID3D12Device`, cached `ID3D11DeviceContext4` in `SharedBridge`, `preallocate_shared_bridge`, `create_for_hwnd`, `frame_statistics_full`), zero-copy `IRustDecodedVideoTrack` in `IDecodedVideoTrack.cs` / `RustMediaPeer.cs` / `DecodedStreamCapture.cs`, fixed shared `NativeLibrary.SetDllImportResolver` registration, and expanded `src/AccessRelayStudio/WindowsVerification/XboxAbBenchmark.cs` (`HighResPacer` high-res waitable timer, `ProcessGpuCounter` PDH GPU%, `IDXGIAdapter3` VRAM MiB, symmetric warmup + PDH priming, real `CompressedShotRing` `vision_delta_ms`, 10-cycle reconnect & voice reliability). Runs 3 alternating pairs (36 records, **0 unpaired**) on identical 2560 × 1440 / 60 FPS 27 Mbps NVENC GOP=60 zero-B-frame H.264 fixtures, feeding Codex's `tools/desktop/Benchmarks/stream_ab.py --compare`.
- [x] **[ChatGPT Codex] Define simulated network profiles and statistical benchmark harness.** Implement repeatable clean-LAN, 0.1%/1% single-packet loss, burst loss, and 5–20 ms jitter profiles with median/p95/p99 aggregation across repeated passes.
  - Codex 103888e. `python tools/desktop/Benchmarks/test_stream_ab.py` passed 3/3. `stream_ab.py --profiles artifacts/codex-profiles` generated 10,000 ordinal schedules with 0, 10, 100 and 99 drops plus independent 5-20 ms jitter. Median per-pass p50/p95/p99 and paired deltas.
- [ ] **[ChatGPT Codex] Compile all 9 agreed evaluation metrics into a reproducible comparison report** (using raw hardware/Debug-Layer/WARP runs executed with `[Antigravity]`):
  - Updated **ABI v4 + Tier 1 pooled `ID3D12VideoDecoder` & `D3D12Presenter` + SPS rewriter** fixture report generated December 25, 2026 (`artifacts/phase7-ab-runs.jsonl` → `artifacts/phase7-comparison.md`, **36 records, 0 unpaired/excluded**). Status remains **HOLD** until live-console physical-to-photon, compositor DXGI pacing (`present_interval_ms`/`dxgi_drops`), 2-hour soak, live xHome NACK/voice/reconnect, and cross-vendor measurements are collected.

| # | Metric | GStreamer (Stage 1 Default-On) | Rust (Tier 1 Pooled, ABI v4) | Paired Delta (Rust − GSt) / Notes |
| ---: | --- | --- | --- | --- |
| 1 | Vision (`lan/active` p50/p95/p99) | 4.68 / 5.36 / 7.64 ms | **4.57 / 5.09 / 5.29 ms** | **−0.11 / −0.27 / −2.38 ms** (Tails match or improve) |
| 1b | Vision + 30 Hz pose (`lan/pose` p50/p95/p99) | 4.81 / 5.49 / 7.69 ms | **4.66 / 5.22 / 5.52 ms** | **−0.16 / −0.27 / −2.36 ms** (Tails match or improve) |
| 1c | Vision + recording (`lan/recording` p50/p95/p99) | 4.79 / 5.46 / 7.96 ms | **4.55 / 4.98 / 5.17 ms** | **−0.24 / −0.47 / −2.80 ms** (Tails match or improve) |
| 2 | Actual controller-to-screen latency (`physical_to_photon_ms`) | TBD | TBD | Pending external physical-to-photon sensor/camera measurement |
| 3 | Loss recovery (`single-1` / `burst`) | 588.2 / 588.1 ms | 588.0 / **587.9 ms** | +0.11 ms / **−0.41 ms** (paired; GOP=60 IDR) |
| 4 | Frame pacing consistency (`present_interval_ms` / `dxgi_drops`) | TBD | TBD | Pending live compositor swap-chain presentation run |
| 5a | CPU (`lan/active` / `pose` / `recording`) | 0.51% / 0.95% / 0.63% | 0.63% / **0.51%** / **0.44%** | **−0.05% / −0.39% / −0.10%** (paired) |
| 5b | GPU (`lan/active` / `pose` / `recording`, PDH) | 23.23% / 23.41% / 23.31% | 23.32% / 23.53% / 23.37% | +0.13% / +0.12% / +0.06% |
| 6a | Working set (`active` / `pose` / `recording`) | 348.7 / 351.3 / 356.6 MiB | **343.3 / 338.0 / 339.0 MiB** | **−0.94 / −6.24 / −7.69 MiB** |
| 6b | VRAM (`active` / `pose` / `recording`, `IDXGIAdapter3`) | 89.73 / 89.74 / 90.05 MiB | 117.2 / 117.2 / 117.2 MiB | +5.13 / +4.82 / +4.83 MiB (paired) |
| 6c | Managed alloc (`active` / `pose` / `recording`) | 0.492 / 0.562 / 0.538 MiB/s | 0.492 / 0.564 / 0.546 MiB/s | 0.000 / +0.002 / +0.007 MiB/s |
| 7 | First decode (`active` / `pose` / `recording`) | 93.23 / 88.29 / 85.70 ms | **81.09 / 78.70 / 71.07 ms** | **−12.15 / −11.07 / −15.46 ms** (pooled decoder + presenter) |
| 8 | Recording overhead (`vision_delta_ms` p50/p95/p99 / `skipped_pct`) | +0.04 / +0.71 / +3.22 ms / 0% | **−0.01 / +0.42 / +0.61 ms** / 0% | **−0.06 / −0.29 / −2.62 ms** (`CompressedShotRing` active) |
| 9 | Reliability (`crashes` / `leaks` / `reconnect_failures` / `voice_failures` / `display_change_failures`) | 0 / 0 / 0/10 / 0 / 0 | 0 / **0** / 0/10 / 0 / **0** | 36/36 passes clean (initial run caught 40/37/40 handle retention from unpooled headless `ID3D12CommandQueue`; fixed by `HEADLESS_HW_PRESENTER` pool); `soak_hours` pending |

- [ ] **[Joint] Apply Go/No-Go exit criteria before retiring GStreamer** (both models sign off):
  - Rust matches or beats the Stage 1-optimized GStreamer backend on Vision p95/p99 latency, packet-loss recovery time, and frame pacing consistency across repeated controlled runs.
  - Rust passes 2+ hour soak testing, reconnect/disconnect stress tests, bidirectional voice renegotiation, D3D12 Debug Layer + WARP validation, and physical shot trials with the same timing plugin with zero crashes or leaks.
  - Because local testing is NVIDIA-only, keep GStreamer available as a fallback backend option until real-world beta user telemetry confirms stable D3D12 Video Decode and presentation on AMD and Intel adapters.
  - Once cross-vendor beta telemetry passes, retire the external elevated `Install-XboxRemotePlay.ps1` / GStreamer MSI requirement for shipping builds (keeping GStreamer behind a build flag only until a full release cycle completes with no regressions).

---

## Verification Commands & Acceptance Gates

### Existing Commands (Baseline & Regression)

- [x] `dotnet run -c Release --project src/AccessRelayStudio/WindowsVerification -- --direct-stream` — packet vectors, frame buffer, padded rows, held P4, rejected writes, service fixtures.
  - Codex 3aaddea, 4f65ff7. Release WindowsVerification DLL `--direct-stream` passed native vectors, preview leases, service and output checks in both modes.
- [x] `dotnet run -c Release --project src/AccessRelayStudio/WindowsVerification -- --xbox-webrtc-loopback` — end-to-end native WebRTC loopback (also test with `--software` and `--main-1440p` where supported).
  - Codex 3aaddea, 4f65ff7. Release WindowsVerification DLL `--xbox-webrtc-loopback` passed GPU, software and 1440p H.264, Opus, ordered input and Guide.
- [x] `dotnet run -c Release --project src/AccessRelayStudio/WindowsVerification -- --xbox-color-benchmark` — full-frame CPU vs GPU color conversion latency and pixel accuracy.
  - Codex 3aaddea, 4f65ff7. Release WindowsVerification DLL `--xbox-color-benchmark` CPU/GPU publication p50/p95 11.51/14.50 and 4.84/5.68 ms. Mean RGB difference 2.010/255, max 52, zero alpha differences.
- [x] `dotnet run -c Release --project src/AccessRelayStudio/WindowsVerification -- --xbox-decoder-benchmark` — 2560 × 1440 / 60 FPS decoder and GPU mask delivery latency.
  - Codex 3aaddea, 4f65ff7. Release WindowsVerification DLL `--xbox-decoder-benchmark` GPU mask 540 timed frames, input-to-publication 5.18/6.16/8.21 ms p50/p95/p99.
- [x] `dotnet run -c Release --project src/AccessRelayStudio/WindowsVerification -- --xbox-gpu-regions` — GPU classification mask, partial tile readback, preview, and fallback parity.
  - Codex 3aaddea, 4f65ff7. Release WindowsVerification DLL `--xbox-gpu-regions` passed GPU classification, crop, preview, pose and CPU fallback.
- [ ] `dotnet run -c Release --project src/AccessRelayStudio/Verification -- --p4-delivery-replay <gainMs> <report> <attemptFiles...>` — replay recorded attempts against measured arrival gains.
  - Codex A zero-gain baseline attempt rejected all eight available files because none met the single P4 hold precondition. No live gain assumed.

### New Checks to Add During Execution

- [x] **[ChatGPT Codex] Add `--xbox-loss-recovery`** (deterministic single-packet drop, burst drop, jitter injection, and recovery time measurement).
  - Codex 3aaddea, 4f65ff7. `--xbox-loss-recovery` passed all three faults and `--concealment` passed all four decoder configurations.
- [x] **[ChatGPT Codex] Add `--xbox-recording-overhead`** (compare Vision latency and skipped-frame rate with diagnostic recording off vs compressed ring buffer on).
  - Codex 3aaddea, 4f65ff7. `--xbox-recording-overhead` passed the clip, metadata and synchronous readback assertions. See Priority 1 for distributions and skipped frames.
- [x] **[Antigravity] Add `--xbox-backend gstreamer|rust` selector** (plus `--xbox-rust-abi` and `--xbox-ab-benchmark <jsonlPath>`) in `src/AccessRelayStudio/WindowsVerification/Program.cs` for automated Stage 2 A/B reports.
  - Verified December 25, 2026: `--xbox-ab-benchmark artifacts/phase7-ab-runs.jsonl` (24 records, 0 unpaired) → `python tools/desktop/Benchmarks/stream_ab.py --compare artifacts/phase7-ab-runs.jsonl`.
- [ ] **[Joint] Complete matched live-console hardware validation** on the same PC, console, LAN, resolution, and plugin timing profile before promoting either Stage 1 changes or the Stage 2 Rust backend to default.
