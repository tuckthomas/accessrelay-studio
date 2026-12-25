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

- [ ] **Audit all synchronous `frame.Pixels.Span` reads on the Vision thread.** Confirm every caller in `src/AccessRelayStudio/Vision/ShotClipRecording.cs`, `src/AccessRelayStudio/Vision/VisionSession.cs` (`buildPreview` ~lines 586–597), and any diagnostic recorders that trigger `D3D11ClassifiedSurface.ReadPixels()` / `Flush()`.
- [ ] **Replace synchronous pixel copying in `ShotClipRecording` with a pre-decode H.264 rolling ring buffer.** Reuse the `IStreamRecorder` / pre-decode AU tap pattern from `src/AccessRelayStudio/Vision/GameRecorder.cs` and `src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs` (`beforedecode`) so compressed H.264 access units are retained in a bounded ring buffer covering pre-roll + shot tail without touching the Vision thread or GPU staging textures.
- [ ] **Synchronize shot metadata by PTS / QPC timestamps.** Match trigger presses, `VisionActionReceipt`, frame timing entries, and feedback OCR events against the compressed ring buffer using presentation timestamps and local QPC ticks; slice finished clips asynchronously on the background disk worker.
- [ ] **Keep GPU-resident encoding as an optional fallback only.** Where frame-exact independent clip encoding is required (e.g., non-direct window capture or overlaid annotation), encode from GPU-resident textures on a dedicated worker rather than stalling the Vision thread with a 14.7 MB GPU→CPU staging readback + CPU `CopyTo`.
- [ ] **Remove synchronous full-frame `frame.Pixels.Span.CopyTo` from live preview.** In `src/AccessRelayStudio/Vision/VisionSession.cs` (`buildPreview`), offload preview materialization from the live Vision thread (throttle to an asynchronous background copy or shared GPU thumbnail/texture) so preview refreshes cannot stall Auto-Green every 200 ms.
- [ ] **Verify diagnostic recording overhead is eliminated.** Run a controlled A/B session (diagnostic recording OFF vs ON) at 2560 × 1440 / 60 FPS and confirm median/p95 Vision processing time and skipped-frame rate are unchanged while recording, with zero >16.67 ms synchronous copies on the Vision thread.

#### Priority 6 — Improve frame-gap detection and stream health

**Owner:** ChatGPT Codex | **Reviewer:** Antigravity

- [ ] **Extend `DirectStreamMetrics` and `XboxTransportStats`.** In `src/AccessRelayStudio/Core/DirectStreamMetrics.cs` and `src/AccessRelayStudio/RemotePlay/XboxTransportStats.cs`, expose per-second `MaxDecodeGapMs`, recent lost/late/repaired packet counts, and keyframe-recovery request counts alongside the existing 10-second `VideoInterval`.
- [ ] **Gate `StreamTelemetryWindow.Assess` on recent frame gaps.** Update `src/AccessRelayStudio/Core/StreamTelemetry.cs` so a 100+ ms decode gap (or unrecovered packet loss / keyframe recovery event inside the recent window) immediately marks the assessment `unstable` or `degraded` with `CanAdapt = false`, rather than reporting `"stable"` on the frame immediately following a freeze.
- [ ] **Distinguish network loss vs. encoder/console stalls in diagnostics.** Record whether each >50 ms gap coincided with missing/late RTP packets or `0 packets` lost (as observed in the 136.75 ms stall in `XboxRemotePlay.log` at `14:45:51`).
- [ ] **Add unit tests for gap-triggered stream health transitions.** Extend `src/AccessRelayStudio/WindowsVerification/XboxStreamReadingChecks.cs` (and portable core checks) to verify a single >100 ms gap pauses adaptation immediately and recovers cleanly once fresh stable samples arrive.

---

### Phase 2 — Packet-Loss Recovery & Adaptive Buffering (Priority 2)

**Owner:** ChatGPT Codex | **Reviewer:** Antigravity

