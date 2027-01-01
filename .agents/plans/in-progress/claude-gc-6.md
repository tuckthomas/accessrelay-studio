# Claude handoff GC-6 · restrict stack counts to the measured replay

Start this pass **after finishing GC-4 and GC-5**. Extra reasoning is sufficient. Keep the work inside `tools/desktop/TraceStacks/` on `feature/rust-realtime-engine` in `M:\Elite_Script_Padforge_Instructions\RustEngine\AccessRelayStudio-Source`. Follow the [GC-4 and GC-5](claude-gc-4-5.md) build, privacy and working-directory instructions. Codex is handling collection, the Python analyzer, integration and private logs. Do not change those tools or read a real recording. Leave the code uncommitted.

## Why this matters

The outer verification events span program setup, packet indexing, decoder priming, warm-up, steady playback and JSON serialization. Allocation stacks from the first and last parts can dominate the entire trace. We need a separate report for just the interval that produced the CPU, allocation and GC counters.

## Deliverable

Preserve the two-argument CLI, the existing output contract and self-tests. Add an optional command:

```powershell
dotnet TraceStacks.dll input.nettrace new-report.json --decoder-window pass.jsonl
```

Read the first UTF-8 line of the verifier log only. Use a bounded header, for example 64 KiB, with an optional BOM. Do not read, buffer, expose or require individual frame rows. Read the real header definition in `src/AccessRelayStudio/WindowsVerification/RecordedDecoderChecks.cs`. Do not assume that the verifier trace has the same clock boundaries as the header.

1. Require one JSON object with exact integer `pid`, `process_start_filetime`, `frequency`, `startTicks`, `endTicks`, matching the WindowsVerification header names. Reject duplicate keys, floats, booleans, nulls, negative, zero, out-of-range and reversed fields. Unknown unrelated header properties are allowed. Reject `pixelProbe: true`. Require `primed: true` and `pixelProbe: false` in this mode. Reject embedded line breaks that split an object. Do not make the error text echo the input line.
2. Match PID, process creation FILETIME and QPC frequency exactly. Require `verification.start <= startTicks < endTicks <= verification.end`. Reject any mismatch or uncertainty. No clipping. Retain full-file validation for wrong runtime, event loss, invalid clocks and unexpected event order outside the selected window.
3. In both original and converted passes, use the original boundary events first, then select allocations and thread samples in the half-open measurement interval. Include every sample at the lower tick and none at the upper tick. Do not change the default equal-tick boundary behavior. Compare identities, including the runtime instance when exposed by both sources, and the event populations after conversion.
4. In opt-in output only, distinguish the original verifier window from the measurement window. Keep top-level identity, original start/end and outer exclusion counts interpretable. Preserve separate counts for samples before/after the verifier window and those inside the verifier but outside the measurement. Report aggregate verifier counts so they can be compared with TraceGc independently of the selected totals. Top sites, stack coverage and thread tables must describe only selected samples. Reject unsigned overflow or inconsistent totals. An empty interval of samples must retain missing coverage.
5. Add deterministic self-tests for precise ticks above 2^53, matching endpoints, equal-tick samples, pre/post samples, empty selected coverage, PID reuse, invalid or oversized headers, mismatched clocks, stale windows, malformed input, loss outside the subwindow and conservation across exclusions. Test the reader without accessing a real trace or user data. Document invocation and schema in the existing TraceStacks README.

## Handoff

Run only this project's build and self-tests, with the M-only settings in GC-4. Return changed files, test totals, one synthetic example and any limitations. Stop there. Codex will run it against both backend traces, compare full-window totals and inspect whether warm-up or serialization affected the earlier conclusions.
