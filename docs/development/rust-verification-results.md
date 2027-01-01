# Experimental verification results

The [working checklist](../../.agents/plans/in-progress/rust-cpu-and-gc-optimization-checklist.md) distinguishes source changes, offline observations and release gates. These measurements cover specific workloads. Production promotion still requires representative Studio runs, hardware, a complete session trace and reproducible improvements.

## Baseline

Both detached, clean checkouts were verified immediately before preparing the baseline. Studio was at `a009dfe49444ee32078e3dcfde00efa9dc413784` and Marketplace at `710950712148b51c784783c645521f8378b3952a`. The same replay harness was linked into a separate verifier output without changing either checkout. The [protocol](rust-replay.md) describes the pairing rules.

- The private input is 68,631 H.264 packets over 1,148.455 s at 2560 × 1440 and nominal 60 Hz. Every packet matched its index, key flag, size and capture clock. Preserve the one reversed source timestamp and the longest acquisition gap of 2.779 s. Keep these separate from decoder loss and managed pauses.
- The ten diagnostic clips supplied 1,519 frame observations. All joined by source timestamp. The original session used a different beta revision from the baseline. It is a fixed input for rerunning both implementations. A configured provider preference does not prove which provider ran.
- The machine used Windows build 26300, Ryzen 7 3800X with 16 logical processors, AMD Ryzen High Performance, RTX 2070 8 GiB, driver 610.88 and a 10 MHz QPC. Stable remained active. Results include contention and cannot establish clean-system CPU savings.
- The candidate measurement copy used Studio `a83b78afe7ab645c7377f255c50a84b402c4c939` with concurrent soundboard edits, Marketplace `8ddef9540115aa2f31f6820ee53cd90665d7e0a6` and media DLL SHA-256 `83c57cb0d47ea7a8463cc9247299688ce73b7f1ec5c53705dc264ac388783026`. A private manifest records the fixture and harness hashes and working-tree status. Do not equate this capture with validation of a clean merge candidate.

## Controller replay

With output disabled, the two schedulers processed 77,684 identical events including 38,114 recorded controller changes. Pads, deadlines, anchors, ownership, change decisions and cumulative counters agreed exactly. Each scheduler released six times, missed four deadlines and canceled four times. A one-tick rounding difference on the down ramp was fixed before this pass. The script fixtures matched on 34 comparisons over 1,206 samples.

Historical fidelity is a separate question. All 1,519 recorded requested outputs matched the most recent accepted handoff. The left stick and trigger checks matched 1,201 of 1,201 and the observed anchor crossings matched 10 of 10. But only 1,098 of 38,114 complete reports matched the historical report. Of 84 submitted predictions, the original run accepted 81 and the controlled replay accepted 69. Change logs lack the original poll schedule, complete script composition and wake timestamps. The replay also fixed the initial settings and disabled randomized variation. Keep live ownership and historical parity gates open.

## Lua timing

The release VM ran 128 warm-up and 4,096 measured synthetic ticks per case, using a logical tick interval of 4 ms. Three runs in the Rust test process excluded the CLR. Values below are medians of the per-run p99 times. The explicit step measures incremental collection only. Automatic collection inside a resume is included in hook and resume time.

| Case | Resumes | Hook and resume µs | Explicit GC step µs |
| --- | ---: | ---: | ---: |
| Persistent state | 4,096 | 5.1 | 7.4 |
| Temporary tables | 4,096 | 40.4 | 8.5 |
| Cooperative wait | 1,024 | 3.9 | 6.2 |

The wait case had 3,072 wait-only ticks. Regression cases covered budgets, restricted globals, memory limits, resume after errors, cancellation at wake, ordered audio cues and shared rehearsal. These data cannot establish interactive latency for private scripts or live add-ons.

## Vision contract

The legacy managed adapter processed 1,200 accepted frames per synthetic case after 120 warmups. Input was 320 × 180 at a simulated 60 Hz. The tracking workload used three calls per frame, the other workloads one. The native column is the median of three separate runs of the V2 entry points on a dedicated thread.

| Workload | Calls/s | Request bytes | Response bytes | Managed bytes | Adapter thread CPU ms | Native thread CPU ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Prediction | 60 | 2,371,483 | 788,111 | 6,042,800 | 203.125 | 62.5 |
| Scene | 60 | 1,400,636 | 319,020 | 4,444,800 | 359.375 | 125 |
| Tracking | 180 | 1,300,053 | 2,657,376 | 13,136,856 | 781.25 | 468.75 |