- [ ] **Diagnose why `0 resent in time` occurs across entire LAN sessions.** Inspect the negotiated SDP answer from Xbox xHome (`rtcp-fb` attributes for `nack`, `nack pli`, `ccm fir`, and any `video/rtx` payload/SSRC mapping) in `src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs` and `XboxRemoteConnection.cs`. Determine whether Xbox honors RTP NACK/RTX retransmission or if RTCP NACK is unnegotiated/dropped.
- [ ] **Expose detailed `rtpjitterbuffer` recovery statistics.** Read `rtx-count`, `rtx-success-count`, `rtx-rtt`, `num-lost`, and `num-late` (in addition to `packets-discarded` / `packets-repaired`) in `src/AccessRelayStudio/RemotePlay/XboxTransportStats.cs` and log them in the 10-second `Stream sample` line.
- [ ] **Tune Xbox control-channel keyframe fallback threshold.** In `GStreamerPeer.RecoverVideo` (`src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs` ~lines 449–460), test triggering `videoKeyframeRequested` earlier after confirmed unrecovered packet loss rather than waiting 200 ms (which missed all eight 104–140 ms freezes), while preserving rate limits to prevent keyframe storms.
- [ ] **Evaluate display error concealment vs. Vision corruption gating.** Test decoder/depayloader strategies (`rtph264depay` `wait-for-keyframe`, decoder `discard-corrupted-frames`) so damaged frames remain strictly withheld from Vision while measuring whether display recovery improves without introducing visible corruption.
- [ ] **Benchmark `StreamBuffer` settings and prototype adaptive jitter buffering.** Compare 15, 25, 40, and 60 ms settings (`XboxVideoPreferences.StreamBuffer`) only after verifying whether NACK retransmissions actually repair lost packets. Prototype adaptive buffering driven by observed jitter, loss rate, and RTT (keeping LAN baseline low and expanding transiently under loss/Wi-Fi jitter).
- [ ] **Add repeatable packet-loss and burst-loss tests to `WindowsVerification`.** Extend `--xbox-webrtc-loopback` (`src/AccessRelayStudio/WindowsVerification/GStreamerLoopbackChecks.cs`) with deterministic single-packet drop, burst drop, and delay/jitter injection to measure recovery time and frame integrity repeatably.

---

### Phase 3 — Direct D3D12 NV12 Vision Pipeline & Native Interop Hardening (Priorities 3, 7, 8, 9)

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

#### Priority 7 — Remove repeated COM delegate lookups

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [ ] **Replace `Method<T>` delegate marshaling in `D3D11ComputeNative.cs`.** Convert `src/AccessRelayStudio/Vision/D3D11ComputeNative.cs` (~lines 8–9) from per-call `Marshal.GetDelegateForFunctionPointer<T>` (~1,000+ lookups/sec at 60 FPS) to C# unmanaged function pointers (`delegate* unmanaged[Stdcall]<...>`) or cached vtable delegates.
- [ ] **Apply the same cleanup to remaining hot-path COM calls.** Update `src/AccessRelayStudio/RemotePlay/XboxPresentationStats.cs` (`GetFrameStatistics`, `GetLastPresentCount`) and `src/AccessRelayStudio/Desktop/DesktopXboxPlayer.Composition.cs` (`ConnectPanel`).
- [ ] **Verify zero functional regression and lower CPU overhead.** Run `--xbox-gpu-regions` and `--xbox-decoder-benchmark` to verify matching pixels and reduced CPU dispatch overhead.

