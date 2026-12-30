# Recording and training catalog

29 December 2026 · Studio source, isolated verification · Contract revision 3

## Ownership and recovery

The existing recording move journal controls transfers. SQLite mirrors recording state and links. It never authorizes a delete. Before removing originals, Studio checks the destination files and durably saves the verified transfer. A restarted cross-volume transfer requires read-back hashes. A completed same-volume rename without hashes requires a committed journal entry and matching file lengths and modification times. Unverified destinations, missing sources, interrupted copies and unavailable drives stay recoverable or explicitly unresolved. Gameplay pauses transfer and index work. An already running file probe may finish.

Studio reads recording and diagnostic manifests, reports and file metadata outside the writer transaction. At idle, a startup or reconnect pass probes up to eight recording folders and four training folders per tick. Directory and manifest fingerprints survive restart. A full refresh bypasses the fingerprint cache. Discovery is capped at 4,096 folders per root. Active recorders trigger reconciliation on start and completion. Deleting a local copy invalidates the local open path. Archives retain their own status. The index never moves training inputs.

A report links a saved attempt by the matching owner and valid run and receipt IDs. A conflicting pair remains unresolved. An exact game folder identifier connects diagnostic clips to game segments. Time proximity alone cannot create that link. Clips work independently of full recordings. Folders and full file paths stay private. Raw frames, videos, reports, input logs and model files stay external.

## Query examples

Settings → Recordings → Find recordings and diagnostics supports game title, ID or UTC date and local, archived, offline, partial or missing state. The host can call `vision.historyRecordings` and `vision.historyCatalogRefresh`. Scoped add-on calls must identify the displayed owner. The host enforces that owner before opening a read transaction.

```js
const first = await desktop.command("vision.historyDataset", { pluginId, selection: "priority", limit: 100 })
if (first.state === "ready" && first.next != null) {
  const next = await desktop.command("vision.historyDataset", {
    pluginId, selection: "priority", limit: 100, offset: first.next, manifest: first.manifest
  })
}
const benchmarks = await desktop.command("vision.historyBenchmarks", { pluginId, provider: "Cpu" })
```

A page holds at most 500 members. The complete owner selection is bounded to 50,000 members. Larger inputs return `datasetLimit`. Pin the first manifest on subsequent pages. A changed source or group returns `manifestChanged`. An offline recording preserves membership and returns `restoreSourceAndRefresh`. Reconnect and refresh before using it. Keep exports private. Predictions, observed outcomes and reviewed manual targets have separate provenance. An unlabeled step marked `needsReview` cannot serve as a supervised target.

Each run, recording, tracked derivative and linked session stays in one connected source group. Assignment uses the first SHA-256 byte of the canonical group, modulo ten, with buckets 0–6 for training, 7–8 for validation and 9 for held-out evaluation. User-provided training splits take precedence. A conflict stops export. Reference-only captures retain their separate designation. Filters run after grouping. Priority selects failures, uncertainty and conditions with fewer than five examples. This queue supports review and is deliberately biased toward unusual examples.

## Independent inventory

Run from the Studio checkout with the actual preference directory, run directory and local fallback video folder. The audit reads manifests and file metadata without opening video streams.

```powershell
python tools/desktop/audit_recordings.py --preferences $preferences --run $run --videos $videoRoot
```

The observed journal remained byte-identical. The 152 jobs included 72 completed destination-only moves, four completed moves with both folders present, 32 waiting with a source only, 43 waiting with neither folder and one waiting with only an unverified destination. There were 109 distinct manifests, 779 diagnostic clip references and 1,622 distinct evidence references.

| Observation | Count |
| --- | ---: |
| Reachable top-level files deduplicated by physical identity | 1,904 |
| Bytes across those files, before allocation rounding | 187,250,425,568 |
| Logical bytes referenced by the move journal | 208,962,760,284 |
| Duplicate manifest IDs or manifest IDs outside the journal | 0 |
| Waiting jobs missing their source | 44 |
| Existing source folders without a manifest | 4 |
| Missing evidence references | 5 |
| Temporary files | 5 |
| Size discrepancies | 1 |
| Unfinished manifests | 6 |
| Inaccessible archive roots at audit time | 0 |

Exception counts overlap. The byte difference cannot establish data loss. No archive move, retry or repair ran on these jobs.

## Verification

Use a disposable directory on each volume and a package built from the same source as the history verifier. The replay command accepts an explicitly chosen existing video and a local tick trace. It never opens a path supplied by the trace. It creates a new manifest or verifies an existing one byte for byte. Run the replay command twice.

```powershell
dotnet $windowsVerifier --recording-moves $scratch $secondDriveScratch
$env:GSTREAMER_1_0_ROOT_MSVC_X86_64 = Join-Path $run "RemotePlay/GStreamer"
dotnet $windowsVerifier --catalog-roundtrip $captureScratch $archiveScratch
dotnet $historyVerifier $package --catalog
dotnet $historyVerifier $package --catalog-replay $owner $trace $movie $newManifest
dotnet $historyVerifier $package --catalog-replay $owner $trace $movie $newManifest
```

