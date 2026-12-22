# Studio accessibility, Windows setup and startup results

December 17, 2026 · Windows x64 · Studio 1.9.0-beta.53, source `81aff41`

**The release and the measurement kit compiled. No hardware acceptance results or timings are available for this revision.** The current Windows session began November 13 and has already run both products. The installed Xbox package is `2701.1001.45.0` with `Microsoft.Xbox.App` targeting `XboxPcAppCE.exe`. The last recorded group was Insiders Build. Ordinary Insiders measurements cannot establish a Labs result.

| Requested outcome | Delivered | Evidence still needed |
| --- | --- | --- |
| Narrator and physical access | Named navigation and main landmarks, live announcements, assistive menu activation and dismissal, scan focus tracking, one-switch controller mode, scaling and contrast changes | Spoken output and physical switch or adaptive controller use in Windows |
| Clean Windows installation | Offline per-user setup with a self-contained Studio payload, WebView2, Visual C++ and optional GStreamer | Installation and first launch on a separate clean Windows x64 image without developer tools |
| Cold-start measurements | Boot-linked first-launch recorder, duplicate rejection, matched receipts, per-boot and summary CSVs | 0 eligible first launches for this revision. Target is at least 20 per candidate on distinct restarts. |
| Xbox Labs comparison | Matched warm, cold and foreground idle reporting with package and executable checks | 0 Labs pairs. The target is 30 warm, 20 cold and five idle pairs with the confirmed preview. |

The desktop UI, full self-contained release, setup and measurement runner were built. Regression cases were added for switch-only menu dismissal, focus, elapsed intervals and one-switch input. No desktop or device tests were run in this session. No screen inspection, simulated keyboard or mouse input, app launch, Windows restart, driver install or Xbox enrollment was performed.

## What the existing data shows

The last directly comparable local series used **full Studio q13** with an isolated 15-pack fixture and **Xbox Insiders External Delta 1520** on December 16. Windows disk caches were warm. The Xbox package had one resident helper. The products alternated first position over 30 complete launch pairs with no failed launches. Idle figures come from five matched foreground blocks with 120 one-second intervals per visit.

These are medians with nearest-rank p95 in parentheses. The final column is the median of the paired differences, with a 95% interval from 5,000 whole-block resamples. A positive value favors Studio. MB uses 1,000,000 bytes.

| Measurement | Studio q13 | Xbox Insiders 1520 | Xbox minus Studio, paired |
| --- | ---: | ---: | ---: |
| First window, ms | 788 (972) | 721 (944) | −83 (−137 to −37) |
| Populated Home, ms | 1,807 (2,114) | 3,303 (4,073) | 1,443 (1,331 to 1,584) |
| Keyboard focus changed, ms | 1,966 (2,273) | 4,203 (4,970) | 2,183 (2,054 to 2,325) |
| Peak launch private working set, MB | 133.33 (136.32) | 377.35 (389.81) | 244.05 (242.55 to 246.61) |
| Idle private working set, MB | 143.20 (148.12) | 335.28 (346.94) | 193.56 (187.17 to 206.13) |
| Idle CPU, % | 0.0684 (0.0749) | 0.5160 (0.5615) | 0.4411 percentage points (0.3996 to 0.4891) |
| Close to window gone, ms | 694 (844) | 33 (46) | −661 (−717 to −640) |
| Close to last new process exit, ms | 879 (1,057) | 2,528 (2,644) | 1,622 (1,556 to 1,691) |

Xbox showed its window earlier. Studio reached populated Home sooner and used less private memory in these runs. The keyboard result includes different focus paths. Xbox needed a second Tab. Studio also checked the focus outline. The pre-existing Xbox helper remained after closing, so the final row cannot establish a complete Xbox package exit. The figures predate the December 17 shutdown and accessibility changes.

[Launch observations](2026-12-16-studio-qualification-direct-runs.csv) · [Launch estimates](2026-12-16-studio-qualification-direct-pairs.csv) · [Idle estimates](2026-12-16-studio-qualification-visible-pairs.csv) · [Methods and exclusions](2026-12-16-studio-qualification.md#paired-launches-with-installed-xbox)

## Xbox Labs

[Microsoft's Xbox Labs page](https://labs.xbox.com/xbox-pc-app/) gives **1.7 seconds to Home** in internal ASUS ROG Ally X20 testing and up to 70% lower memory use relative to its November Xbox build. It provides neither the absolute working set for our machine nor an equivalent first-launch, keyboard or screen reader measurement. No Studio versus Labs speed or memory advantage can be calculated from that publication.

The [measurement kit](../../tools/desktop/Benchmarks/MeasurementKit.md) records a visible window, populated Home and two visible, enabled, focusable controls through UI Automation. The kit keeps this last metric separate from keyboard input and spoken Narrator output. Each product must start a fresh host. The collector records existing Xbox helpers and checks new process exits after the window disappears. A cold attempt requires both Windows boot records to agree, explicit first-launch confirmation and a unique boot claim. An interrupted launch stays in the denominator.

## Delivery notes

The [Windows installation guide](../../docs/setup/windows-setup.md) describes setup, dependencies and recovery. The [assistive input guide](../../docs/controller/assistive-input.md) covers switch operation and the physical acceptance criteria. The Windows installer omits personal profiles, local contact data, microphone USB identity, optional model weights and installed Marketplace add-ons. The measurement kit is separate from Studio. Neither package runs on its own.
