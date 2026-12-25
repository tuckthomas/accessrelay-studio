# Native streaming experiments

Keep GStreamer selected unless switching to Rust via `ACCESSRELAY_MEDIA_BACKEND=rust`. Stage 1 streaming improvements (`ACCESSRELAY_STREAM_EXPERIMENTS`), low-latency presentation (`ACCESSRELAY_LOW_LATENCY_PRESENT`), and direct D3D12 NV12 compute (`ACCESSRELAY_D3D12_NV12`) are now **default/standard** (`=0` disables each one for baseline A/B testing). They are process-local and do not change saved preferences. `AccessRelay.MediaEngine.dll` is tracked in git and rebuilt automatically on Release builds unless `SkipRustMediaEngine=true`.

| Variable | Behavior |
| --- | --- |
| ACCESSRELAY_STREAM_EXPERIMENTS | **Default on (`!= "0"`).** Direct Xbox H.264 shot clips, deferred direct preview, early recovery after confirmed loss and additional adaptation gates. Set to `0` for baseline comparisons. |
| ACCESSRELAY_LOW_LATENCY_PRESENT | **Default on (`!= "0"`).** Unsynchronized low-latency swap-chain presentation (`sync=false`, `displayQueue max-size-buffers=1`, DXGI waitable object on Rust). Set to `0` for synchronized presentation comparisons. |
| ACCESSRELAY_EXACT_GPU_CLIPS | Optional override: replace compressed clips with independent encoding for classified D3D11 frames using NVIDIA hardware. Requires `nvd3d11h264enc`. Leave unset for the primary path. |

## Pixel access and clip timing

In direct mode the source tap copies compressed access units before the decoder's local SPS edit. It can coexist with game recording. The ring retains at most 9 seconds, 600 pictures or 64 MiB, whichever fills first. It starts at a keyframe. Periodic keyframe requests while recording may affect bitrate and recovery. The fixture already supplies periodic keyframes, so measure that cost on the console.

The clip keeps all pictures from the preceding keyframe, including pictures the classifier missed. Align by source PTS in nanoseconds and local QPC ticks at capture. Use videoStartTicks as the MP4 origin. The review manifest records unmatched pictures, trigger time, receipt, feedback and local frame timing. A missing decodable lead-in can yield a shortened clip or metadata only. The stream must deliver monotonic picture PTS. Do not infer elapsed time from frame index.

Direct preview transfers one exclusive frame lease to a worker after the last synchronous reader. It skips refreshes while busy and drains before capture teardown. The optional exact encoder copies into at most ten reusable GPU textures and releases them from a native buffer callback. It can consume GPU bandwidth and lose frames. Non-direct and baseline recording, still-image diagnostics, model preprocessing, pose fallback, acquisition, training capture and explicit crops can still read full pixels. These reads can force staging, synchronization and a CPU copy on classified surfaces. Window capture is unchanged.

## Local verification

Run in PowerShell at the repository root with the local GStreamer runtime available.

```powershell
$w = 'src/AccessRelayStudio/WindowsVerification'
dotnet run -c Release --project $w -- --direct-stream
dotnet run -c Release --project $w -- --xbox-recording-overhead
dotnet run -c Release --project $w -- --xbox-recording-overhead --exact-gpu
dotnet run -c Release --project $w -- --xbox-loss-recovery --concealment
dotnet run -c Release --project $w -- --xbox-loss-recovery
$env:ACCESSRELAY_STREAM_EXPERIMENTS = '0'
dotnet run -c Release --project $w -- --xbox-loss-recovery
Remove-Item Env:ACCESSRELAY_STREAM_EXPERIMENTS
cargo test --locked --manifest-path src/AccessRelayStudio/RemotePlay/MediaEngine/transport/Cargo.toml
python tools/desktop/Benchmarks/test_stream_ab.py
python tools/desktop/Benchmarks/stream_ab.py --profiles artifacts/profiles --packets 10000 --seed 20261225
python tools/desktop/Benchmarks/stream_ab.py --schema
python tools/desktop/Benchmarks/stream_ab.py --compare artifacts/runs.jsonl > artifacts/comparison.md
```

The recording test replays identical 1440p60 pictures in four alternating pairs. It times decoder input through GPU mask publication and recording submission after 60 warmup frames per pass. It checks clip completion, matching and optional readback. It excludes actual inference and display. The WebRTC test checks first observed intact output after injecting faults. Repeated bars can include already queued output. The moving-picture concealment test independently compares decoded pixels at matched PTS and reports media time to recovery. It never feeds a permissive decoder to Vision.

### Runner handoff

Use one CSV per network profile on original video RTP packets before retransmission. Apply delays independently, using zero-based ordinals. Feed one JSON object per pass per line with keys backend (gstreamer or rust), fixture, pair, workload, profile and metrics. Use the same fixture identifier for the same bitstream, adapter, driver, machine, console, resolution, game build, plugin, input trace and plugin timing profile. Change it whenever any condition changes. Alternate backend order. Include all five profiles and all four workloads where applicable.

Metrics are arrays of raw values in the units printed by --schema. Use one total per reliability field per pass. Include zero only when measured. Omit unavailable fields. Derive vision_delta_ms from matched recording-on minus off observations. Physical-to-photon needs an external measurement. Preserve raw logs separately. The report excludes mismatches, computes median per-pass percentiles and paired Rust minus GStreamer deltas, and flags any failed reliability pass. No automatic promotion is possible.

## Engine integration proposal for joint review

Keep one owner of str0m per session. Call Transport::offer with bound UDP host endpoints, submit the answer once, then supply the original remote ICE lines and configured endpoints. The host drives receive, transmit and timeout. Drain poll until Timeout after each input and after outbound work. Wake at the earlier of incoming work and the indicated deadline. Route control and message events through the existing Xbox handshake. Only submit authorized binary controller reports. Reject a blocked queue and count it. Measure native allocations separately from managed GC. Forward compressed Annex B pictures before decode and route incoming Opus to the audio owner.

Agree on an ABI version, struct sizes, fixed-width units, error codes and callback lifetimes before binding. Tag events with a session generation. Copy transient network and AU bytes before returning or hand back an explicit lease. Exchange QPC ticks and frequency separately from RTP timestamps. Keep an owned COM reference per exported surface and swap chain, with a fence value per frame and an explicit release. Stop new submissions, drain callbacks, release leases and join workers before destroy. Exercise invalid state and teardown repeatedly. Keep panics inside Rust. The host still owns audio output, outbound voice, renegotiation, decoder selection and the ABI.

For GStreamer, feed StreamStages.Presented only from a matched decoder QPC and actual DXGI presentation QPC. A sink callback is insufficient. Report actual fence waits separately from CPU readback duration. Video minus audio PTS compares latest observed stream timestamps. It cannot establish acoustic sync. GC counts are generation-zero collection deltas and pause duration is the runtime's aggregate pause delta. Neither local stages nor first verified output measures controller-to-screen latency.

## Decision on December 25, 2026

Hold promotion until matched console trials, real retransmission measurements, the second backend, instrumented hardware and WARP runs, soak testing, physical input and cross-vendor validation are available. See the active optimization plan for individual results and commit IDs.
