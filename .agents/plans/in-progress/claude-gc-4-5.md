# Claude handoff GC-4 and GC-5

Use one Claude session. Complete GC-4 first, then GC-5 in the same project. Report each separately. These are independent of Codex's replay analysis. Extra reasoning should suffice. Use Max for the TraceEvent stack resolution work only if needed.

## Scope

Work on `feature/rust-realtime-engine` in `M:\Elite_Script_Padforge_Instructions\RustEngine\AccessRelayStudio-Source`. Read the repo instructions, `tools/desktop/TraceGc` and `src/AccessRelayStudio/WindowsVerification/VerificationTrace.cs`. Keep all changes inside **one new folder** `tools/desktop/TraceStacks/`. Leave everything uncommitted. Do not edit TraceGc, the Python tools, the checklist or application files. Other sessions are changing this checkout.

Use a separate net10.0 CLI project. Reuse the existing Microsoft.Diagnostics.Tracing.TraceEvent 4.0.0 dependency. Confirm APIs against the installed package. No extra packages, profiler installs, symbol servers, network lookups, attaching to processes, live devices, Studio launches, production settings or existing user traces. Codex will exercise the tool on private verifier traces and integrate it.

## GC-4 · Attribute sampled managed allocations

Build an offline reader for one **completed** WindowsVerification EventPipe trace. Its interface should be `dotnet TraceStacks.dll input.nettrace report.json` plus `--self-test`. Use a new destination, fail on collisions and avoid partial reports. Never modify the input, put any converter scratch files in a private, unique directory on M and clean up only your own temporary files.

- Match the AccessRelay-Verification begin/end events in TraceGc. Require a single ordered window, an exact PID and process creation FILETIME, a positive frequency and an unambiguous runtime. Keep integer QPC ticks. Reject bad identity, missing/duplicate boundaries and lost events. Do not correlate different processes or silently drop invalid evidence.
- Within that window aggregate GCAllocationTick records by allocating thread, managed type and resolved allocation stack. Count samples, sum AllocationAmount64 using checked arithmetic and report large-object samples and sampled bytes separately. Keep unknown or unavailable types/stacks in explicit buckets. These are sampled byte estimates. Never describe them as exact allocation totals.
- Use TraceEvent's supported EventPipe to TraceLog path or another verified in-package method for stacks. Match raw event totals to the existing TraceGc summary for the same interval. Never associate events by timestamp alone. Preserve missing-stack counts. A trace without resolvable stacks must report incomplete stack coverage.
- Bound the output. Include process/time identity, totals, coverage, deterministic top sites and a counted remainder. Conserve totals including unknowns. Use short safe module and method names. Exclude filenames with paths, command lines, environment values, raw event payloads, pointers, user data and raw samples. Keep stack depth bounded.

## GC-5 · Attribute sampled thread activity

Extend that same reader and report for `Microsoft-DotNETCore-SampleProfiler` events.

- Honor the identical process and coverage boundaries. Report per-thread sample counts and a bounded set of hot call paths with explicit unknown, truncated and remainder counts. Sort ties deterministically. Keep managed, external and unresolved frames distinguishable when the trace supports it.
- Separate allocation and profiler populations. An absent profiler, missing rundown/symbols or an unresolved sample cannot imply zero CPU. Report missing, partial and usable coverage distinctly. Do not convert sample counts to elapsed CPU or infer stalls. Keep any blocked or non-running samples separate if distinguishable from the event metadata.
- Document the schema, supported providers, coverage limitations, invocation and observed build/test results in a short README in the new folder. Keep it clear which claims require a genuine verifier trace. Leave decisions about performance thresholds to Codex.

## Verification and handoff

Use deterministic synthetic self-tests for boundaries, duplicate clocks, wrong process/runtime, loss, out-of-window events, unknown stacks, deep stacks, reuse of the same tick by two threads, absent profiler data, large allocations, checked overflow, top-N ties, totals, redaction and refused overwrite. If practical add a tiny local synthetic trace from a disposable program in your private scratch folder. Never collect from an existing process or request access to a recording. Do not claim end-to-end success from synthetic tests alone.

PowerShell from the paired Studio checkout, keeping temporary files on M and build output outside the source tree:

```powershell
$cache = 'M:\Elite_Script_Padforge_Instructions\RustEngine\.build-cache'
$out = Join-Path $cache 'claude-stacks'
$env:TEMP = $env:TMP = $env:TMPDIR = Join-Path $out 'tmp'
[void][IO.Directory]::CreateDirectory($env:TEMP)
$env:DOTNET_CLI_HOME = Join-Path $cache 'dotnet'
$env:NUGET_PACKAGES = Join-Path $cache 'nuget'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $cache 'nuget-http'
$env:NUGET_SCRATCH = $env:TEMP
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_PROCESSOR_COUNT = '2'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
dotnet build tools/desktop/TraceStacks/TraceStacks.csproj --artifacts-path $out -c Release -m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false -p:RestoreSources="$cache\nuget"
if ($LASTEXITCODE -eq 0) { dotnet "$out\bin\TraceStacks\release\TraceStacks.dll" --self-test }
```

Return changed paths, commands, exact pass/fail counts, the input provider settings needed for stack resolution and any unresolved assumptions. Do not start app builds, other suites or long captures. Stop after GC-5.