#### Priority 3 — Direct D3D12 NV12 classification & async GPU readback

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [ ] **Design a unified D3D12 Compute classifier operating directly on decoded NV12 (Y + UV) planes.** Perform BT.709 YUV→RGB math inside the HLSL compute shader, eliminating the full-frame 1440p `d3d12convert` NV12→BGRA pass, the `d3d12download` → `D3D11Memory` cross-API hop (`src/AccessRelayStudio/RemotePlay/XboxObservationConversion.cs`), and the redundant `CopyResource` in `src/AccessRelayStudio/Vision/D3D11ClassifiedSurface.cs`.
- [ ] **Port band analysis and pose thumbnails to the D3D12 NV12 surface.** Update `src/AccessRelayStudio/Vision/D3D11BandAnalysis.cs` and `src/AccessRelayStudio/Vision/D3D11PoseThumbnail.cs` so meter detection, band scoring, pose crops, and thumbnails share the same D3D12 device and decoded texture.
- [ ] **Implement on-demand NV12→BGRA conversion for requested 64 × 64 detail tiles only.** Convert and copy only the coalesced tile regions requested by the predictor instead of converting all 3.69M pixels every frame.
- [ ] **Replace synchronous staging `Map` stalls with double-buffered async readback + `ID3D12Fence`.** Keep a small ring of readback heaps signaled by `ID3D12Fence` so normal frame submission avoids blocking the CPU while holding a device lock.
- [ ] **Validate D3D12 NV12 compute without local AMD/Intel GPUs.** Verify all compute shaders, resource barriers, and async `ID3D12Fence` readbacks under the **D3D12 Debug Layer (`ID3D12Debug`) + GPU-Based Validation** (zero errors/warnings) locally on NVIDIA, and run `WindowsVerification --xbox-gpu-regions` on **WARP** (Microsoft Basic Render Driver software D3D12 adapter) for vendor-neutral parity.
- [ ] **Gate D3D12 NV12 compute behind a strict runtime self-test with automatic silent fallback.** Verify mask and sampled BGRA tile parity against the CPU reference on the user's adapter during startup probe, silently falling back to `D3D11ClassifiedSurface` or CPU BGRA on any probe or runtime failure.
- [ ] **Retain tiered compatibility fallbacks safely.** Keep `D3D11ClassifiedSurface` temporarily as a migration fallback until real-world beta feedback across non-NVIDIA adapters confirms D3D12 NV12 compute is rock-solid (do not remove it based solely on NVIDIA testing); permanently retain Tier 2 D3D11 decode/display + CPU BGRA fallback (and Tier 3 software decode) for GPUs without D3D12 Video Decode. Note optional future D3D11→D3D12 shared NT handle import if GPU Vision on D3D11-only decoders is ever needed.
- [ ] **Benchmark against the current D3D12→D3D11 baseline.** Measure `input → published mask` median/p95/p99 and detail-tile readback latency on 2560 × 1440 / 60 FPS using `--xbox-decoder-benchmark` (baseline: 4.89 ms median / 6.20 ms p95 GPU mask; target: measurable reduction with no cross-API sync).

#### Priority 8 — Strengthen native interoperability

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [ ] **Migrate `GStreamerNative.cs` P/Invokes to `[LibraryImport]` with explicit `StringMarshalling.Utf8`.** Eliminate ANSI default marshaling bugs and runtime stub overhead across `src/AccessRelayStudio/RemotePlay/GStreamerNative.cs`.
- [ ] **Eliminate or isolate brittle hardcoded C struct offsets.** Audit and replace (or guard with startup ABI assertions / a tiny C shim):
  - `DeviceOffset` in `src/AccessRelayStudio/Vision/D3D11ClassifiedSurface.cs` (`GstD3D11Memory.device`)
  - `MessagePrefix` / `TypeOffset` / `SourceOffset` in `src/AccessRelayStudio/RemotePlay/GStreamerNative.cs`
  - `BufferPrefix` / `PtsOffset` in `src/AccessRelayStudio/RemotePlay/XboxTransportStats.cs`
  - `GError` and `GstWebRTCSessionDescription.sdp` pointer reads in `src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs`
- [ ] **Replace non-variadic `[DllImport]` wrappers for C variadic APIs.** Address `g_object_get` and `g_signal_emit_by_name` overloads in `GStreamerNative.cs` with safe typed helpers or a minimal native wrapper so ABI safety does not depend on Windows x64 register coincidences.
- [ ] **Remove process-wide `PATH` mutation.** Replace `Environment.SetEnvironmentVariable("PATH", ...)` in `src/AccessRelayStudio/RemotePlay/GStreamerNative.cs` (~line 27) with `AddDllDirectory` / `SetDefaultDllDirectories` (or safe plugin-scanner scoping) to avoid DLL version collisions (OpenSSL, zlib) with ONNX Runtime or other native libraries.