The transfer checks exercised interruption before verification, after verification and during original removal, unavailable and reconnected storage, cancellation, open files, low disk space, cross-volume copies and rejection of an incorrect destination. The catalog checks covered independent diagnostic clips, evidence ownership, pagination, immutable membership, stale revisions, overlap, offline recovery, provenance, relabeling and filtering benchmark rows.

The separate round trip generated synthetic recordings and overlapping clips with both hardware and software encoders. After a cross-volume move, the original reader reopened three game segments, both CSV trace types and eight diagnostic reports. Independent OpenCV decoding successfully read a frame from each of the 11 transferred MP4 files. During initial setup, the recording check needed the bundled GStreamer path and the diagnostic trigger timed out under CPU load. Both passed in the combined rerun.

A disposable local import used accessible source directories only. The 70 members comprised 17 clips, 26 full-game segments and 27 training samples. Independent comparison to original source metadata matched all 16 observations, seven reviewed labels including three explicit negatives, and 47 unlabeled members. The 40 source groups produced 43 training, 21 validation, four held-out and two reference members. The shot add-on accounted for 43 members in 27 groups. No ownership was inferred for the other 27. Its manifest was `9767619d1e60c61f1251637c762c280c8fb553d968d17ccb7f8d14d3f848911b`.

A separate movement replay reproduced all 924 predictions, one source group, zero duplicate IDs and zero split leakage. Its manifest was `83414a4616ddf8f885f92c7c4e7f7ea4587d973c93fea68964018e03bb139ef0`. A missing input stopped the rebuild. All 924 steps belong to training and need review. This replay supplies no independent validation cohort.

The existing file-based dataset audit refused the three labeled captures because they still carry enriched capture evidence without a reviewed conversion. Their seven reviewed labels remain visible for provenance. The catalog marks these captures `needsConversion`. The trainer still requires its original overlay exclusion and profile mapping checks. No capture marker or source label changed.

## Model timing

The offline verifier reads installed model files, verifies declared model hashes and writes JSON lines to stdout. It never starts a device or changes model preferences. The SDK indexes Studio's own saved RTMO reports when available. External verifier rows are separate evidence. A missing measurement remains null.

```powershell
$env:DOTNET_PROCESSOR_COUNT = "1"
dotnet $windowsVerifier --catalog-benchmark $run $captureModels
```

The control uses the CPU provider on an AMD64 Family 23 Model 113 processor and ONNX Runtime 1.31.1.0. Each runner receives the same blank 320 × 192 BGRA input, ten warmups and 25 measured calls. The RTMO runners resize and pad to 416 or 640 pixels. The hand runner resizes a full RGB patch to 224 and applies the overlay confidence threshold of 0.25. Text detection runs on normalized input. Recognition runs only for detected text regions. All inputs are synchronous and preloaded. Reported CPU time is process CPU over the 25 calls. Peak working set is cumulative for the process. Each row records exact model hashes, environmental metadata, error rate and dropped-frame count.

| Runner | p50 / p95 / p99 ms | CPU total ms | Peak process bytes |
| --- | ---: | ---: | ---: |
| RTMO-t | 130.94 / 216.03 / 228.17 | 2,718.75 | 134,754,304 |
| RTMO-s | 625.14 / 1,038.05 / 1,053.02 | 10,296.88 | 211,795,968 |
| RTMO-m | 1,251.27 / 2,306.86 / 2,450.32 | 23,281.25 | 285,102,080 |
| RTMO-l | 7,119.88 / 9,448.16 / 9,880.16 | 52,828.12 | 435,884,032 |
| Hand landmarks | 16.84 / 49.69 / 62.28 | 421.88 | 435,884,032 |
| Text detector | 22.23 / 38.46 / 39.39 | 406.25 | 435,884,032 |

Each runner produced zero false alarms in 25 repeated calls. No input was skipped. The process ran at below-normal priority during other work. In particular, RTMO-l wall time was several times its measured CPU cost. These timings are unsuitable for model selection. The blank control measures false alarms on one negative input. It cannot estimate recall, positive accuracy or cost during gameplay. A separate earlier 180-frame, 1280 × 720 replay on the same machine recorded the following isolated pose timings. The two tests have different processor settings and input distributions.

| Model | CPU p50 / p95 ms | CUDA p50 / p95 ms |
| --- | ---: | ---: |
| RTMO-t | 64.51 / 93.76 | 20.75 / 35.88 |
| RTMO-s | 188.80 / 239.04 | 27.77 / 43.04 |
| RTMO-m | 370.48 / 455.65 | 40.78 / 56.81 |
| RTMO-l | 663.16 / 764.46 | 61.37 / 72.83 |

CUDA used a GeForce RTX 2070 with driver 32.0.16.1088. Earlier logs did not include p99 or resource measurements. No global or per-game selection changed. A matched positive, labeled benchmark and gameplay workload measurements remain open.
