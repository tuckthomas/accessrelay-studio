# AccessRelay Studio — Agent Guide

- **UI architecture & guardrails:** Read `src/AccessRelayStudio/DesktopUi/AGENTS.md` before changing any UI, CSS, XAML, or viewer/diagnostic HTML file.
- **Single-source design tokens:** Edit `tools/ui/tokens.json` and run `node tools/ui/generate-tokens.mjs --write` (verify with `--check`). Generated targets are `DesktopUi/src/tokens.css`, `App.xaml`, `Desktop/DesktopXboxPlayer.xaml`, and `Vision/DiagnosticReview.html`.
- **Shared host UI API:** Keep `GameUiHost.apiVersion === 1` (`DesktopUi/src/game-plugins/api.ts`). Game add-on UIs consume Studio's single React instance and shared exports from `src/ui.tsx`.
- **Ownership boundary:** Game-specific implementations and UIs belong in `AccessRelayMarketplace-Source`, never in Studio. Verify with `python tools/architecture/check_game_ownership.py`.
- **Build & test notes:**
  - Keep `DesktopUi/public/preferences.html` (required by `AccessRelayStudio.csproj`).
  - Do not run `git reset`/`git checkout` on unrelated uncommitted files.
  - UI guardrails: `src/ui-guardrails.test.ts` (run inside `src/AccessRelayStudio/DesktopUi` via `vitest run` / `pnpm test`).
  - E2E audit: `e2e/ui-audit.spec.ts` (covers all pages, tabs, dark mode, 1000×800 narrow, forced-colors, and `/?surface=gallery`).