#### Priority 9 — Improve GPU & authentication resource lifetime management

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [ ] **Guarantee `SwapChainPanel` detach ordering on teardown.** In `src/AccessRelayStudio/RemotePlay/XboxRemoteConnection.cs` and `src/AccessRelayStudio/Desktop/DesktopXboxPlayer.Composition.cs`, detach the `SwapChainPanel` (or hold an explicit COM `AddRef` on the `IDXGISwapChain` owned by `DesktopXboxPlayer`) *before* `peer.Dispose()` transitions `d3d12swapchainsink` to `NULL` and unrefs it.
- [ ] **Synchronize `XboxHomeAccount` token state against concurrent calls.** In `src/AccessRelayStudio/RemotePlay/XboxHomeAccount.cs`, protect `_access`, `_streamToken`, `_region`, `_library`, `SignOut()`, and `TransferTokenAsync()` with `_refresh` (or an immutable token record swapped atomically) so refresh-token rotation cannot race with sign-out or concurrent token consumers.
- [ ] **Make `IXboxInputChannel.TrySend` locking explicit.** In `src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs`, stop relying on callers going through `OutputLease` for thread safety around `_input` and `_disposed`.
- [ ] **Verify repeated open/close/disconnect/sign-out stress cycles.** Confirm zero COM leaks, access violations, or dangling references across repeated player teardown and reconnect cycles.

---

### Phase 4 — Dedicated Workers, Async Telemetry, Startup Speed & UI Hygiene (Priorities 4, 5, 10, 11, 12)

**Owner:** Antigravity (Joint on Priority 5) | **Reviewer:** ChatGPT Codex

#### Priority 4 — Dedicated vision frame acquisition & decoupled workers

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [ ] **Split `XboxRemoteConnection.RunAsync` into focused workers.** Refactor `src/AccessRelayStudio/RemotePlay/XboxRemoteConnection.cs` so each responsibility runs independently:
  - **Vision acquisition worker:** event-driven `appsink` (`new-sample` signal or dedicated pull thread) instead of polling `try_pull_sample(10_000_000)` in the session loop (and idle when `observation` valve is dropped).
  - **Transport & recovery worker:** bus error/EOS handling, connection-state transitions, keyframe recovery, keepalive checks, and voice renegotiation.
  - **Telemetry worker:** 1 Hz `get-stats` promise reads (cannot stall frame acquisition even if a promise hangs up to its timeout).
- [ ] **Reduce lock contention between voice and controller output.** In `src/AccessRelayStudio/RemotePlay/GStreamerPeer.cs` and `GStreamerPeer.Voice.cs`, separate the lock guarding `SendVoice` PCM→Opus buffer pushes from the lock guarding `TrySend` controller SCTP reports.
- [ ] **Verify Vision cadence is unaffected by `get-stats`, logging, voice renegotiation, and keepalive.** Confirm via `BenchmarkTrace` / `XboxRemotePlay.log` that 1 Hz stats reads and voice SDP exchanges introduce zero jitter spikes on Vision delivery.

#### Priority 5 — Asynchronous logging, expanded telemetry & frame pacing

**Owner:** Joint (`Antigravity`: async log writer + DXGI/display pacing | `ChatGPT Codex`: stage-timing metrics, GC/A-V drift analysis & benchmarks) | **Reviewer:** Cross-review

- [ ] **[Antigravity] Replace synchronous `File.AppendAllText` in `XboxRemoteConnection.WriteTrace`.** Route log lines through a bounded asynchronous `Channel<string>` with a background single-writer task (flushing cleanly on session shutdown / crash) so disk I/O never stalls media workers.
- [ ] **[ChatGPT Codex] Expand end-to-end local stage telemetry & GC/A-V drift analysis.** Record and surface:
  - First video RTP packet → complete AU assembly delay
  - Completed AU → decoder output latency
  - Decoder output → DXGI presentation latency (and frame interval p95/p99)
  - Decoder output → Vision decision latency
  - Physical controller input → SCTP submission latency
  - Audio/video PTS drift (`video sync=true` vs `audio sync=false`)
  - GPU wait / fence stall duration
  - .NET GC pause counts and durations during active play
- [ ] **[Antigravity] Prototype and benchmark a low-latency display presentation mode.** Compare current synchronized `d3d12swapchainsink` presentation against a waitable flip-model / minimal-queue low-latency mode for both visual smoothness and perceived responsiveness.

#### Priority 10 — Cache GPU capability probes

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [ ] **Cache `XboxObservationConversion.CanConvert` results.** Key the cached capability result (D3D12 conversion support + texture/compute support) by GPU adapter LUID, driver version, and GStreamer runtime version so reconnecting does not spin up one or two 2560 × 1440 test pipelines on every connect (currently ~160–260 ms in logs).
- [ ] **Invalidate cleanly on adapter change or conversion failure.** Re-probe only if the active adapter changes or the live route fails and falls back.

