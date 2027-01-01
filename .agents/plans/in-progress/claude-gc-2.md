# Claude handoff GC-2

## Goal and budget

Use **Extra reasoning** for one focused pass. Turn already exported, normalized .NET GC suspension markers into the private trace document consumed by the existing Studio report. Stop after this assignment. Codex owns compilation, the rest of the migration and measurement.

Use `M:\Elite_Script_Padforge_Instructions\RustEngine\AccessRelayStudio-Source` on `feature/rust-realtime-engine`. Other agents are working in this checkout. Preserve their edits. Work on M only.

## Files

Read `docs/development/rust-replay.md` under Offline GC correlation, plus `tools/desktop/Benchmarks/stream_ab.py` and `gc_overlap.py`. Create only these two files in `tools/desktop/Benchmarks`.

- `gc_markers.py`
- `test_gc_markers.py`

Use the Python standard library. Do not edit the report, existing helpers, the plan or application sources. Do not run Cargo, Studio, profilers, packaging, Git mutations or device commands. Use synthetic inputs only. Do not read real recordings, logs or credentials.

## Interface

Implement `normalize(document)` and `python -B gc_markers.py <input.json>`, printing only JSON to stdout on success. Explain the format in a short module docstring. The caller has already converted one process lifetime, CLR instance and QPC clock to the following format. This is a normalized interchange format, not a request for an ETL parser.

```json
{
  "pid": 42, "process_start": 950, "process_start_filetime": 134432895123456789,
  "frequency": 1000, "start": 1000, "end": 1100, "lost_events": 0, "gaps": [],
  "markers": [
    ["pause_start", 1020],
    ["GCRestartEEBegin", 1025],
    ["GCRestartEEEnd", 1029]
  ],
  "intervals": [{"stage": "controller_poll", "start": 1021, "end": 1028}]
}
```

Return a fresh object with top-level identity fields, the original intervals and a nested `trace` with the same identity, coverage bounds, `lost_events`, `gaps` and `pauses`. The example must produce `[[1020, 1025, 1029]]`. Running `stream_ab.correlate_trace` on it should produce low and high overlap of 4 and 7 ms. No events or private metadata should leak into the returned trace. Preserve the optional FILETIME exactly as an integer.

## Acceptance

- Validate integer ticks, nonzero frequency and PID, ordered coverage and half-open gaps. Reject booleans as counts or timestamps. Keep input unmodified. Reject malformed, unknown, ambiguous or out-of-order markers with an actionable error.
- Treat each uninterrupted region separately. Never pair across a loss window or invent a resume. A leading partial suspension or trailing unfinished suspension must produce a conservative gap to the corresponding region boundary, or reject the input explicitly when it cannot be disambiguated. Missing markers must never produce a false observed zero. Retain unlocated loss so the existing report excludes the entire trace.
- Cover a normal triple, delayed restart, adjacent and zero-length timings, a partial trace, a mid-pause loss, count-only loss, malformed ordering and a large FILETIME. Include an end-to-end call to `correlate_trace` with synthetic data.
- From the benchmark directory run only `python -B -m unittest -v test_gc_markers`. Return the changed paths, test count, one sample command and any unresolved assumptions. Leave the files uncommitted for Codex to review. No additional Claude work is assigned.
