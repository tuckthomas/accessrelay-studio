# AccessRelay stream history verification

The staged Windows build passed 18 stream checks on December 29, 2026. The comparison and retention controls are in **Settings → Diagnostics**. The live performance decision in task 2.6 remains open. The running Studio and saved player data were left in place.

## Timeline and retention

- [x] **2.1 and 2.2** — Replayed the revision 3 fixture in a temporary database. Of 1,440 scheduled intervals, 1,435 were recorded. Warm-up was retained. Intervals 412–414 and 1005–1006 are missing. All 360 readings from the first hour remained after seven additional sessions and a restart.
- [x] **Disconnect reconstruction** — The synthetic stream began at 18:00 UTC on October 15. Video began 1.2 seconds later. A stall at 19:08:34.200 was followed by recovery at 19:09:10. A session check retried at 19:30:00 and sign-in renewed at 19:30:02. The fixture stepped its wall clock at 20:00:01.250. The connection ended at 22:00:01.250 with `connectionLost`. The timestamps alone provide no causal attribution.
- [x] **2.3** — All seven attempts matched their expected intervals or their expected missing-data state. Two adjacent 50-frame windows returned distinct confidence medians. A subsequent empty window yielded no confidence or latency. In the vision replay, 180 windows with no decisions kept null over-budget counts. Geometry-only processing kept null inference durations. Both managed media peers report nearest-rank local handoff p95 and p99.
- [x] **2.4** — The default is off. Collection requires both the diagnostic preference and an explicit stream-history choice. Turning collection off keeps past measurements until expiry. Revoking diagnostic consent removes the measurements. The defaults are 30 days for detail, 90 days for events and 365 days for connection summaries. A 128 MiB budget covers payloads and searchable fields for samples and events. SQLite pages, indexes and the journal consume additional space. A 1 MiB preview selected older rows without deleting them. A one-day detail rule removed the expected 1,795 samples, left events and summaries in place, and removed expired links from attempts. Clear preserved all seven attempts, blocked old observations on replay and passed integrity and foreign key checks after restart.
- [x] **2.5** — Measured 14,344.2 seconds, 1,730,186 packets, 76 lost, 62 late, 50 repaired and 15 display overruns. The 1,432 non-null round trips yielded p50, p95 and p99 of 22.37, 30.98 and 31.73 ms. The 1,435 sample inserts took 2.155 seconds. Database growth averaged 878 KiB per synthetic hour including the schema, seven short follow-up sessions and one hour of simultaneous vision history.
- [x] **3.4** — The comparison returned a linked attempt at interval 90 with its vision provider and one synthetic evidence reference. The second stream had no RTT. The response excluded file paths. UI tests covered gaps, paging, stale evidence, consent and cancellation before a clear.

## Performance evidence

The accelerated exercise alternated three pairs in the same staged binary. Each arm recorded 216,000 simulated frames and sent 216,000 controller reports to a local test channel. Each enabled arm persisted 360 playback and 360 vision windows. Automatic WAL checkpoints used 16 pages to exercise frequent checkpointing. The test waited for the writer every 30 simulated intervals outside the producer loop. No frames, inputs or traffic came from a running game.

All latency cells show p95 / p99 in milliseconds. CPU time and cumulative managed allocations cover the accelerated workload. Backlog is the highest count observed after an interval.

| Pair | Collection | Frame age | Processing | Handoff | CPU ms | Allocated MiB | Backlog |
| --- | --- | --- | --- | --- | ---: | ---: | ---: |
| 1 | Off | 0.0005 / 0.0006 | 0.0004 / 0.0007 | 0.0005 / 0.0006 | 156.2 | 0.07 | 1 |
| 1 | On | 0.0005 / 0.0006 | 0.0003 / 0.0007 | 0.0005 / 0.0006 | 1,187.5 | 20.34 | 60 |
| 2 | On | 0.0004 / 0.0007 | 0.0003 / 0.0007 | 0.0004 / 0.0007 | 1,015.6 | 20.02 | 60 |
| 2 | Off | 0.0005 / 0.0007 | 0.0004 / 0.0008 | 0.0004 / 0.0006 | 156.2 | 0.08 | 1 |
| 3 | Off | 0.0004 / 0.0006 | 0.0003 / 0.0005 | 0.0004 / 0.0005 | 125.0 | 0.07 | 1 |
| 3 | On | 0.0005 / 0.0006 | 0.0003 / 0.0006 | 0.0005 / 0.0006 | 1,609.4 | 20.28 | 60 |

All six arms ended with zero backlog, dropped samples, lost events, rejected requests, conflicts and failed writes.

- [ ] **2.6** — Live budget acceptance requires three matched 10-minute pairs with actual decision frames and at least 10,000 sends per arm. Compare recording-on and recording-off runs separately. The [0B measurements](AccessRelay-Database-Phase0-Codex.md) were 3.5375 / 4.3145 ms for capture to vision start, 7.5177 / 12.5886 ms for processing and 0.0416 ms for local handoff p95. Handoff p99 was unavailable. The permitted p95 / p99 increases are 0.25 / 0.50 ms for each vision metric and 0.010 / 0.020 ms for handoff. The original snapshot had zero timed decisions. The accelerated exercise omits network, graphics, capture and recording work, so actual gameplay overhead remains unmeasured.

## Reproduce against the staged package

Run from `AccessRelayStudio-Source` after building the verifier against the same package. The command reads the synthetic fixture directory and creates isolated temporary databases.

```powershell
dotnet src/AccessRelayStudio.HistoryVerification/bin/Release/net10.0-windows10.0.26100.0/AccessRelay.HistoryVerification.dll artifacts/History1C/package --streams ../scripts/database-fixture/data
```