#### Priority 11 — Reduce overlay allocations & UI polling

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [ ] **Eliminate 30 Hz pose overlay array allocations.** In `src/AccessRelayStudio/Desktop/DesktopXboxPlayer.Detection.cs`, replace `_poseBones.ToArray()` and `_poseJoints.ToArray()` with reusable ping-pong lists or a sequence/generation counter so unchanged ticks allocate zero bytes.
- [ ] **Make `ObserveTitle` event-driven.** Raise title-change notifications from `GStreamerPeer`'s message channel handler (`XboxTitleInfo`) instead of polling `ObserveTitle` on the 1-second UI refresh timer in `DesktopXboxPlayer.Controls.cs`.

#### Priority 12 — Optimize connection negotiation

**Owner:** Antigravity | **Reviewer:** ChatGPT Codex

- [ ] **Replace 50 ms polling in `GStreamerPeer.LocalIceAsync`.** React to `notify::ice-gathering-state` signal (and evaluate early completion once local LAN host candidates are gathered on home-LAN sessions) instead of sleeping in a 50 ms loop.
- [ ] **Use progressive backoff in `XboxHomeService`.** Update `OpenAsync` (~line 112, currently 500 ms) and `ExchangeAsync` (~line 272, currently 400 ms) to poll with 100 ms → 250 ms → 500 ms backoff to trim session-connect latency without increasing steady-state HTTP load.
- [ ] **Verify faster time-to-first-frame.** Compare `Opening Xbox Remote Play` → `Received video` across 5 consecutive LAN connects against the December 25 baseline logs.

---

## Stage 2 — Experimental Pluggable Rust Media Engine (`AccessRelay.MediaEngine`)

### Phase 5 — Shared Media Engine Interface & C ABI Boundary

**Owner:** Antigravity | **Co-Design & Sign-off:** ChatGPT Codex

- [ ] **Extract backend-agnostic media interfaces in `src/AccessRelayStudio/RemotePlay/`.** Define `IXboxMediaPeer` (extending `IDecodedVideoTrack` and `IXboxInputChannel`, covering SDP/ICE, data channels, volume, Guide, swap chain, telemetry, voice, and `IStreamRecorder`) and `IXboxMediaBackendFactory`.
- [ ] **Refactor `XboxRemoteConnection`, `DesktopXboxPlayer`, and `DecodedStreamCapture` to depend only on `IXboxMediaPeer`.** Verify the existing GStreamer implementation (`GStreamerPeer`) passes every Stage 1 check with zero behavioral change.
- [ ] **Add a selectable backend toggle (`gstreamer` | `rust`).** Expose selection in developer/advanced settings, environment/CLI flag, and `WindowsVerification` so both engines can run on the exact same machine, console, and game plugins.
- [ ] **Specify and document the minimal versioned C ABI contract** between C# and `AccessRelay.MediaEngine.dll`:
  - ABI version handshake & structured error reporting
  - Session lifecycle (`create`, `start`, `stop`, `destroy`)
  - SDP offer/answer & ICE candidate exchange
  - Ordered SCTP data channels (`control`, `input`, `message`) with lock-free/zero-allocation controller report send
  - DXGI `IDXGISwapChain` pointer handoff (explicit COM lifetime ownership rules)
  - Shared D3D12 NV12 texture + `ID3D12Fence` Vision frame tap (plus optional CPU fallback callback)
  - Pre-decode H.264 access unit callback for `GameRecorder` / `ShotClipRecording`
  - 48 kHz mono PCM voice input callback & renegotiation hooks
  - Pullable fixed-struct telemetry snapshot (matching `DirectStreamMetrics` / `StreamPathSample`)

---

### Phase 6 — Experimental Rust Media Engine Implementation

**Owner:** Split by module (`ChatGPT Codex`: `transport/rtp/jitter` | `Antigravity`: `decode/d3d12/audio/ffi`) | **Reviewer:** Cross-review

