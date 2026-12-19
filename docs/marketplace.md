# Marketplace

The separate [accessrelay-marketplace repository](https://github.com/tuckthomas/accessrelay-marketplace)
owns listings, versioned implementation packages, game source, capture models,
training workflows and licenses. Studio owns browsing, type/game filters, download
integrity checks, installation and the generic plugin host.

Controller scripts and profiles use schema/API 1. Actual .NET/UI/training extensions
use [schema/API 2](installed-game-plugins.md), with checked implementation resources
and trusted-code metadata. A training plugin becomes selectable in Model Training
after its implementation installs and loads. Gameplay window and training folder
choices remain host settings.

## Installing and updating

Open **Add-Ons**, select a listing, review its resources and choose **Install** or **Update**. Open the game card for its controls. Use **Controller → Plugins** for standalone controller packs. The [Marketplace source tree](https://github.com/tuckthomas/accessrelay-marketplace/tree/main/plugins) contains each implementation, including live feedback rules, preset timings and workflows.

When upgrading Studio, update the installed package to get its current services. An older implementation can still open without supplying automated feedback or replay practice. A newer version is installed beside earlier versions. Keep the exact package version and manifest hash required by any linked controller profile. Replaying an already saved standalone script requires no package download.

A game package is never part of Studio’s source or publish output. The [ownership checks](installed-game-plugins.md#compatibility-and-enforcement) run in CI.
