# Colab job contract · Stage 2

**Offline only.** The default `GamePluginContext.Colab` is disconnected. No startup code registers a runner. Stage 3 owns the transport and stage 10 wires the verified service into trusted workspace contexts. See [the feasibility decision](colab-feasibility.md) before enabling any capability.

## Integration points

| Consumer | Surface | Responsibility |
|---|---|---|
| Studio session manager | [IStudioColabService](../../src/AccessRelayStudio/Core/ColabContracts.cs) and [ColabSession](../../src/AccessRelayStudio/Core/ColabSession.cs) | One coordinator per host, one owned runtime and at most one active job. Only the host starts and stops a runtime. |
| Workspace and workload adapters | `GamePluginContext.Colab` implements `IColabJobs` | Get status, submit a versioned job, observe a snapshot or cancel by session and job ID. A rejected submission must not start work. |
| Transfer adapter | `ColabArtifact` | Resolve opaque IDs against host-staged content, check byte count, digest, type, ownership and consent. Keep filenames, raw arguments, credentials, prompts and file contents outside the job envelope. |
| Settings and routing | [ColabPolicy](../../src/AccessRelayStudio/Core/ColabPolicy.cs) | Supply an immutable map of explicitly enabled workloads to reviewed, available recipe IDs. The default map is empty. Never derive a route from the active AI provider. |

## Binding a workspace

For each trusted workspace, Stage 10 calls `context.WithColab(service, ColabWorkload.TextGeneration)` with the workloads granted to that workspace. Pass the returned context to its factory. Create a separate binding for each workspace, even when the grants match. Leave unapproved contexts disconnected. A grant still requires workload opt-in, an approved recipe and consent for the exact manifest.

The workspace receives an `IColabJobs` wrapper. Only a successful submission grants that wrapper access to a job in the current session. Another workspace sees no active job ID and receives `UnknownJob` if it tries to observe or cancel the job. Duplicate submissions do not transfer access. The submitting workspace can still retrieve its terminal snapshot after cleanup, until the host resets the session.

## Implementing a host adapter

1. Reconcile any unconfirmed prior cleanup first. Use an account-scoped local ID, never a token. Supply fresh, verified account readings and the remaining subscriber-approved included allowance to `Connect` and `BeginStart`. Use the selected accelerator and an explicit CU ceiling, time budget and reserve. Only a successful transition to `Starting` permits allocation.
2. Map the new opaque session ID to the owned runtime privately. Call `Started` with a fresh reading after verifying hardware. If setup fails, call `BeginStop`, release only the owned session and pass verified absence to `FinishStop`. Unconfirmed cleanup blocks any further allocation. The session state is in memory. Stage 3 must persist outstanding ownership and the allowance ledger across restarts.
3. Validate the envelope against the [v1 JSON Schema](colab-job-v1.schema.json). Use [the samples](../../src/AccessRelayStudio/Verification/Colab/sample-jobs.json) as templates. Replace all synthetic IDs, recipe IDs and artifact metadata. The JSON examples use camel-case properties and named enums. Omitted fallback means `Stop`. Studio also validates the typed job, unique input IDs and live limits. Require an exact approved manifest for the submitting workspace and session. Never take the policy, approval flag or usage snapshot from the plugin. Stage 4 verifies bytes and enforces transfer limits before executing anything.
4. Pass the exact request and host decisions to `Submit`. Only a new `Running` result admits execution. Honor the job deadline and the earlier absolute session deadline. Check the live rate, balance, allowance, identity and cleanup reserve throughout work. The coordinator rejects readings older than one minute on admission. It does not poll, allocate, interrupt, transport data or perform teardown.
5. Publish monotonic progress with `Report`. Use `Finish` for validated output descriptors in the declared order or an explicit failure. The returned boolean reports whether the callback was accepted. Read the job state to determine success. Account-wide hourly usage and per-job CU estimates are separate. Failed and cancelled jobs reserve their full requested CU amount for further admission.
6. Cancel by generation and job ID. Acknowledge cancellation only after the worker has stopped. A cancelled job cannot deliver results or free a slot prematurely. Retain terminal snapshots until the next connection or allocation. Call `BeginStop` and `FinishStop` on teardown. Keep going with cleanup even if the caller's cancellation token has expired.
7. A local offer requires a new user action. Check the requested local engine is installed and available. Never replay partial text, audio, training or tools. Stop if no local option exists. No payment, billing, auto-retry, hosted inference or provider selection capability is exposed by the plugin contract.

## Offline tests

Run `python src/AccessRelayStudio/Verification/Colab/check_jobs.py` with Python's `jsonschema` package to validate the published examples, omitted fallback and invalid requests against the schema. The desktop build has no Python dependency for job validation.

Run `dotnet run --project src/AccessRelayStudio/Verification -- --colab` from the Studio repository. The same checks run in the full verification suite. [FakeColabService](../../src/AccessRelayStudio/Verification/Colab/FakeColabService.cs) simulates a host behind the plugin interface. [ColabVerification](../../src/AccessRelayStudio/Verification/Colab/ColabVerification.cs) demonstrates job approval, failure injection, late callbacks, competing submissions and faulted cleanup with an isolated paid default configured as a trap. Neither the fake nor its sample manifests ship in the desktop build.
