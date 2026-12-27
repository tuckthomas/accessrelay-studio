# AccessRelay Studio — Agent Guide

- **Local Studio builds** must include the complete current working tree, including committed code, staged and unstaged edits, and new source files. This includes work from other sessions. After the last edit run `./scripts/Publish-Beta.ps1 -Local` from the enrolled checkout. Never substitute a clean checkout, a selected patch, or an older installed UI for the working tree.
- **No legacy backward-compatibility shims:** The user is the sole active user; do not add backward-compatibility shims, deprecated format aliases, or version-migration fallbacks for old Studio/add-on releases. Only preserve the user's current local profiles and settings.
- **Check delivery** with `./scripts/Publish-Beta.ps1 -VerifyLocal` before reporting completion. If a concurrent edit invalidates the build, rebuild from the updated files. Leave enrollment and both shortcuts intact. CI, playback fixtures and alternate output folders cannot stand in for local delivery.
- **Local delivery** targets the beta used by the existing desktop and taskbar shortcuts. Preserve local profiles, installed add-ons, runtime updates, and the Local channel. Verify the active install matches the fresh publish, including the UI entry point and referenced assets. Use the local publisher for shutdown. Never take control of the desktop to close, reopen, or inspect Studio for a build unless explicitly requested. If Studio stays locked, report the blocker. Verify the installed UI through the build checks and automated tests. A separate test build alone does not complete a local update.
- **UI architecture & guardrails:** Read `src/AccessRelayStudio/DesktopUi/AGENTS.md` before changing any UI, CSS, XAML, or viewer/diagnostic HTML file.
- **Single-source design tokens:** Edit `tools/ui/tokens.json` and run `node tools/ui/generate-tokens.mjs --write` (verify with `--check`). Generated targets are `DesktopUi/src/tokens.css`, `App.xaml`, `Desktop/DesktopXboxPlayer.xaml`, `Desktop/DesktopGameNoticeWindow.xaml`, and `Vision/DiagnosticReview.html`.
- **Shared host UI API:** Keep `GameUiHost.apiVersion === 1` (`DesktopUi/src/game-plugins/api.ts`). Game add-on UIs consume Studio's single React instance and shared exports from `src/ui.tsx`.
- **Ownership boundary:** Game-specific implementations and UIs belong in `AccessRelayMarketplace-Source`, never in Studio. Verify with `python tools/architecture/check_game_ownership.py`.
- **Build & test notes:**
  - Keep `DesktopUi/public/preferences.html` (required by `AccessRelayStudio.csproj`).
  - Do not run `git reset`/`git checkout` on unrelated uncommitted files.
  - UI guardrails: `src/ui-guardrails.test.ts` (run inside `src/AccessRelayStudio/DesktopUi` via `vitest run` / `pnpm test`).
  - E2E audit: `e2e/ui-audit.spec.ts` (covers all pages, tabs, dark mode, 1000×800 narrow, forced-colors, and `/?surface=gallery`).
