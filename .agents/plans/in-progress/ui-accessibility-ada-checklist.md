# AccessRelay Studio — UI accessibility and ADA compliance review

Planning only · 2026-12-31 · All work remains open.

Related plans · [Other workstream](accessibility-features-checklist.md) · [Marketplace counterpart](https://github.com/tuckthomas/accessrelay-marketplace/blob/main/.agents/plans/in-progress/ui-accessibility-ada-checklist.md)

Phase 1 covers the React editor, WebView2 boundary, WinUI shell and native player. The companion Marketplace plan covers add-on content and themes.

## Establish the baseline

- [ ] Reconcile unresolved device checks in [the prior roadmap](../completed/accessibility-platform-roadmap.md) and [switch acceptance notes](../../../docs/controller/assistive-input.md). Preserve existing narration, forced-color, reduced-motion and keyboard recovery coverage.
- [ ] Inventory setup, first launch, Dashboard, Controls, profile editing, script authoring, Voice, captions, capture, Marketplace installation, settings, diagnostics, recovery, tray, overlays and detached windows.
- [ ] Prioritize the documented switch-scanning gap in the native Remote Play window. Test opening controls, volume, captions, fullscreen, reconnect, Stop All and return to the editor without a keyboard. Check F9, F10, F11 and Escape separately.
- [ ] Trace focus and Windows UI Automation names across WinUI and WebView2 during loading, page changes, plugin failures and recovery. Confirm that hidden or failed content leaves the navigation order.

## Standards and evidence

- [ ] Inventory user journeys, assign a reviewer and map applicable [WCAG 2.2 A and AA criteria](https://www.w3.org/TR/WCAG22/) to each surface. Apply [WCAG2ICT](https://www.w3.org/TR/wcag2ict/) to desktop behavior and the [Xbox Accessibility Guidelines](https://learn.microsoft.com/gaming/accessibility/guidelines) to gaming workflows.
- [ ] Review ADA applicability by product, distribution channel and customer with qualified counsel. Track Section 508 and EN 301 549 separately for procurement and applicable markets. Document scope and rationale for exclusions.
- [ ] Record criterion, version, environment, reproduction steps, expected and observed behavior, user impact, owner, fix, retest and residual barriers. Distinguish automated, manual, assistive technology and player evidence. Reserve legal conclusions for qualified review.

## Interaction checklist for every surface

- [ ] Complete each journey independently by keyboard, controller and single switch. Repeat with two switches. Provide alternatives to dragging, hover, timed responses, simultaneous presses and precision pointing.
- [ ] Verify names, roles, values, descriptions, landmarks, headings, grouping, selected states, tooltip access, instructions and error recovery with Narrator and NVDA.
- [ ] Check logical focus order, visible unobscured focus, dialog containment, Escape, focus restoration, tab navigation, scan order and absence of keyboard traps. Keep Stop All reachable during failures.
- [ ] Announce meaningful status changes once. Suppress repeated telemetry, avoid duplicate narration and prevent focus theft or layout shifts during updates.
- [ ] Check light, dark, custom and forced colors. Require text contrast of 4.5:1 for ordinary text and 3:1 for large text, with 3:1 for applicable non-text indicators. Pair color with text, shape or sound.
- [ ] Check 200% text enlargement, Windows scaling, narrow layouts and applicable 320 CSS pixel reflow. Verify minimum 24 × 24 CSS pixel targets or documented WCAG exceptions. Test reduced motion, flashing, pause and timeout controls.
- [ ] Test with disabled players using their own devices. Record blocked tasks separately from usability friction and verify corrections on the affected setup.

## Agent skills and MCP evaluation

- [ ] Pilot [Community Access](https://github.com/Community-Access/accessibility-agents) across Codex, Antigravity and other supported clients. Compare [Microsoft HVE Core](https://github.com/microsoft/hve-core/blob/main/docs/reference/skills/accessibility.md) for coverage and runtime review. Evaluate [a11y Agent Skills](https://github.com/smukh/a11y-agent-skills) for CLI, MCP and CI overlap.
- [ ] Evaluate [Playwright MCP](https://github.com/microsoft/playwright-mcp) for interactive browser review and [FlaUI MCP and skill](https://github.com/shanselman/FlaUI-MCP) for native UI Automation snapshots and input. Inspect native results with Accessibility Insights for Windows.
- [ ] Evaluate [NVDA Auditor MCP](https://github.com/weAAAre/a11y-agents-kit/tree/main/packages/mcp-nvda-auditor) on supported web flows. Verify actual WebView2 and native announcements separately. Compare optional [paid Deque Axe MCP](https://github.com/dequelabs/axe-mcp-server-public) against local axe-core coverage.
- [ ] Review licenses, permissions, hooks, outbound data and supported versions before adoption. Use isolated fixtures and test accounts. Keep live sessions and private recordings outside agent tests.
- [ ] Design `.agents/skills/accessrelay-accessibility/SKILL.md` with references for WCAG AA, Windows UI Automation, Xbox guidance, switch navigation, screen readers and Marketplace requirements. Specify review triggers, evidence format and ownership.
- [ ] Specify future audit entry points `audit-react.mjs`, `audit-native.ps1`, `audit-themes.mjs` and `audit-plugins.mjs`. Share the contract with Marketplace and assign theme and package checks there.

## Regression coverage and exit criteria

- [ ] Extend Vitest and Testing Library checks for shared primitives. Add [axe-core to Playwright](https://playwright.dev/docs/accessibility-testing) alongside `ui-audit.spec.ts` and `recovery-accessibility.spec.ts`. Exercise expanded menus, validation errors, loading, empty states and recovery.
- [ ] Verify shared design tokens in `tools/ui/tokens.json`, generated CSS, XAML and diagnostic HTML. Compare narrow 1000 × 800, gallery, high DPI, custom themes and forced-color screenshots.
- [ ] Run native tests on an interactive Windows test machine with real switch hardware. Disconnect while held, reconnect and verify neutral output and no accidental activation. Confirm emergency stop works when the web layer fails.
- [ ] Define GitHub Actions checks for new violations, publish sanitized evidence and track pre-existing findings with owners and review dates. Record untested native or manual criteria as pending.
- [ ] Close the review only after blocked journeys are resolved, relevant tests pass and remaining limitations and legal review outcomes are documented.

## Additional acceptance journeys from the source review

Baseline [Studio 35a1fa5](https://github.com/tuckthomas/accessrelay-studio/tree/35a1fa52545bea51d74388bc64de1572bd635cf9). These are checks to perform, not verified runtime failures.

- [ ] **Independent startup** — With a clean user profile and narration initially off, reach accessibility settings, enable scanning, select a voice and recover from a missing voice pack. Repeat with saved preferences, failed web startup and the optional native Home path. Provide a reachable reset for unusable scan settings.
- [ ] **Switch-only text entry** — [The scanner](../../../src/AccessRelayStudio/DesktopUi/src/switch-scanner.ts) has special editing for choices, ranges and numbers. Extend [switch-navigation tests](../../../src/AccessRelayStudio/DesktopUi/e2e/switch-navigation.spec.ts) to create and rename a profile, correct text, search, edit multiline content and choose a file using an accessible keyboard or equivalent. Verify cancel, undo and focus return from native pickers.
- [ ] **Switch enrollment** — In AlternativeInputs.tsx, test the ten-second detection window with a slow scanner. Provide a reachable extension or retry without losing assignments. Test duplicate keys, cancellation, delayed input, editor/game focus changes and recovery when the only switch disconnects.
- [ ] **External window overlays** — In [Capture and Remote Play](../../../docs/remote-play/xbox-remote-play.md), provide a non-drag route to move, reset, hide and reopen the add-on button. Check keyboard and switch access, click-through outlines, focus return, display scaling and recovery after the source window closes or moves between monitors.
- [ ] **Announcements and timeouts** — Exercise NotificationCenter.tsx with expiring, standing, quiet, replaced and withdrawn notices. Verify focus and hover pause, switch access to missed messages, actionable error recovery and a single announcement across Studio narration, live regions and native speech. Keep Stop All in the established recovery, Dashboard and F9 paths.
- [ ] **Private speech** — Test narration.ts exclusions for passwords, hidden, inert, editable and opted-out content. Check sign-in, clipboard actions and device codes for accidental speech or logs. Preserve accessible field names, paste and credential-manager support.
- [ ] **Caption management** — Test final versus interim announcement behavior, reading while new lines arrive, filtered copy versus finalized export, speaker rename or merge, voiceprint deletion and session clearing. Check long names, right-to-left text, mixed scripts and zoom without covering controls.
- [ ] **Shared UI semantics** — In ui.tsx test Field with direct and nested controls, unique label associations, descriptions, Toggle state and disabled reasons. Check active and inactive states without color. Apply Studio's stricter disabled-token targets of 4.5:1 text and 3:1 borders separately from WCAG exceptions.
- [ ] **Evidence and reporting** — Extend the gallery and page audits to interrupted navigation and dynamically opened workspace tabs. Record actual text zoom separately from device pixel ratio. Publish an accessible issue-reporting route, tested versions, known barriers and workarounds. Retest after shared UI changes.
