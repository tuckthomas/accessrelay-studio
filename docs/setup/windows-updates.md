# Windows updates

## What happens when you open Studio

Starting with **1.9.0-beta.54**, the Windows x64 app checks for [published releases](https://github.com/tuckthomas/accessrelay-studio/releases) while idle. It downloads a newer build in the background. A notice tells you when the update is ready. Save your work and close Studio normally whenever you’re ready. The update runs after exit. Open Studio again to use it. Dismissing the notice leaves the download ready.

- **Settings → Studio updates** shows progress and has a **Check for Studio updates** button. **Settings → About this Studio** shows the running version. Select **Change Log** there to see what changed in each release.
- **Marketplace** has its own [review and selection process](../extensions/marketplace.md). You decide which packages to install. Studio updates leave your add-ons, profiles, recordings and optional runtimes in place.
- Checks normally start within ten seconds of opening the workspace. Busy checks wait 15 seconds and try again. Network failures retry after 1, 2, 4, 8 and then 16 minutes while idle. After a successful check, the next one is due in six hours. An active task can interrupt a background download. The next check starts the download again.
- Beta builds accept newer betas and stable releases. Stable builds accept newer stable releases. Pushing source code alone does not trigger a download.

### Local builds

If **Settings → Studio updates** shows **Local build**, save your work, stop active sessions and select **Update and restart Studio**. Studio checks the enrolled working folder on this PC, including staged edits, unstaged edits and new source files. It leaves Git and the update channel unchanged. It only restarts when files need replacing. If you start a session while the build runs, finish the session and try again.

While idle, Studio also looks for newer app commits in that folder and shows a notice with the same button. It checks every few minutes without contacting GitHub. Uncommitted edits, notes and tests do not trigger the notice.

The **Change Log** in a local build also shows the commit and date it was built from, and lists the commits it contains that are not in a release yet. Each time you open it, Studio compares the build with `main` on GitHub and lists the app changes the build is missing. If it cannot check, it says so. The comparison uses Git's `origin` remote and does not change your branches or files.

If an add-on requires a newer runtime contract, update Studio first, then retry the add-on in **Marketplace**. The local source folder must already contain support for that contract.

### First installation and recovery

Builds through **beta 53** need one manual upgrade. For an existing Windows installation with the [prerequisites](windows-setup.md) in place, download `AccessRelayStudio-win-x64.zip` from the Studio release and extract it into a new writable folder. Close the old app and open `AccessRelayStudio.exe` in the new folder. Keep the previous folder if it holds local add-ons or optional components. Point shortcuts to the new app. New PCs should use an [installer](windows-setup.md#download-an-installer), which handles the prerequisites. The release ZIP is the application payload. The `.update` file is used by the updater.

If an update stalls, finish playback, recording, controller output, voice processing or training and check again. A failed verification leaves the current build in place. Studio checks the staged files again on the next launch, even offline. If another window or a locked file blocks an installation, close all Studio windows and let Studio retry on the next normal exit. Give it time to finish before reopening. The worker rolls back replaced files on an installation error. If you still cannot start Studio, keep the old folder and extract a fresh copy separately. Avoid deleting your installed add-ons or data as a troubleshooting step.

## Publishing a Windows build

Start with the version and its release notes. This sets the version in `src/AccessRelayStudio/AccessRelayStudio.csproj` and drafts `docs/releases/<version>.md` from the app commits since the last version:

```powershell
node scripts/change-log.mjs prepare 1.9.0-beta.64
```

Rewrite the draft for people who use Studio, then commit both files to `main`. The same notes appear under **Change Log** in Studio and on the GitHub release. The date in the file is the release date. Links show as plain text in Studio. CI fails if the current version has no notes.

Publish from a tested commit on `main`. Build from a clean checkout on the Windows release machine with PowerShell 7.5 or newer. Use new output directories. Never launch the app in the folder you plan to package. Build the [virtual device helpers](virtual-devices.md) with the default options for public packages. Keep private USB identities out of the release checkout.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$sha = git rev-parse HEAD
$build = Join-Path $PWD "artifacts/publish-$sha"
$output = Join-Path $PWD "artifacts/release-$sha"
$checks = 'tools/desktop/Updater/Verification/UpdateVerification.csproj'
pnpm --dir src/AccessRelayStudio/DesktopUi install --frozen-lockfile
./scripts/Build-DesktopUi.ps1
./scripts/Build-VirtualDevices.ps1
dotnet publish src/AccessRelayStudio/AccessRelayStudio.csproj -c Release -r win-x64 --self-contained true -p:ContinuousIntegrationBuild=true -o $build
python tools/architecture/check_game_ownership.py --published $build
dotnet run --project $checks -c Release
./scripts/New-StudioUpdate.ps1 -Release $build -OutputDirectory $output
dotnet run --project $checks -c Release --no-build -- --verify $output
```

The release script opens the existing non-exportable Windows CNG signing key `AccessRelay Studio Windows Update 1` for the current user. Only its public key is embedded in Studio and the independent Windows worker. Preserve access to that Windows account and key. A change of key needs a planned trust transition signed with the existing key. Loss of that key requires a separate trusted installation for existing clients.

The package signature covers the product, version, byte length and SHA-256 digest of the ZIP. Both Studio and the worker verify this information using ECDSA P-256 and SHA-256. This signature is specific to the Studio updater. It does not provide Windows Authenticode signatures for executables. Install an initial copy only from a trusted distribution.

Test the staged update against a disposable copy of the earlier build. Confirm the ZIP contains only the intended Windows publish and notices. Then upload the pair to the same [GitHub Release](https://docs.github.com/en/repositories/releasing-projects-on-github/about-releases). Use a distinct `studio-v<version>` tag for every release. For a beta, mark the release as a prerelease. Review the draft before publishing it. For a stable version, omit `--prerelease`.

```powershell
$repo = 'tuckthomas/accessrelay-studio'
$version = (Get-Item "$build/AccessRelayStudio.dll").VersionInfo.ProductVersion.Split('+')[0]
$tag = "studio-v$version"
gh release create $tag "$output/AccessRelayStudio-win-x64.update" "$output/AccessRelayStudio-win-x64.zip" --target $sha --repo $repo --draft --prerelease --title "AccessRelay Studio $version" --notes-file "$output/release-notes.md"
gh release view $tag --repo $repo --json tagName,assets,isDraft,isPrerelease,targetCommitish
gh release edit $tag --repo $repo --draft=false --prerelease
```

Publishing the release starts the [Windows installers workflow](../../.github/workflows/installers.yml). It checks the signed pair, builds `AccessRelayStudio-Setup-win-x64.exe` and `AccessRelayStudio-Setup-win-x64.msi` from that ZIP, and tests installation, a self-update from the previous release, upgrade and removal. It adds both files to the release only if everything passes. The ZIP and `.update` file are not changed. If the workflow fails, the release still works for existing installations. Fix the cause and run the workflow again from the **Actions** tab with the release tag and **Add the installers to that release** selected. The same steps add installers to an older release.

`New-StudioUpdate.ps1` stops if the packaged Change Log does not match `docs/releases`. It writes `release-notes.md` next to the ZIP, with the notes, the download instructions from [`installing.md`](../releases/installing.md), a link to all changes and the ZIP's SHA-256. Once published, use the live feed check with the previous version and a destination path that does not exist yet. It downloads the package and checks that the newly published build is not offered to itself.

```powershell
$previous = '1.9.0-beta.53' # Replace with the prior version for subsequent releases.
dotnet run --project $checks -c Release --no-build -- --live $previous $version "$output/live"
```
