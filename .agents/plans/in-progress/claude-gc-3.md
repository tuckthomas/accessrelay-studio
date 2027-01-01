# Claude handoff GC-3

Use **Extra reasoning** for one bounded pass. Keep this to a small Python change and its tests. Stop after reporting the results. Codex is doing the builds, collecting actual traces and reviewing integration.

Work in `M:\Elite_Script_Padforge_Instructions\RustEngine\AccessRelayStudio-Source` on `feature/rust-realtime-engine`. Other sessions share the checkout. Preserve all other edits and keep storage on M.

## Scope

GC-2 is integrated at `7e51740`. Only edit these files in `tools/desktop/Benchmarks`.

- `gc_markers.py`
- `test_gc_markers.py`

Read `stream_ab.py` and `gc_overlap.py` to confirm the consumer contract. Use Python's standard library and synthetic cases only. Leave application code, the report, docs, the plan, Git state and private evidence to Codex. Do not start Studio, Cargo, a profiler or a device. Do not access any captured traces, profiles or recordings.

## Preserve optional controller settings

Forward `controller_engine` and `controller_window` to the top level of the normalized output only when present. Accept exactly `managed` or `rust` and a JSON array of exactly two integer ticks satisfying `0 <= first < last`. Reject explicit null, booleans, invalid types and malformed values with a useful error. Preserve the original values without clamping them to trace coverage. Return an independent copy and keep dropping unrelated top-level fields. Honor these rules even when coverage is excluded.

## Limit an ambiguous restart to one known interval

Keep strict rejection as the default. Add a keyword-only `normalize(document, *, exclude_late_restarts=False)` option and CLI flag `--exclude-late-restarts`. Never infer an end timestamp or reorder the stream.

In the optional mode only, recognize two narrow patterns within one uninterrupted marker region. Let S mean `pause_start`, B mean `GCRestartEEBegin`, and E mean `GCRestartEEEnd`.

- S B S E B E
- S B S B E E

For either pattern exclude the entire span from the first S through the final E using a half-open gap. Emit **no pause** from the ambiguous cluster. Validate chronological order and complete, balanced input on both sides. Resume ordinary pairing only at an unambiguous boundary. Preserve neighboring complete triples. Merge gaps as usual. Reject unrecognized disorder, interleaved third suspensions, missing markers and zero-width ambiguous spans. Never match through loss, even in optional mode. Leave unlocated event loss and silent regions next to gaps as conservative as GC-2. Keep JSON-only stdout and no raw marker echoes in the output.

## Acceptance

For coverage [0, 100] and markers `S 5 B 7 E 9 S 20 B 24 S 25 E 26 B 30 E 32 S 50 B 51 E 55`, default mode must reject. Optional mode must keep `[[5,7,9],[50,51,55]]` and gap `[[20,32]]`. Check with `stream_ab.correlate_trace` that intervals crossing the gap are excluded, intervals touching its outer edges stay eligible, and low and high overlap remain separate. Test both layouts, malformed and partial input, existing losses, settings copy and validation, CLI behavior and unchanged GC-2 behavior.

From the benchmark directory run only `python -B -m unittest -v test_gc_markers test_gc_overlap test_stream_ab`. Report the file paths, test count, a sample command and any caveat. Leave changes uncommitted for Codex. If implementing the opt-in mode would require guessing coverage, finish the controller settings and explain the exact blocker.
