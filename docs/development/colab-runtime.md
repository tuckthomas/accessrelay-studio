# Stage 3 · Colab runtime handoff

**Remote use remains disabled.** Stage 1 still needs a qualified runner and an authorized live proof. Stage 10 owns service registration and shutdown wiring. Keep the default disconnected service until those gates pass.

## Host integration

1. Create one `ColabLedger` in a private, stable per-user directory shared across account selections. Preserve its journal and lock. Treat an unavailable or corrupted journal as a block. Map a verified subscriber to a stable local account GUID. Use the same ID for the CLI and `ColabSubscription`. The confirmed allowance is the cumulative included amount the user approved, independent of the pooled balance. Changing dates or reopening Studio does not refresh it.
2. Complete interactive CLI user OAuth in the isolated subscriber environment. Keep authorization codes and account output outside Studio. The [pinned 0.8.1 adapter](../../src/AccessRelayStudio/Desktop/ColabCli.cs) accepts a qualified Linux installation or a separately provisioned [WSL runner](../../src/AccessRelayStudio/Desktop/ColabWsl.cs). No automatic installation, payment, hardware substitution or new-session retry is provided.
3. Construct one [ColabSessionManager](../../src/AccessRelayStudio/Desktop/ColabSessionManager.cs) with the approved account, memory floor, workload policy, trusted worker and clock. Only the host may call `RefreshAsync`, `StartAsync`, `StopAsync` and `ReconcileAsync`. Plugin status and observation calls are passive. Require an explicit start for each allocation. Cancel its token to interrupt setup.
4. Stage 4 implements `IColabWorker`. Check the approved manifest and device before starting work. Resolve opaque inputs privately. Execute only approved recipes in the given owned kernel. Honor cancellation through transfer, execution and quarantine. Report monotonic progress and estimated job units separately. Return only validated local descriptors. Never use this path for arbitrary plugin code.
5. Stage 9 should label `EstimatedAccountHours` as an account estimate, hide it when null, display the failure and `CleanupInstructions` when present, and expose reconciliation independently of starting a new runtime.
6. Await `DisposeAsync` before host exit or account changes. On restart, resolve pending cleanup under the original account before offering a new start. If allocation was interrupted before the endpoint was recorded, require explicit manual review before calling `ReconcileAsync(manualCleanupConfirmed: true)`. A matching name alone never authorizes termination.

## Windows runner qualification

Use a subscriber-controlled Linux distribution and a named non-root Linux user. The Windows transport runs the system `wsl.exe` with an explicit distribution, user and argument list. It does not install WSL, change OS features or source a shell profile. Supply the verified numeric Linux UID and confirm that the user's keyring is available through `/run/user/<uid>/bus`.

Provision the private Linux directory `/home/<user>/.local/share/accessrelay-colab` under that UID with mode `0700`. Use its `venv/bin/colab` executable for the pinned package. The adapter sets this directory as `HOME`, uses its `.config` subdirectory for `XDG_CONFIG_HOME` and passes its `sessions.json` as the CLI configuration file. Perform user OAuth in the same environment. Never share this directory, its credentials or diagnostic output. The adapter checks the directory owner, mode and type, the CLI version and the OAuth subscriber before accepting an identity.

Keep `platformQualified` false until the [Stage 1 checks](colab-feasibility.md) pass. An offline transport test checks the generated arguments and rejects invalid identity, permission and device samples. It does not start WSL or consume compute units.

## Usage and cleanup

[Google's CLI usage documentation](https://github.com/googlecolab/google-colab-cli/blob/v0.8.1/docs/04_automation_and_utility.md) describes an account-wide hourly rate. Other notebooks can consume the same balance. The manager uses the larger of integrated usage and observed balance loss, with a 15-second polling interval, a 30-second refresh limit and a 60-second cleanup allowance. The rate can change between observations. These estimates cannot enforce an exact CU cap.

The ledger reserves the full session allowance before allocation. A crash or uncertain final reading retains the reservation. An observed overrun is charged even if final metering fails. A named session and its server endpoint must both match before a stop. A new listing must confirm absence, and the number of remaining sessions must match a fresh account usage reading. A failed or ambiguous check keeps the journal pending and blocks allocation.

The first job has a one-minute idle window by default. Completion stops the session unless the user opted into bounded reuse. Reuse is limited to ten idle minutes and never extends the absolute deadline. No artificial workload is sent to keep a session alive.

## Offline verification

From the Studio repository, build with `dotnet build src/AccessRelayStudio/Verification --no-restore`. The focused command is `dotnet run --no-build --project src/AccessRelayStudio/Verification -- --colab`. It uses synthetic responses, a fake worker and temporary journals. Live authentication, GPU allocation and actual teardown require separate qualification.
