# Studio startup and Xbox Labs measurements

This kit is for a dedicated Windows x64 test desktop. It is separate from Studio. It has no startup task and collects nothing until explicitly invoked. Measurement opens a visible window, observes its Windows UI Automation tree and requests an ordinary close of the measured app. This can bring the app to the foreground. The supplied build disables the developer keyboard and pointer workloads. There is no key injection, input logging, screen capture, restart, enrollment, sign-in or preference change.

Use Windows PowerShell 5.1 or newer. The published runner includes .NET. From one writable directory on one PC, use the same copy of the kit for the entire series. Keep the raw `artifacts` folder on that PC. Share aggregate CSVs only. If shell policy blocks local scripts, follow your Windows administrator's policy.

## Prepare a returning profile

Use a separate release folder and dedicated profile. Never point `-Fixture` at an active personal data folder. Populate and settle Home once before timing. For a clean returning profile, prepare it before the first restart with the following commands, substituting the path to the release.

```powershell
$studio = 'D:\Studio\AccessRelayStudio.exe'
$fixture = [IO.Path]::GetFullPath('artifacts\benchmarks\fixtures\returning')
$null = [IO.Directory]::CreateDirectory("$fixture\ControllerProfiles")
& $studio --ui-verification-data $fixture --ui-interactive
```

Close Studio normally when ready. Use `-StudioProfile returning` with this profile. The alternative `all15` requires the populated 15-pack comparison fixture. The kit contains no profiles, game packs or Xbox account data. Use the same display scale, power plan, network, sign-in delay, connected devices and competing workloads across the series.

## First launch after a restart

`Measure-Cold.ps1 -CheckOnly` reads eligibility without opening an app or consuming a boot. The recorder compares Windows Kernel-General event 12 with the operating system boot time, rejects open products and previous benchmark activity and claims the boot before starting a candidate. A missing or failed launch consumes the boot. A launch outside the kit that has already exited may be undetectable. Supply `-FirstLaunch` only when neither product has run since a full restart. Sign-out, sleep, Fast Startup and process restarts do not qualify.

For a standalone Studio series, set the two paths again in each new session. Use a unique order for every restart. Keep the batch name constant.

```powershell
.\Measure-Cold.ps1 -CheckOnly
.\Measure-Cold.ps1 -Studio $studio -Fixture $fixture -Profile returning -Label full -Batch studioCold -Order 1 -FirstLaunch
.\Summarize-Cold.ps1 -Batch studioCold
```

The standalone report lists each boot, its age at launch, failures and descriptive timings in `artifacts\benchmarks\reports\studioCold`. Retain individual results, including outliers. Treat fewer than 20 completed launches as preliminary. Do not pool standalone launches with a paired comparison.

## Same-machine Xbox Labs comparison

Use the confirmed [Xbox Labs group](https://labs.xbox.com/xbox-pc-app/) in PC Gaming. Record the exact in-app revision and package version separately. Complete setup and sign-in outside timed runs. The app needs to exit normally after close. Use a stable, non-personal content label that appears only after Home is populated and the two actual focusable navigation names in that build. The example reads these names at the terminal and stores only their digest in the comparison manifest. The raw local JSON contains the labels.

```powershell
$comparison = @{
    Candidate = $studio
    Fixture = $fixture
    StudioProfile = 'returning'
    LabsVersion = (Get-AppxPackage -Name Microsoft.GamingApp).Version.ToString()
    LabsRevision = Read-Host 'Exact Labs revision from About'
    Content = Read-Host 'Populated Home label'
    From = Read-Host 'First navigation control'
    To = Read-Host 'Second navigation control'
}
```

The following are separate operations. Start the cold series on fresh boots, once per restart. Repeat with the same batch to record the next product. Use the warm and idle commands independently after normal warm-up. Only use `-ConfirmedLabsGroup` after the account owner has confirmed the group. The recorder cannot change the group.

```powershell
.\Measure-LabsComparison.ps1 @comparison -ConfirmedLabsGroup -Scenario cold -Batch labsCold -FirstLaunch
.\Measure-LabsComparison.ps1 @comparison -ConfirmedLabsGroup -Scenario warm -Batch labsWarm -Blocks 30
.\Measure-LabsComparison.ps1 @comparison -ConfirmedLabsGroup -Scenario idle -Batch labsIdle -Blocks 5
```

The paired recorder alternates Xbox → Studio and Studio → Xbox. Cold uses 40 distinct Windows starts for 20 complete pairs. Warm uses 30 pairs. Idle uses five pairs with 60 seconds to settle and 120 one-second foreground intervals per visit. The runner compares the package manifest and the running image with the registered path. This kit recognizes `XboxPcAppFeO.exe` as the expected preview host. An unknown or ordinary host stops the comparison. A package version alone cannot establish the group. If a future preview changes executable, identify it before changing this check.

Use `.\Compare-Labs.ps1 -Batch labsCold -ProgressOnly` to report counts without opening an application. Omit `-ProgressOnly` to export paired results when the minimum is met. The corresponding `labsWarm` and `labsIdle` batches use the same command. Retain stopped or incomplete runs. Continue a batch only after investigating the problem and preserving the same conditions. A failed first half never gets paired with a later block. Start a new batch after changing builds, labels, profile or helper residency.

## Read the results

- **VisibleMs** identifies the first visible, non-minimized host window.
- **ContentMs** identifies the named populated Home content.
- **AccessibleReadyMs** additionally requires two visible, enabled, focusable navigation controls. It does not measure spoken Narrator output, a person's response or keyboard latency.
- **LaunchPeakBytes** and idle measurements cover the attributed process tree. Any allowed pre-existing Xbox helper is reported separately. New resident processes prevent a clean exit.
- **WindowGoneAfterMs** and **LastNewExitAfterMs** distinguish hiding a window from releasing the last newly launched process. A five-second follow-up looks for survivors.

Reports contain product medians, nearest-rank p95, median within-pair differences and 95% intervals from 5,000 resamples of complete pairs. Positive differences favor Studio on lower-is-better metrics. Report failed and incomplete runs alongside successful pairs. Compare only matching endpoints. The historical developer keyboard test and Microsoft's published timings use different methods.

## Build from source

From the Studio repository root with the .NET 10 SDK and PowerShell 7.5, use `./scripts/New-MeasurementKit.ps1 -OutputDirectory ./artifacts/Measurements`. This builds the passive-only runner and copies the scripts. It does not launch either product.
