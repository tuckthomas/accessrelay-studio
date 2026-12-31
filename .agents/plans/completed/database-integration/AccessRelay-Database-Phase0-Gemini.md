# AccessRelay database integration — Gemini Neon Phase 0 handoff

**29 December 2026 · Phase 0F, Task 0.7 complete (Contract revision 3) · Codex 0.2 frozen baseline verified · Status: Review**

The independent sanitized fixture, expected-results oracle, plugin-isolation fixture, Revision 3 key/time edge-case JSONL, evidence-lifecycle fixture, and reproducibility verifier are updated for [Contract revision 3](AccessRelay-Database-Phase0-Contracts.md#what-changed-in-revision-3) and ready for Codex's `0G` (`0.8`) retest. All expected values were computed from first principles per [contract.ts](scripts/database-contract/contract.ts), [dictionary.ts](scripts/database-contract/dictionary.ts), and [HistoryContract.cs](scripts/database-contract/csharp/HistoryContract.cs), without importing `reference.ts` or any Studio/Marketplace query code.

| Task | Status | Evidence | Next owner |
|---|---|---|---|
| **0.7 (Phase 0F)** | Complete (`Review`) | [generate-fixture.mjs](scripts/database-fixture/generate-fixture.mjs), [verify-fixture.mjs](scripts/database-fixture/verify-fixture.mjs), and 10 deterministic files under `scripts/database-fixture/data/` (9 manifest files + `manifest.json`) | Codex (`0G` / `0.8` retest) & Claude Code (checklist update) |
| **0.2 check** | Verified | Independent recomputation from `.verification/database-phase0-20261229/baseline.json` and raw benchmark run JSONs matches [Codex's report](AccessRelay-Database-Phase0-Codex.md) exactly | Claude Code & Codex |

**Scope & guardrails.** No production code, settings, private databases, raw logs, shared checklist checkboxes, contract files, `review-database-phase0.mjs`, or repository checkouts (`AccessRelayStudio-Source` `262b5e7`, `AccessRelayMarketplace-Source` `6017457`) were modified. All fixture IDs, names, timestamps, `rawText` sentinels, and paths are synthetic and sanitized. Every generated file is UTF-8 (no BOM) with LF line endings and verified byte-for-byte deterministic under seed `0x20261229`.

## Expected differences from Revision 2 → Revision 3

All 6 pre-existing data files (`shot-feedback-history.jsonl`, `shot-feedback-import-edges.jsonl`, `stream-timeline-4h.json`, `vision-and-calibration.json`, `recordings-and-clips.json`, `plugin-isolation.json`) are **byte-for-byte unchanged** from Revision 2, so every existing count, key, and expectation remains identical.

| Area | Revision 2 | Revision 3 | Why |
|---|---|---|---|
| Contract revision | `2` | `3` | Bumped per [Contracts rev 3](AccessRelay-Database-Phase0-Contracts.md#what-changed-in-revision-3) |
| Manifest file count | `7` | `9` | Adds [shot-feedback-import-rev3.jsonl](scripts/database-fixture/data/shot-feedback-import-rev3.jsonl) and [evidence-lifecycle.json](scripts/database-fixture/data/evidence-lifecycle.json) |
| Unusable run/receipt keys (attempts & reviews) | Missing only | `34` lines in `shot-feedback-import-rev3.jsonl`: run missing, `""`, `" "`, `\uFEFF`, `\u0085`; receipt missing, `0`, `-1`, `1.5`, `"1"`, `9007199254740992` (as both attempt and review) | Each kept under content-hash ID, `sessionId: null`, splits 0 sessions (`sessionsCreated: 1`), fallback reviews have `attemptId: null` |
| Same-run receipt `0` collision | Untested | Two distinct lines with same run (`r300...002`) and `receiptId: 0` + 1 exact repeat | Two distinct `attempt/import/<sha256>` rows, `0` conflicts, `1` ignored duplicate |
| Float receipt equivalence (`3.0`) | Untested | Attempt with literal `"receiptId":3.0` + review with literal `"receiptId":3.0` | Matches `attempt/<run>/3` as ignored duplicate; review links to `attempt/<run>/3` |
| Malformed saved times | Untested | `"2026-11-01T06:00:00"` (missing offset), `"2026-02-30T12:00:00Z"` (Feb 30), `"2026-11-01T24:00:00Z"` (hour 24) | All 3 reported as malformed and not stored |
| Evidence lifecycle without row | Untested | 4 scenarios in `evidence-lifecycle.json`: pre-row link, post-clear leftover link, valid sibling link, Studio recording after add-on clear | Pre-row and post-clear links return `ready` with `items: []` and open refusal `{ state: 'badRequest', reason: 'evidenceId' }`; valid sibling and Studio recording still open for their owners |

## Expected differences from Revision 1 → Revision 2 (retained)

- Imported sessions moved from `259` (reviews counted in file order) to **`222`** (attempts-only, receipt order within each run; `connectionId: null`, `clockId: null`).
- Q5 refusal reasons updated from `Mars/Olympus`/`cursorMismatch` to **`timeZone`** and **`after`**.
- `Clocks` split into `2` `Clocks` + `3` append-only `ClockAnchors` with exact `±500`/`±501 ms` boundary probes.
- `VisionMetrics` gained `confidenceSamples` (`1,740`, `580`, `0`, `885`; total `3,205`).
- Q4 DST aggregate buckets gained `firstUtc` and `lastUtc`.
- Synthetic `rawText` discard probes added to all `ShotAttempts`/`ShotReviews` (plus line 5 `rawText`-only duplicate in `shot-feedback-import-edges.jsonl`).
- [plugin-isolation.json](scripts/database-fixture/data/plugin-isolation.json) added for two plugins sharing local IDs, `perAddon: true` `CalibrationHistory`, owner-scoped evidence, `detail` omitting `payload`, and `65,536`/`65,537` byte probes.

## Fixture manifest

| File | Kind | Row / record count | Bytes | SHA-256 |
|---|---|---:|---:|---|
| [shot-feedback-history.jsonl](scripts/database-fixture/data/shot-feedback-history.jsonl) | `jsonl` | 5,407 | 7,359,110 | `59d5a5d915c01040c942a923d3ef88820f6001d9586864bc2f28ac89a5f63a31` |
| [shot-feedback-import-edges.jsonl](scripts/database-fixture/data/shot-feedback-import-edges.jsonl) | `jsonl` | 16 | 17,654 | `24ab6fb5274de92dbb527358cf8afe11cfaaa280b31da93ede05d41d3794dd5e` |
| [stream-timeline-4h.json](scripts/database-fixture/data/stream-timeline-4h.json) | `json` | 1,435 | 747,688 | `f2366bf83f7064051d050df99bcea47c88fe7006725059619d51d7e5771c72b0` |
| [vision-and-calibration.json](scripts/database-fixture/data/vision-and-calibration.json) | `json` | 11 | 10,688 | `b76170f61326f300859160d44594dba87f841f7fde64e67027a38235003cafae` |
| [recordings-and-clips.json](scripts/database-fixture/data/recordings-and-clips.json) | `json` | 21 | 12,281 | `0725a7cd53c6e30f6438bc9f1115a4fb22630b2792cc36755e0d60e5ad108b21` |
| [plugin-isolation.json](scripts/database-fixture/data/plugin-isolation.json) | `json` | 6 | 14,125 | `dad90eab530ad5272e70a946816a1a7faff6772dae41a79606d3e53376591a7e` |
| [shot-feedback-import-rev3.jsonl](scripts/database-fixture/data/shot-feedback-import-rev3.jsonl) | `jsonl` | 34 | 46,000 | `c589ebfc99a3d1bcd2d6883b81323ac2b1ea23f19d4960855932534d29a8784e` |
| [evidence-lifecycle.json](scripts/database-fixture/data/evidence-lifecycle.json) | `json` | 4 | 4,334 | `d72694a86ec6c6444cbb59f1a0bf1650a6981bed3220de945c7082968adb2df3` |
| [expected-results.json](scripts/database-fixture/data/expected-results.json) | `json` | 1 | 26,073 | `b4543e1a2c06337a6279b296287456a153479e07d2b204f7f8a087a292c4b199` |

Full manifest metadata and coverage flags are in [manifest.json](scripts/database-fixture/data/manifest.json) (`contractRevision: 3`, `taskId: 0.7`, `seed: 0x20261229`).

## Key expected counts & representative keys

- **Shot history (`shot-feedback-history.jsonl`):** `5,407` lines = `5,367` attempts + `40` reviews (`1` orphan, `1` reviewing old `P1` attempt), **`222` imported sessions** (attempts-only in receipt order per run; `7` in split-test run `a0000000000000000000000000000006`; `oldAttemptReviewSessionId`: `session/a0000000000000000000000000000001/i0`; `orphanReviewSessionId`: `null`; `importedSessionClockId`: `null`; `importedSessionConnectionId`: `null`).
- **Segments:** `4,908` graded, `1,225` green (`0.249593`), `1,433` early, `1,416` late, `2,941` clean (`0.599226`).
- **Query Q1 (last 50 graded for `P1`, `rec`):** `192` total matching (0 in legacy 5,000-row tail), `50` returned (`hasNext: true`), first `attempt/a0000000000000000000000000000004/79`, 50th `attempt/a0000000000000000000000000000004/24`.
- **Query Q2 (tied UTC & `asOf`):** `attempt/a000000000000000000000000000000b/1` (`seq: 362`) then `attempt/a000000000000000000000000000000a/1` (`seq: 361`), both at `2026-08-15T19:30:00.000Z`.
- **Query Q5 refusals:** `[['badRequest', 'message'], ['badRequest', 'nonexistent'], ['badRequest', 'timeZone'], ['badCursor', 'after']]`, plus hidden fields (`folder`, `source`, `target`), cross-plugin `evidenceId`, `superseded` (`group`), `off` (`disabled`), and `unavailable` (`newerStore`).
- **Revision 3 import (`shot-feedback-import-rev3.jsonl`):** `34` lines = `4` valid-key attempts (incl. `attempt/r3000000000000000000000000000001/9007199254740991`) + `1` valid-key review (`3.0` → `attempt/r3000000000000000000000000000001/3`) + `13` fallback-hash attempts + `11` fallback-hash reviews (all `attemptId: null`) + `2` exact duplicates ignored (receipt `0` repeat + `3.0` float repeat) + `0` conflicts + `3` malformed time lines (`missingOffset`, `invalidCalendarDate`, `invalidHour24`); `sessionsCreated: 1`.
- **Evidence lifecycle (`evidence-lifecycle.json`):** `4` scenarios — pre-row link ignored until row saved, post-clear leftover link returns empty list and `badRequest / evidenceId` for both add-on and Studio, valid sibling clip still opens, and Studio recording (`recording/game-20261015-180000-2c3d4e5f`) still opens for `pluginId: null` while refusing add-on.
- **Stream timeline (`conn-1`):** `2` `Clocks`, `3` `ClockAnchors`, `1,440` scheduled intervals (`1,435` persisted + `5` missing), `14,344.2 s` measured, `360` hour-1 intervals (lost from 720-interval rolling window), `1,730,186` packets, `76` lost, `62` late, `50` repaired, `15` display overruns; RTT all p50 `22.37 ms` (`XboxStreamSession` median `22.38 ms`), p95 `30.98 ms`, p99 `31.73 ms`; `4` clock boundary probes (`±500` false, `±501` true); `7` join probes (`3` matched, `3` gap, `1` noConnection).
- **Vision, calibration, recordings, plugin isolation & import edges:** unchanged from Revision 2 (`confidenceSamplesTotal: 3,205`; `7` `CalibrationHistory` rows `perAddon: true`; `9` recordings, `12` files, `238,555,136` physical / `292,558,848` logical bytes; `plugin-isolation.json` with shared local IDs & `65,536`/`65,537` byte probes; `shot-feedback-import-edges.jsonl` 16 lines).

Full counts and keys are in [expected-results.json](scripts/database-fixture/data/expected-results.json).

## Independent check of Codex 0.2 frozen baseline

`verify-fixture.mjs --check-baseline` independently read `.verification/database-phase0-20261229/baseline.json` and all raw benchmark run reports in `.verification/database-phase0-20261229/artifacts/benchmarks/runs/`:

| Metric | Recomputed value | Matches Codex 0.2 |
|---|---:|---|
| Native Home baseline runs | 6 (1 initial + 5 warm) | Yes |
| Warm startup content median | `2,208.74 ms` | Yes |
| Warm shutdown median | `314.21 ms` | Yes |
| Warm launch peak private WS median | `39.72 MiB` | Yes |
| Warm launch peak private commit median | `152.14 MiB` | Yes |
| Dashboard attempts | 3 failed (`ContentMs: null`) | Yes — coverage remains open |
| Gameplay `frameToDecision` | `0` samples, `p50Ms: null` | Yes — empty denominator stays unknown |
| Gameplay Meter geometry inference | raw `0 ms` (`meterGeometry: true`) | Yes — normalize to `null` in `VisionMetrics` |
| Controller handoff totals | `1,031,926` accepted, `0` rejected | Yes |
| RTMO CPU/CUDA replay benchmarks | 4 models, matching hashes, `180` runs each | Yes |

## Verification results & reproduction

```powershell
node --check ./scripts/database-fixture/generate-fixture.mjs
node --check ./scripts/database-fixture/verify-fixture.mjs
node ./scripts/database-fixture/generate-fixture.mjs
node ./scripts/database-fixture/verify-fixture.mjs --check-baseline
dotnet build ./scripts/database-contract/csharp/HistoryContract.csproj -c Release --artifacts-path $env:TEMP/history-contract -p:NuGetAudit=false --nologo
node ./scripts/verify-database-contract.mjs --history ./scripts/database-fixture/data/shot-feedback-history.jsonl --csharp $env:TEMP/history-contract/bin/HistoryContract/release/HistoryContract.dll
node ./scripts/review-database-phase0.mjs $env:TEMP/history-contract/bin/HistoryContract/release/HistoryContract.dll
```

- `verify-fixture.mjs --check-baseline` → **`PASS`** (`contractRevision: 3`, `attempts: 5367`, `reviews: 40`, `sessions: 222`, `p1Graded: 192`, `rev3Lines: 34`, `rev3FallbackAttempts: 13`, `rev3FallbackReviews: 11`, `evidenceLifecycleScenarios: 4`, determinism + sanitization + all Codex 0.2 checks matched).
- `HistoryContract.csproj` → **Build succeeded** (`0 Warning(s)`, `0 Error(s)`).
- `verify-database-contract.mjs --history ./scripts/database-fixture/data/shot-feedback-history.jsonl --csharp ...` → **Exit 0, all 21 checks PASS** (`Contract revision 3`, `5407` IDs, `118` odd lines, all `65,536` one-character runs, and every segment agree).
- `review-database-phase0.mjs` → **`Revision 3 review: 34 passed, 0 failed`** (exit 0).
- Both source repositories (`AccessRelayStudio-Source`, `AccessRelayMarketplace-Source`) remain completely clean (`git status --short` empty).

Ready for **Codex** to record the **0G (`0.8`)** pass and for **Claude Code** to update **0F (`0.7`)** on the checklist.
