# TraceStacks

Reads one finished WindowsVerification `.nettrace` offline. It reports which threads, types and call paths the sampled allocations came from, and where the sample profiler found each thread. `tools/desktop/TraceGc` stays the source for GC pauses.

```powershell
dotnet TraceStacks.dll input.nettrace report.json
dotnet TraceStacks.dll --self-test
```

The exit code is 0 for a written report or a clean self-test, 1 for a rejected trace or a failed test, and 2 for wrong arguments.

The report must be a new file in an existing folder. A scratch folder named `.tracestacks-<id>` is made beside it and removed afterwards, so put the report on M. The input is opened read-only. A trace that is still being written is refused.

## What to record

| Provider | Setting | Needed for |
| --- | --- | --- |
| `AccessRelay-Verification` | `0xffffffffffffffff:5` | The window. Always required. |
| `Microsoft-Windows-DotNETRuntime` | `0x1:5` | Allocation samples (GC keyword, verbose). |
| `Microsoft-DotNETCore-SampleProfiler` | `0x0:5` | Thread samples. |
| Rundown | On | Method names. |

`0x39:5` adds loader, JIT and NGen events to the runtime provider. Rundown with `0x1:5` resolved every stack in the small test traces. Use `0x39:5` if methods can be unloaded before the trace ends.

- Without rundown, `0x39:5` names only the methods compiled during the trace. Stacks become `partial`.
- Without rundown or JIT events, every stack is `unresolved`.
- A profiler-only trace needs rundown, because profiler samples do not name their runtime.
- Record the profiler and the GC pauses in separate traces. The profiler pauses the runtime for each sample. When such a pause overlaps a GC, TraceGc rejects the trace with "Ambiguous CLR restart".

## What is rejected

There is no report when the trace has:

- a missing, repeated or misplaced boundary, or a window without duration
- events from a second process or CLR instance, or no CLR event that names the runtime
- a process creation time more than one second away from the process start tick, or a clock frequency that differs from the trace header
- lost events, or events out of order
- a conversion for stacks that changed any counted event

The order of events in the trace decides what is inside the window, as in TraceGc. Equal ticks are therefore safe. Stacks come from TraceEvent's own conversion to a TraceLog. They are never matched by time.

## Report

Schema `accessrelay-trace-stacks/1`. The top level holds `pid`, `process_start_filetime`, `runtime_instance`, `frequency` and `lost_events` (always 0). `process_start`, `start`, `end` and `clock_read_ticks` are integer ticks with the same meaning as in TraceGc. The two populations are separate and must not be added together.

Both `allocations` and `profiler` have:

| Field | Meaning |
| --- | --- |
| `coverage` | See below. |
| `samples_outside_window` | Samples before or after the window. They are in no other number. |
| `total` | Every sample in the window, including unknown ones. |
| `stacks` | The total split into `resolved`, `partial`, `unresolved` and `missing` stacks. |
| `truncated_stacks` | Samples whose stack was longer than the 32 innermost frames shown. |
| `threads` | Up to 64 threads. |

`allocations` adds `unknown_types`, `types` (up to 50) and `sites` (up to 50, by thread, type and stack). Each count has `samples`, `sampled_bytes`, `large_samples` and `large_sampled_bytes`. Large means the large object heap, as in TraceGc. Lists are sorted by sampled bytes, then samples.

`profiler` adds `managed_paths`, `external_paths` and `unknown_paths` (up to 50 each, over all threads). They are separate because waiting threads are sampled too and would push running code off one shared list. Each count has `samples`, `managed`, `external` and `unknown`. Threads are sorted by managed samples, then all samples.

Every list has a `remainder` with the number of entries left out and their counts. The tool stops if a list and its remainder do not add up to the total. Ties are sorted by thread number, then text.

Coverage is one of:

- `missing`: no samples. The provider may have been off. This does not mean zero allocations or zero CPU.
- `unresolved`: samples exist, but no stack has a named method.
- `partial`: some stacks are incomplete.
- `usable`: every stack is fully named. Stacks can still be truncated.

Frames read `Module!Type.Method` without the signature, innermost first. `<unresolved>` marks a frame without a method name. Names are at most 160 characters, and longer ones end in a short hash. Folders are removed from module names, and any other text with a slash becomes `<redacted>`. Module names can be lower case without rundown.

## Limits

- Allocation counts are samples. `sampled_bytes` is an estimate and never an exact total.
- Sample counts are not time. The tool does not convert them to CPU time or look for stalls.
- `external` means the thread was not running managed code. The event does not show whether it was waiting or running native code. In the test traces, threads in `Sleep` and `Join` were nearly always external.
- EventPipe stacks hold managed frames only. An external path ends at the last managed frame, so native callees are not visible.
- No stack in the test traces had more than 100 frames, including one 150 calls deep. The runtime appears to cut them there, so such a path can lack its outer frames.
- Stacks that differ only beyond the 32 frames shown are counted as one path.
- Windows can reuse a thread number. The trace does not show when that happens.

## Checks so far

Built on 2026-12-31 with 0 warnings and 0 errors. Self-test: 30 passed, 0 failed. These tests use made-up events and open no real trace.

The reader was also run on ten small traces from a throwaway program:

- Five were read. Their counts by thread, type and sample kind matched an independent count of the recorded events. For the trace without the profiler, identity, window and allocation totals also matched TraceGc.
- Five were rejected as intended: lost events, no end, repeated boundary, wrong process and wrong creation time.

Still open until the tool reads a genuine verifier trace:

- whether Studio's stacks resolve, including its add-ons and ReadyToRun code
- whether the verifier can record these providers without losing events
- how long a full-length trace takes to convert, and how much memory and disk space it needs
- any finding about Studio's allocations or busy threads