Adapter CPU includes the native call. Do not add the columns or subtract one run from another to infer marshaling cost. Native allocation counts were 230,600, 199,200 and 631,881 respectively. Request sizes and call counts agreed for all five operations. The prediction response has a variable processing time. Models were simulated. See [the package measurements](https://github.com/tuckthomas/accessrelay-marketplace/blob/feature/rust-realtime-engine/docs/realtime-engine.md#v2-call-costs).

Malformed, missing, oversized and nonfinite inputs, incompatible tables, session identity, order, freshness, deadlines and cancellation were exercised. Six packages loaded, including a single shared pose dependency for five consumers. After warming the cache, all five companion DLLs were individually rejected when missing or corrupted, then accepted after restoration. Recorded prediction comparisons covered 778 frames and 33 matching typed and JSON deadlines. Historical forecast, scene and tracking parity are still open.

## Recording

- Disabling recording avoided the diagnostic pixel and queue work in the isolated checks. Under pressure, 1,025 rejected or expired packets were accounted for without pretending a video existed. Six isolated fault checks covered queue age, image failures, storage limits, overlapping reports and interruption.
- The GStreamer round trip preserved 24 game frames and 259 frames in each of two overlapping clips. There were 518 observations from 340 distinct inputs, one deliberate media loss and no missing metadata rows. An unavailable encoder produced a visible failure.
- Storage reserve and interruption were injected. A physically exhausted volume, abrupt termination during writes and responsiveness through prolonged real storage stalls remain separate cases.

## Model work

Three runs of 24 CPU tensor comparisons had a maximum absolute difference of zero. The following are medians of the per-run p50 times in microseconds on the 1440p input.

| Pose tensor | Managed | Rust scalar | Rust AVX2 |
| --- | ---: | ---: | ---: |
| 416 square | 2,457.45 | 862.80 | 377.70 |
| 416 cropped | 1,587.05 | 670.55 | 297.05 |
| 640 square | 4,896.10 | 2,460.45 | 1,186.00 |
| 640 cropped | 3,867.90 | 1,735.85 | 846.45 |

A test-only D3D11 pose shader used a resident 1440p input, a cached crop plan and full tensor readback. The following wall times include source copy submission, shader dispatch, staging, blocking map and copying to the CPU. Each trial used 12 warm-ups and 100 samples. Three runs matched the scalar reference exactly, with maximum absolute error below 5 × 10⁻¹² against the managed tensor. Capture and model inference were excluded.

| Pose tensor | GPU p50 µs | p95 µs | p99 µs | Sync and host copy p50 µs |
| --- | ---: | ---: | ---: | ---: |
| 416 square | 518.25 | 853.50 | 1,337.30 | 463.75 |
| 416 cropped | 503.85 | 741.60 | 1,355.70 | 449.20 |
| 640 square | 1,087.40 | 1,587.90 | 1,849.80 | 1,006.10 |
| 640 cropped | 982.10 | 1,516.50 | 1,685.60 | 918.25 |

Keep AVX2 selected. The prototype was faster only at 640 square without a crop. Under current load the transfer cost dominated, and a clean idle-machine comparison is still needed. The separate D3D11 and CUDA temporal path kept its four-frame history resident. Across 42 cases the maximum absolute error against the managed reference was 2.39 × 10⁻⁷ or less. With a 160-pixel target and 1440p source, p50 was 4.70 ms full and 4.61 ms cropped. Over 4.1 ms of each was spent at the shader and status synchronization boundary. Readback of the entire history was for validation only.

Fixed postprocessing fixtures checked coordinate mapping, confidence boundaries, ordering, invalid joints, ties, filtering and duplicate suppression. Each row below is the median of three runs of 100 samples. The measurements exclude model execution. OCR recognition accuracy on real labeled images still needs a separate comparison.

| Workload | p50 µs | p95 µs | p99 µs |
| --- | ---: | ---: | ---: |
| YOLO, 8,400 boxes and two classes | 31.0 | 40.8 | 44.0 |
| RTMO, 64 boxes and 17 joints | 10.8 | 10.8 | 12.1 |
| OCR, 36 lines and 80 steps | 246.9 | 322.5 | 378.9 |

## OCR comparison

Three warm CPU trials used the paired text models on the same four rendered text images and one blank. Each trial compared 200 detector resizes and 50 complete OCR runs. Both implementations recognized all 12 labels and all five frames with no extra text. All 844,800 component-mask pixels, 12 boxes, confidences, five detector tensors and the final recognizer tensors of all four text images agreed exactly. The managed OCR code matched the frozen implementation apart from helper visibility.

| Operation | Managed process CPU ms/frame | Rust process CPU ms/frame | Managed wall p50 ms | Rust wall p50 ms |
| --- | ---: | ---: | ---: | ---: |
| Detector resize | 3.438 | 0.547 | 3.292 | 0.505 |
| Full recognition | 211.25 | 185.00 | 88.87 | 73.18 |

Values are medians of three runs under load. Process CPU includes inference worker threads. Full recognition includes connected components and CTC decoding. Real gameplay image accuracy and latency under concurrent inference are unmeasured.

## Media and voice

The independent NV12 comparison evaluated one in ten frames from the first 480 inputs. Before the reference table fix only 2 of 48 Rust samples matched. The other 46 had 9,607,371 color channels off by more than one level. D3D12 reference metadata can be compact while the resource table must retain the physical surface slots. With that correction, all 48 Rust and all 48 GStreamer 416 × 180 samples matched the oracle exactly. All eight common thumbnail hashes agreed. Three slot, wraparound and capacity tests passed. The probe is excluded from timing runs.

On a local encrypted loopback with bridge subscribers, the old network wait sent 104, 104 and 103 of 150 outgoing packets in three trials. The new wait uses a precise timer when a voice packet is queued and the same wake event for network commands and controller reports. Each new run sent 150 of 150 packets, delivered 144,000 samples and matched all 100 tone windows. Mean whole-verifier process CPU time including both peers rose from 1,099 to 1,146 ms. The packet fix is repeatable. A CPU improvement is unproven. Eight effect references also passed across three block sizes.

## GC coverage

The 61 original benchmark tests passed together. The exporter self-test covers mixed GC and non-GC suspensions, restart ambiguity and loss. A real verifier probe produced nine markers for three deliberate blocking collections. The first short traced comparison covered 6,480 stages with 18 suspensions, zero reported lost events and no excluded stages. Its strict and optional late-restart results were identical. These are tool-validation results from before the decoder fix. Keep incomplete coverage unknown and report both restart boundaries.

## Stack attribution

The offline stack reader passed 30 self-tests. Its lifetime, coverage and allocation totals agreed with TraceGc on the deliberate GC probe, short decode comparison and controller replay. No lost events were reported. In controller replay, 447 of 448 allocation samples and 714 of 721 profiler samples had fully resolved stacks. The remaining stacks were partial. Sampling included program setup and report generation. External samples include waiting threads. Do not treat them as time spent running native code.

## Engine subscribers and persistence

Three local Rust-only media loopbacks decoded 142, 138 and 136 frames and received 231, 228 and 224 audio packets. Each sent and verified 30 voice packets and 30 independent outbound caption references. No managed callback was registered. A deliberately retained frame pool forced three drops in each run. A full diagnostic queue dropped 3, 2 and 2 packets and a backed-up caption queue shed or expired 84, 80 and 75 blocks. Fresh video and audio resumed. Conflicting writers were rejected. Voice renegotiation, channel shutdown, reattachment and generation changes were checked. These tests stop at native queue and route boundaries. Physical readers, monitors, device playback and on-disk muxing are separate.

Eight native telemetry tests checked blocked consumers, loss counts, stale ownership, consent and reattachment. The first failed-start test reproduced delivery of a prior capture's event. The new capture boundary retires abandoned events without discarding final events during a normal stop. The updated collector also prevents double counting losses after repeated worker starts.

A linked SQLite fixture reproduced three consent races involving a blocked writer, a pending database open and a stale queued enable request. Revocation now invalidates the previous generation synchronously. Five fresh final runs checked that opt-in remained disabled on reopen, old writes could not restore it, loss was reported and plugin sessions stayed distinct. The fixture used an isolated database with linked production code. Verify the complete published package separately.
