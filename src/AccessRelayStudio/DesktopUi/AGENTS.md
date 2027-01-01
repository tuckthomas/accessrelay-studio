# Studio UI components & guardrails

- Use the shared UI exports from `src/ui.tsx` on every screen, including game plugins.
  Primitives live in `src/components/ui/`.
- Shared primitives: `Button`, `NavItem`, `SelectableCard`, `ListRow`, `Disclosure`,
  `Card`, `MarketplaceCard` (every Marketplace and Add-ons item), `MarketplaceDetails`, `Field` (with `valueText`), `Input`, `Textarea`, `Checkbox`, `Slider`,
  `RangeHandle`, `Select`, `SelectOption`, `SelectGroup`, `Tabs`, `OnOffButton`, `Modal`,
  `ConfirmDialog`, `DiscardDialog`, `ActionMenu`, `ActionMenuItem`, `Notice`, `Toast`,
  `Badge`, `StatusText`, `EmptyState`, `SectionHeader`, `ProfilePicker`, `MetricGrid`,
  `MetricTile`, `KeyValueList`, `DataTable`, `Meter`, `DirtyFormFooter`, and
  `useDraftSettings`. Native form controls, buttons, and `<details>` belong only
  inside shared primitives. Never use `variant="unstyled"`, inline `<style>`, or
  clickable `<div>`/`<span>`.
- Design tokens live in `tools/ui/tokens.json`. Run
  `node tools/ui/generate-tokens.mjs --write` after token edits and
  `node tools/ui/generate-tokens.mjs --check` in CI. Never hardcode hex/`rgb()`/`rgba()`
  in TSX or `styles.css`. Keep all visible text at least `14px`, weights in
  `400/500/600/700`, radii on `--radius-*` / `--control-radius`, and breakpoints in
  `1280px`, `1080px`, `880px`, `640px`.
- Installed themes replace color tokens at run time, and are checked against `contrast` in `tokens.json`. Add a pair there when text or an outline uses a new combination. A new color token also becomes available to themes.
- Button look: `.button` in `styles.css` is a raised key (solid face, darker edge below, pressed in while On),
  after VoxPassport's `RaisedButton`. A variant sets only `--button-fill`, `--button-line` and `--button-ink`.
  `NavItem` is the same key. Every page shares one color, and only the pressed-in shape and white light mark the open one.
  Bare icon buttons, workspace tabs and inline links stay flat.
- Button semantics:
  - Remove and delete buttons use `danger`. Dismissing a message or closing something does not.
  - `primary` / `secondary` / `ghost` / `danger` / `dismiss` express action priority only.
  - Start/stop and on/off controls use `active` with the actual current state: navy Off,
    green On. Never pass `active` to `Stop`, `Mute`, or `Revoke`.
  - Disabled controls use the soft muted-blue disabled tokens (distinct from navy Off
    and green On, passing WCAG text ≥ 4.5:1 and border ≥ 3:1).
- Navbar / topbar actions contain ONLY the media player button, the notification bell (`NotificationCenter`), the theme toggle and, to its right, the Xbox
  account menu (`ProfileMenu`). Do not add `Stop All`,
  `Player Home`, `Beta`, runtime badges, status tags, or activity lights there.
  `Stop All` lives in Dashboard Controls (when active), the native recovery screen, and global `F9`.
- Notifications: anything that pops up goes through `NotificationCenter.tsx`. Report a failed action with `reportError`,
  add a waiting update to `standing` in `App.tsx`, and post everything else to the host's `StudioNotifications`.
  Do not add another banner or fixed-position message. Inline `Notice` stays for guidance about the control beside it.
- Copy glossary: `Controller profile` (not "setup"), `Dashboard`, `Capture`, `Audio & Captions` (the page with live voice, speech, sounds, voice commands and captions; its name lives in `src/pageNames.ts`), `Model Training`,
  `Add-ons` (the page of installed add-ons; never "plugins" in visible text), `Marketplace`, `Settings`, `Stop All`, `Source`. Use sentence case and plain English.
- Keep `Disclosure` single-level (zero nested `<details>`). Prefer `StatusText` over
  persistent `Notice` banners, and reserve `Badge` for short status/selection chips.
- Verification:
  - Component gallery (dev only): `http://127.0.0.1:5197/?surface=gallery`
  - Unit & guardrail tests: `src/ui-guardrails.test.ts` (`vitest run`)
  - E2E accessibility & layout audit: `e2e/ui-audit.spec.ts` (`playwright test`)
