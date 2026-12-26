# Marketplace

The separate [accessrelay-marketplace repository](https://github.com/tuckthomas/accessrelay-marketplace)
owns listings, versioned implementation packages, game source, capture models,
training workflows and licenses. Studio owns browsing, type/game filters, download
integrity checks, installation and the generic plugin host.

Controller scripts, profiles and [themes](themes.md) use schema/API 1. Actual .NET/UI/training extensions
use [schema/API 2](installed-game-plugins.md), with checked implementation resources
and trusted-code metadata. A training plugin becomes selectable in Model Training
after its implementation installs and loads. Gameplay window and training folder
choices remain host settings.

## Installing and updating

Open **Marketplace**, select a listing, review its resources and choose **Install** or **Update**. Open the game card for its controls. Use **Controller → Add-ons** for standalone controller packs. The [Marketplace source tree](https://github.com/tuckthomas/accessrelay-marketplace/tree/main/plugins) contains each implementation, including live feedback rules, preset timings and workflows.

Studio checks for newer versions of installed packages in the background. The first check is scheduled about five seconds after the workspace opens. If playback, capture, training, voice or controller work is active, the check waits for an idle window. Failed checks retry with increasing delays, up to 16 minutes. A successful check repeats after six hours. **Refresh** also checks on demand.

- **Review updates** opens the available updates. Dismissing the message keeps it under the bell until you update or remove it.
- For one update, review the version and choose **Update to**. For multiple updates, check the packages you want or choose **Select all updates**, then **Update selected**. New listings stay uninstalled.
- A refresh can download descriptions and cover art. Installing code requires a selection. Each selection includes the exact listing ID, version and manifest hash. If the listing changes, review it again. During a batch, Studio processes packages one at a time and names successes and failures separately.
- Packages can declare `prerequisites` (other Marketplace add-on IDs required to run). When installing a package with missing prerequisites, Studio shows the required add-ons in a confirmation dialog and installs them in dependency order first when you confirm. Already-installed prerequisites are kept as-is.

When upgrading Studio, review installed packages for any new services. An older implementation can still open without supplying automated feedback or replay practice. A newer version is installed beside earlier versions. Keep the exact package version and manifest hash required by any linked controller profile. Replaying an already saved standalone script requires no package download.

A game package is never part of Studio’s source or publish output. The [ownership checks](installed-game-plugins.md#compatibility-and-enforcement) run in CI.