- [ ] **[Antigravity] Scaffold the Rust `cdylib` crate.** Create `src/AccessRelayStudio/RemotePlay/MediaEngine/` matching repository conventions from `src/AccessRelayStudio/Audio/VirtualMicHost/Cargo.toml` (`0BSD` license, `strip = true`, `windows-rs`). Wire an optional MSBuild publish step in `src/AccessRelayStudio/AccessRelayStudio.csproj` that builds/stages `AccessRelay.MediaEngine.dll` without requiring GStreamer.
- [ ] **[ChatGPT Codex] Implement WebRTC transport & low-latency gaming jitter buffer (`transport/rtp/jitter`).** Evaluate and integrate a Rust WebRTC stack (e.g., `str0m` or vetted alternative) supporting:
  - ICE (including Xbox Teredo/configured-endpoint host fallback matching `XboxIceCandidates.cs`), DTLS, SRTP, and ordered SCTP data channels
  - RTCP NACK / PLI / TWCC feedback with explicit packet-loss recovery instrumentation
  - Gaming-tuned low-latency jitter buffer (avoiding unnecessary frame holds on clean LANs)
  - Dedicated zero-GC controller report send path with local backlog rejection and send-duration metrics
- [ ] **[ChatGPT Codex] Implement H.264 RTP depayloader & protocol tests.** Reassemble H.264 access units cleanly with loss/corruption flags and validate SDP/ICE/H.264/SCTP vector parity against `WindowsVerification`.
- [ ] **[Antigravity] Implement tiered hardware/software video decode (`decode/d3d12/audio/ffi`).** Use `windows-rs` bindings (type-checked, zero hand-counted vtable slots) following the 3-tier compatibility policy:
  - **Tier 1 (Primary):** D3D12 Video Decode with explicit low-latency DPB management (no external SPS bit-patching hack required) and direct recovery signaling on missing packets / corrupted slices.
  - **Tier 2 (Fallback):** D3D11 / MFT hardware decode + CPU BGRA Vision fallback (no duplicate D3D11 compute shader stack).
  - **Tier 3 (Universal / User-forced):** Software H.264 decode + CPU BGRA Vision.
- [ ] **[Antigravity] Implement single-device D3D12 presentation, Vision export & pre-decode recording (`decode/d3d12/audio/ffi`).**
  - Present NV12 directly to a DXGI waitable flip-model swap chain attached to WinUI's `SwapChainPanel` (with optional low-latency / tearing mode) and D3D11/HWND fallback for Tier 2 adapters
  - Export decoded NV12 textures + `ID3D12Fence` directly to Studio's D3D12 Vision pipeline (zero cross-API hop, zero full-frame BGRA intermediate), validated under **D3D12 Debug Layer + GPU-Based Validation** on NVIDIA and on **WARP**
  - Emit pre-decode compressed H.264 AUs with QPC/PTS timestamps to the rolling recording ring buffer
- [ ] **[Antigravity] Implement audio decode, WASAPI output & bidirectional voice (`decode/d3d12/audio/ffi`).** Decode Opus with `libopus`, output via low-latency WASAPI (supporting Standard/Smooth buffer modes and mute/volume), and encode 48 kHz mono Voice effects PCM to Opus RTP with measured A/V sync.
- [ ] **[Joint] Add Rust unit/integration tests and panic-safe C ABI boundary.** `[Antigravity]` ensures no Rust panic ever unwinds across `extern "C"` and validates COM/memory ownership under repeated open/close cycles; `[ChatGPT Codex]` owns WebRTC/RTP/jitter-buffer protocol regression tests.

---

### Phase 7 — Head-to-Head A/B Benchmark Suite & GStreamer Retirement Gate

**Owner:** Co-Owned (`ChatGPT Codex`: statistical harness, loss/jitter profiles & 9-metric report | `Antigravity`: fixture/backend runner wiring, GPU/CPU/memory instrumentation & Debug-Layer/WARP/live-console integration) | **Sign-off:** Both

- [ ] **[Antigravity] Extend `WindowsVerification` fixture/backend runner wiring for identical-condition A/B runs.** Drive both `gstreamer` and `rust` backends against the exact same 2560 × 1440 / 60 FPS H.264 test fixtures, GPU/CPU/memory instrumentation hooks, and live Xbox Series console + identical game plugin (Auto-Green / pose tracking) and shot profile.
- [ ] **[ChatGPT Codex] Define simulated network profiles and statistical benchmark harness.** Implement repeatable clean-LAN, 0.1%/1% single-packet loss, burst loss, and 5–20 ms jitter profiles with median/p95/p99 aggregation across repeated passes.
- [ ] **[ChatGPT Codex] Compile all 9 agreed evaluation metrics into a reproducible comparison report** (using raw hardware/Debug-Layer/WARP runs executed with `[Antigravity]`):

