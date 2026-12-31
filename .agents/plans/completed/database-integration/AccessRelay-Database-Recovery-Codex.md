# Studio installation and rollback verification

29 December 2026 · Checklist task 7.3 · Windows x64

## Final Local receipt and previous Local installation

**Passed.** After two subsequent builds changed background verification windows, the drill ran again on the last installed payload. The final drill used only files named in the Local receipts. All steps ran on temporary copies. The verifier project built with zero warnings and errors.

| Check | Result |
|---|---|
| Final receipt | 904 files matched, including the complete desktop UI. Working-tree fingerprint `3A7B8570BD61835539727ECAE535A1E8635EE829185CC164C018CA17B82399D2`. |
| Final managed host | `7231EC359D5175A40C04FD4A8D12D5B82A21DB50F06562906799662E4834CC64` |
| Previous managed host | `54C8479E4CB0F4A8CD72ACDC569627A726C0FFA33135F08DCF36D73D674FE7AB` |
| Upgrade | 50 changed paths from the 898-file previous Local backup to the exact 904-file final payload. The deployed files already include the runtime libraries retained by the publisher. |
| Clean install and restart | All 7,625 attempts and 30 reviews from the frozen pre-update snapshot were accounted for. Including 1,029 generated rows and a probe event, the first restart found 8,685 identical event rows. |
| Online backup | A second probe event committed on the upgraded copy. The writer created an online backup with an active, nonempty WAL. The offline restore matched every column of all 8,686 events by digest and passed SQLite integrity and foreign key checks. |
| Rejected upgrade | A forced failure of the verification callback restored all 898 prior application files. The copied history file and an unrelated add-on marker stayed intact. All 900 file hashes matched their prior values. |
| Successful retry | Two fresh headless processes loaded the upgraded host and its own SQLite provider. All 8,686 events matched the complete pre-rollback digest. No duplicate was introduced. |
| Profiles and preferences | 15 vision files, seven profile files and nine preference files retained their original hashes after rollback and after the successful retry. All nine saved vision settings documents loaded and validated in every probe process. |
| Cleanup | The disposable copies were removed. The test log is `.verification/database-final/rollback/delivery.log`. |

Use the [host verification record](AccessRelayStudio-Source/docs/development/database-integration.md) for the separate fault-injection cases covering a writer lock, simulated full device, corrupt store, missing plugin, feature-off startup and pending-journal replay.

## Method

The recovery drill uses a new, uniquely named temporary directory. The test loads the deployed Studio database host in a separate headless .NET process for each start. Each process checks the loaded host and native SQLite provider, opens the database, validates the nine copied vision settings through Studio's settings reader, registers the approved history declaration, reconciles the source, drains writes and checks SQLite integrity and foreign keys. A digest covers every column of each committed event in sequence order.

The upgrade uses Studio's own `Get-StudioPayload`, `Install-StudioPayload` and `Assert-StudioFiles` from the enrolled checkout. The test forces a failure in the verification callback **after** the replacement files have passed their digest checks and a new event has committed. That exercises rollback of the entire application payload. The test compares all prior file paths and hashes, runs the same upgrade again without the failure and restarts the host. Both upgrades target disposable copies.

The test preserves an unrelated installed add-on marker and the source history in the application directory. It compares every top-level copied file from the user's Profiles, Vision and Preferences directories against SHA-256 fingerprints taken at copy time. No profile values, file names, player identifiers or event IDs are included in this report. Test copies are removed at the end of each drill.

## Signed prior version to staged host

- The signed 1.9.0-beta.81 release passed Studio's signature, length and digest checks before extraction.
- A clean deployment of the staged 1.9.0-beta.82 candidate passed all 904 application file checks and bundled UI checks. The managed host digest was `7D04E0245EB34DCD0B5A0945E2A9262AF33067B809E7D725A8965FDAC3B9252F`.
- The revision 3 fixture contained 5,367 attempts and 40 reviews. The first process committed 5,448 rows including generated changes and a probe event. A second process reopened those rows without duplicates.
- The local upgrade changed 102 paths. After the test committed another probe event and rejected the installation, automatic rollback reproduced all 1,055 prior files byte for byte, including the two protected test inputs.
- The successful retry and another restart each returned 5,449 events. All 31 copied profile and settings files stayed identical, including nine saved vision documents. The test folder was removed.
- The local log is `.verification/database-final/rollback/checks.log`.

## Scope

The clean deployment tests the complete unpackaged Local payload on an empty root. A restart here means a new process loading the actual installed host assemblies and storage services. Window creation, shortcuts, startup timing and the active installation belong to the separate delivery and performance checks. The tests use the existing machine's prerequisites. The signed release is an input only. No external release or live rollback was performed.

## Reproduction

The isolated verification project is in `.verification/database-final/rollback`. It uses the same friend-assembly identity as the checked-in history verifier. Only the disposable test process loads the deployment binaries. Run in PowerShell from that directory.

```powershell
dotnet build Probe.csproj -c Release -o bin/final
if ($LASTEXITCODE -ne 0) { throw 'Probe build failed.' }
./Test-ApplicationRecovery.ps1
$receipt = (Resolve-Path ../../../AccessRelayStudio-Source/artifacts/LocalStudio/installed.json).Path
$installed = Get-Content $receipt -Raw | ConvertFrom-Json -AsHashtable
./Test-ApplicationRecovery.ps1 -PreviousLocal -SavedSnapshot -StagedRoot $installed.Install -Receipt $receipt
```

The first command sequence compares the staged build with the signed archive under `.verification/beta81-signed`. The second needs the exact pre-update receipt, prior payload and frozen input under `.verification/database-final/before`. The saved snapshot check expects 7,655 source records, including 30 reviews. Never substitute a live growing log. The initial staged run checked the original committed rows and the additional probe count. The extended probe also checks the complete post-write digest following an online backup and offline restore.