| # | Metric | GStreamer (Stage 1 Optimized) | Rust (`AccessRelay.MediaEngine`) | Winner / Notes |
| ---: | --- | --- | --- | --- |
| 1 | Vision frame latency (median / p95 / p99) | TBD | TBD | |
| 2 | Actual controller-to-screen latency | TBD | TBD | |
| 3 | Recovery time following packet loss (single / burst) | TBD | TBD | |
| 4 | Frame pacing consistency (p95 / p99 intervals, DXGI drops) | TBD | TBD | |
| 5 | GPU and CPU utilization (idle, active, recording, pose) | TBD | TBD | |
| 6 | Memory consumption (working set, VRAM, GC allocations) | TBD | TBD | |
| 7 | Connection time (Connect → first decoded frame) | TBD | TBD | |
| 8 | Recording overhead (Vision latency delta, skipped frames) | TBD | TBD | |
| 9 | Long-session reliability (2+ hr soak, reconnects, voice renegotiation, display/DPI/adapter changes) | TBD | TBD | |

- [ ] **[Joint] Apply Go/No-Go exit criteria before retiring GStreamer** (both models sign off):
  - Rust matches or beats the Stage 1-optimized GStreamer backend on Vision p95/p99 latency, packet-loss recovery time, and frame pacing consistency across repeated controlled runs.
  - Rust passes 2+ hour soak testing, reconnect/disconnect stress tests, bidirectional voice renegotiation, D3D12 Debug Layer + WARP validation, and physical Auto-Green shot trials with zero crashes or leaks.
  - Because local testing is NVIDIA-only, keep GStreamer available as a fallback backend option until real-world beta user telemetry confirms stable D3D12 Video Decode and presentation on AMD and Intel adapters.
  - Once cross-vendor beta telemetry passes, retire the external elevated `Install-XboxRemotePlay.ps1` / GStreamer MSI requirement for shipping builds (keeping GStreamer behind a build flag only until a full release cycle completes with no regressions).

---

## Verification Commands & Acceptance Gates

### Existing Commands (Baseline & Regression)

- [ ] `dotnet run -c Release --project src/AccessRelayStudio/WindowsVerification -- --direct-stream` — packet vectors, frame buffer, padded rows, held P4, rejected writes, service fixtures.
- [ ] `dotnet run -c Release --project src/AccessRelayStudio/WindowsVerification -- --xbox-webrtc-loopback` — end-to-end native WebRTC loopback (also test with `--software` and `--main-1440p` where supported).
- [ ] `dotnet run -c Release --project src/AccessRelayStudio/WindowsVerification -- --xbox-color-benchmark` — full-frame CPU vs GPU color conversion latency and pixel accuracy.
- [ ] `dotnet run -c Release --project src/AccessRelayStudio/WindowsVerification -- --xbox-decoder-benchmark` — 2560 × 1440 / 60 FPS decoder and GPU mask delivery latency.
- [ ] `dotnet run -c Release --project src/AccessRelayStudio/WindowsVerification -- --xbox-gpu-regions` — GPU classification mask, partial tile readback, preview, and fallback parity.
- [ ] `dotnet run -c Release --project src/AccessRelayStudio/Verification -- --p4-delivery-replay <gainMs> <report> <attemptFiles...>` — replay recorded attempts against measured arrival gains.

### New Checks to Add During Execution

- [ ] **[ChatGPT Codex] Add `--xbox-loss-recovery`** (deterministic single-packet drop, burst drop, jitter injection, and recovery time measurement).
- [ ] **[ChatGPT Codex] Add `--xbox-recording-overhead`** (compare Vision latency and skipped-frame rate with diagnostic recording off vs compressed ring buffer on).
- [ ] **[Antigravity] Add `--xbox-backend gstreamer|rust` selector** to `--xbox-webrtc-loopback`, `--xbox-decoder-benchmark`, and `--xbox-loss-recovery` for automated Stage 2 A/B reports.
- [ ] **[Joint] Complete matched live-console hardware validation** on the same PC, console, LAN, resolution, and shot profile before promoting either Stage 1 changes or the Stage 2 Rust backend to default.
