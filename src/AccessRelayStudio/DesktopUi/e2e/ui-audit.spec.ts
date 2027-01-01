import { expect, test, type Page } from '@playwright/test';

async function waitPageReady(page: Page) {
  await page.waitForSelector('main.app-main', { timeout: 10000 });
  await page.waitForFunction(
    () => document.querySelector('main.app-main')?.getAttribute('aria-busy') !== 'true',
    null,
    { timeout: 10000 },
  ).catch(() => {});
  // Pages load on demand. The audit reports a missing heading if it never appears.
  await page.locator('main.app-main h1').first().waitFor({ timeout: 10000 }).catch(() => {});
  await page.waitForTimeout(150);
}

async function auditCurrentView(page: Page, label: string) {
  const issues = await page.evaluate(() => {
    const problems: string[] = [];
    const main = document.querySelector('main.app-main');
    if (!main) {
      problems.push('Missing main.app-main');
      return problems;
    }

    if (main.scrollWidth > main.clientWidth + 2) {
      problems.push(`Horizontal overflow: scrollWidth=${main.scrollWidth} > clientWidth=${main.clientWidth}`);
    }

    const isVisible = (el: Element) => {
      if (el.closest('.sr-only, [hidden], [aria-hidden="true"]')) return false;
      const cs = getComputedStyle(el);
      if (cs.display === 'none' || cs.visibility === 'hidden') return false;
      const rect = el.getBoundingClientRect();
      return rect.width > 0 && rect.height > 0;
    };

    // Single h1 and no skipped heading levels
    const headings = [...main.querySelectorAll('h1,h2,h3,h4,h5,h6')].filter(isVisible);
    const h1Count = headings.filter(h => h.tagName === 'H1').length;
    if (h1Count !== 1) problems.push(`Expected 1 visible h1, found ${h1Count}`);
    let lastLevel = 0;
    for (const h of headings) {
      const level = Number(h.tagName[1]);
      if (lastLevel > 0 && level > lastLevel + 1) {
        problems.push(`Skipped heading level: h${lastLevel} -> h${level} ("${h.textContent?.trim()}")`);
      }
      lastLevel = level;
    }

    // Zero nested <details>
    const nestedDetails = main.querySelectorAll('details details').length;
    if (nestedDetails > 0) problems.push(`Found ${nestedDetails} nested <details> elements`);

    // Topbar cleanliness
    const topbarActions = document.querySelector('.topbar-actions');
    if (!topbarActions) {
      problems.push('Missing .topbar-actions');
    } else {
      const topButtons = [...topbarActions.querySelectorAll('button')].filter(isVisible);
      const gallery = new URLSearchParams(location.search).get('surface') === 'gallery';
      const expected = gallery ? 1 : 5;
      if (topButtons.length !== expected || !topbarActions.querySelector('.theme-toggle') ||
          (!gallery && !topbarActions.querySelector('.sound-toggle'))) {
        problems.push(`Expected ${gallery ? 'only the theme toggle' : 'the media player, sound, notifications, theme and Xbox account controls'} in the topbar, found ${topButtons.length} buttons`);
      }
      if (topbarActions.querySelector('.badge')) {
        problems.push('Found .badge inside .topbar-actions');
      }
      const topText = topbarActions.textContent ?? '';
      if (/stop all|player home/i.test(topText)) {
        problems.push(`Forbidden topbar text: "${topText.trim()}"`);
      }
    }

    // Minimum font size >= 14px for visible leaf text
    for (const el of main.querySelectorAll('*')) {
      if (['SCRIPT', 'STYLE', 'SVG', 'PATH', 'CIRCLE', 'RECT', 'LINE', 'POLYGON', 'POLYLINE'].includes(el.tagName)) continue;
      if (el.closest('svg')) continue;
      const hasDirectText = [...el.childNodes].some(n => n.nodeType === 3 && n.textContent?.trim());
      if (!hasDirectText) continue;
      if (!isVisible(el)) continue;
      const fs = parseFloat(getComputedStyle(el).fontSize);
      if (fs < 14) {
        problems.push(`Font size ${fs}px < 14px on <${el.tagName.toLowerCase()} class="${el.className}">: "${el.textContent?.trim().slice(0, 40)}"`);
      }
    }

    // Interactive target sizes & accessible names / WCAG 2.5.3 label-in-name
    const controls = [...main.querySelectorAll('button, input, select, textarea, [role="tab"], summary')].filter(isVisible);
    for (const el of controls) {
      const rect = el.getBoundingClientRect();
      if (el.matches('input[type="checkbox"], input[type="radio"], .range-handle')) continue;
      const isInfoTip = el.matches('.info-tip-trigger');
      const minH = isInfoTip ? 28 : 40;
      if (rect.height + 0.5 < minH && !(el.matches('input[type="range"]') && rect.height >= 32)) {
        problems.push(`Target height ${rect.height.toFixed(1)}px < ${minH}px on <${el.tagName.toLowerCase()} class="${el.className}"> ("${(el.getAttribute('aria-label') || el.textContent || '').trim().slice(0, 35)}")`);
      }
      if (el.matches('button, [role="tab"], summary')) {
        const ariaLabel = el.getAttribute('aria-label')?.trim() ?? '';
        const visibleParts: string[] = [];
        const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT, {
          acceptNode: node => {
            const parent = node.parentElement;
            if (!parent || parent.closest('[aria-hidden="true"], .sr-only')) return NodeFilter.FILTER_REJECT;
            return NodeFilter.FILTER_ACCEPT;
          },
        });
        while (walker.nextNode()) visibleParts.push(walker.currentNode.textContent ?? '');
        const visibleText = visibleParts.join(' ').replace(/\s+/g, ' ').trim();
        const accessibleName = ariaLabel || visibleText;
        if (!accessibleName) {
          problems.push(`Interactive control missing accessible name: <${el.tagName.toLowerCase()} class="${el.className}">`);
        }
        const normalize = (s: string) => s.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, ' ').trim();
        if (ariaLabel && visibleText && !el.matches('[role="combobox"]') && !normalize(ariaLabel).includes(normalize(visibleText))) {
          problems.push(`WCAG 2.5.3 mismatch: visible="${visibleText}" not inside aria-label="${ariaLabel}"`);
        }
      }
    }

    // Systemic layout parity checks at desktop widths
    if (window.innerWidth >= 1100) {
      const gridSelector = '.split-grid, .device-readout, .voice-workbench, .session-list';
      for (const grid of main.querySelectorAll(gridSelector)) {
        if (!isVisible(grid)) continue;
        const cards = [...grid.children].filter(child => child.matches('.card, .session-item') && isVisible(child));
        if (cards.length >= 2) {
          const rects = cards.map(c => c.getBoundingClientRect());
          for (let i = 1; i < rects.length; i++) {
            if (Math.abs(rects[i].top - rects[0].top) <= 4) {
              const delta = Math.abs(rects[i].height - rects[0].height);
              if (delta > 2) {
                problems.push(`Side-by-side card height mismatch (${rects[0].height.toFixed(1)}px vs ${rects[i].height.toFixed(1)}px) in ${grid.className}`);
              }
            }
          }
        }
      }

      // Stacked 2-column grid axis alignment (e.g. .device-readout + .split-grid, or multiple .split-grid)
      const twoColParents = new Set<Element>();
      for (const grid of main.querySelectorAll('.device-readout, .split-grid')) {
        if (isVisible(grid) && grid.parentElement) twoColParents.add(grid.parentElement);
      }
      for (const parent of twoColParents) {
        const rows = [...parent.children]
          .filter(el => el.matches('.device-readout, .split-grid') && isVisible(el))
          .map(el => [...el.children].filter(c => c.matches('.card') && isVisible(c)).map(c => c.getBoundingClientRect()))
          .filter(rects => rects.length === 2 && Math.abs(rects[0].top - rects[1].top) <= 4);
        if (rows.length >= 2) {
          const base = rows[0];
          for (let i = 1; i < rows.length; i++) {
            if (Math.abs(rows[i][0].width - base[0].width) > 2) {
              problems.push(`Stacked 2-col grid left width mismatch: ${base[0].width.toFixed(1)}px vs ${rows[i][0].width.toFixed(1)}px`);
            }
            if (Math.abs(rows[i][1].left - base[1].left) > 2) {
              problems.push(`Stacked 2-col grid right axis mismatch: ${base[1].left.toFixed(1)}px vs ${rows[i][1].left.toFixed(1)}px`);
            }
          }
        }
      }
    }

    // Top-level .ui-disclosure surface parity with top-level .card
    const topCards = [...main.querySelectorAll('.card')].filter(el => !el.closest('.card .card, .modal') && isVisible(el));
    const topDisclosures = [...main.querySelectorAll('.ui-disclosure')].filter(el => !el.closest('.card, .modal') && isVisible(el));
    if (topCards.length > 0 && topDisclosures.length > 0) {
      const cardStyle = getComputedStyle(topCards[0]);
      for (const d of topDisclosures) {
        const ds = getComputedStyle(d);
        if (ds.backgroundColor !== cardStyle.backgroundColor) {
          problems.push(`Top-level disclosure bg (${ds.backgroundColor}) !== card bg (${cardStyle.backgroundColor}): "${d.querySelector('summary')?.textContent?.trim()}"`);
        }
        if (ds.borderRadius !== cardStyle.borderRadius) {
          problems.push(`Top-level disclosure radius (${ds.borderRadius}) !== card radius (${cardStyle.borderRadius}): "${d.querySelector('summary')?.textContent?.trim()}"`);
        }
      }
    }

    return problems;
  });

  expect(issues, `[${label}] UI audit failed:\n${issues.join('\n')}`).toEqual([]);
}

test('notification settings preview all nine positions and preserve the saved choice', async ({ page }) => {
  await page.goto('/');
  await waitPageReady(page);
  await page.getByRole('button', { name: /^Notifications/ }).click();
  await page.getByRole('button', { name: 'Notification settings' }).click();
  const anchors = page.getByRole('group', { name: 'Notification position' }).getByRole('button');
  await expect(anchors).toHaveCount(9);
  await auditCurrentView(page, 'notification settings');
  const viewport = page.locator('.overlay-viewport');
  const sample = viewport.getByText('Recording saved');
  for (let i = 0; i < 9; i++) {
    await anchors.nth(i).click();
    await expect(anchors.nth(i)).toHaveAttribute('aria-pressed', 'true');
    const area = (await viewport.boundingBox())!;
    const box = (await sample.boundingBox())!;
    const x = box.x - area.x, y = box.y - area.y;
    expect(x).toBeCloseTo([14, (area.width - box.width) / 2, area.width - box.width - 14][i % 3], 0);
    expect(y).toBeCloseTo([16, (area.height - box.height) / 2, area.height - box.height - 16][Math.floor(i / 3)], 0);
  }
  await page.getByRole('slider', { name: 'Text size' }).fill('26');
  await page.getByRole('slider', { name: 'Background transparency' }).fill('100');
  await page.getByRole('button', { name: 'Save overlay' }).click();
  await expect(page.getByText('All changes saved')).toBeVisible();
  await page.getByRole('tab', { name: 'General', exact: true }).click();
  await page.getByRole('tab', { name: 'Notifications', exact: true }).click();
  await expect(sample).toHaveCSS('font-size', '26px');
  await expect(page.getByRole('slider', { name: 'Background transparency' })).toHaveValue('100');
  await expect(anchors.last()).toHaveAttribute('aria-pressed', 'true');
  await page.setViewportSize({ width: 1000, height: 800 });
  await auditCurrentView(page, 'narrow notification settings');
});

test('audits the built-in live captions controls at desktop and narrow widths', async ({ page }) => {
  await page.goto('/');
  await page.getByRole('button', { name: 'Audio & Captions', exact: true }).click();
  await page.getByRole('tab', { name: 'Live Captions', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Live captions', exact: true })).toBeVisible();
  const tabs = page.getByRole('tablist', { name: 'Caption controls' }).getByRole('tab');
  await expect(tabs).toHaveCount(5);
  for (const width of [1440, 1000]) {
    await page.setViewportSize({ width, height: 800 });
    for (let index = 0; index < 5; index++) {
      await tabs.nth(index).click();
      await auditCurrentView(page, 'captions ' + width + ' tab ' + index);
    }
  }
});

test('audits all Studio pages and tabs in light mode (1440x900)', async ({ page }) => {
  const errors: string[] = [];
  page.on('console', msg => { if (msg.type() === 'error') errors.push(msg.text()); });
  page.on('pageerror', err => errors.push(String(err)));

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await waitPageReady(page);

  const navPages = ['Dashboard', 'Controls', 'Capture', 'Audio & Captions', 'Add-ons', 'Marketplace', 'Settings'];
  for (const name of navPages) {
    await page.getByRole('button', { name, exact: true }).click();
    await waitPageReady(page);
    await auditCurrentView(page, `light:${name}`);

    const tablist = page.locator('main.app-main [role="tablist"]').first();
    const tabCount = await tablist.locator('[role="tab"]').count();
    for (let i = 1; i < tabCount; i++) {
      const tab = tablist.locator('[role="tab"]').nth(i);
      const tabName = (await tab.textContent())?.trim() || `tab-${i}`;
      await tab.click();
      await waitPageReady(page);
      await auditCurrentView(page, `light:${name}:${tabName}`);
    }
  }

  // Design gallery (dev-only)
  await page.goto('/?surface=gallery');
  await waitPageReady(page);
  await auditCurrentView(page, 'light:gallery:buttons');
  const galleryTabs = await page.locator('main.app-main [role="tab"]').count();
  for (let i = 1; i < galleryTabs; i++) {
    const tab = page.locator('main.app-main [role="tab"]').nth(i);
    const tabName = (await tab.textContent())?.trim() || `tab-${i}`;
    await tab.click();
    await waitPageReady(page);
    await auditCurrentView(page, `light:gallery:${tabName}`);
  }

  expect(errors, `Console/page errors: ${errors.join('; ')}`).toEqual([]);
});

test('audits key pages and gallery in dark mode (1440x900)', async ({ page }) => {
  const errors: string[] = [];
  page.on('console', msg => { if (msg.type() === 'error') errors.push(msg.text()); });
  page.on('pageerror', err => errors.push(String(err)));

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await waitPageReady(page);
  await page.getByRole('button', { name: 'Switch to dark mode' }).click();
  await waitPageReady(page);

  for (const name of ['Dashboard', 'Controls', 'Audio & Captions', 'Library', 'Add-ons', 'Marketplace']) {
    await page.getByRole('button', { name, exact: true }).click();
    await waitPageReady(page);
    await auditCurrentView(page, `dark:${name}`);
  }

  await page.goto('/?surface=gallery');
  await waitPageReady(page);
  await auditCurrentView(page, 'dark:gallery');
  expect(errors).toEqual([]);
});

test('audits narrow viewport (1000x800) with zero overflow', async ({ page }) => {
  const errors: string[] = [];
  page.on('console', msg => { if (msg.type() === 'error') errors.push(msg.text()); });
  page.on('pageerror', err => errors.push(String(err)));

  await page.setViewportSize({ width: 1000, height: 800 });
  await page.goto('/');
  await waitPageReady(page);

  for (const name of ['Dashboard', 'Controls', 'Audio & Captions', 'Library', 'Add-ons', 'Marketplace']) {
    await page.getByRole('button', { name, exact: true }).click();
    await waitPageReady(page);
    await auditCurrentView(page, `narrow:${name}`);
  }

  await page.goto('/?surface=gallery');
  await waitPageReady(page);
  await auditCurrentView(page, 'narrow:gallery');
  expect(errors).toEqual([]);
});

test('audits forced-colors mode on Dashboard, Audio & Captions, and gallery', async ({ page }) => {
  const errors: string[] = [];
  page.on('console', msg => { if (msg.type() === 'error') errors.push(msg.text()); });
  page.on('pageerror', err => errors.push(String(err)));

  await page.emulateMedia({ forcedColors: 'active' });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await waitPageReady(page);
  await auditCurrentView(page, 'forced:Dashboard');

  await page.getByRole('button', { name: 'Audio & Captions', exact: true }).click();
  await waitPageReady(page);
  await auditCurrentView(page, 'forced:Audio & Captions');

  await page.goto('/?surface=gallery');
  await waitPageReady(page);
  await auditCurrentView(page, 'forced:gallery');
  expect(errors).toEqual([]);
});

test('audits mixed Dashboard Controls states and populated Marketplace cards', async ({ page }) => {
  const errors: string[] = [];
  page.on('console', msg => { if (msg.type() === 'error') errors.push(msg.text()); });
  page.on('pageerror', err => errors.push(String(err)));

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await waitPageReady(page);
  expect(await page.getByRole('button', { name: 'Stop All' }).count(), 'Idle Dashboard must hide Stop All').toBe(0);

  await page.evaluate(async () => {
    const { previewState, desktop } = await import('/src/api.ts');
    previewState.controller.status = { ...previewState.controller.status, connected: false, outputActive: false };
    previewState.vision.status = {
      ...previewState.vision.status,
      session: { running: false },
      xbox: { direct: true, signedIn: true, hasSavedConsole: true, connected: false, discovering: false },
    };
    previewState.voice.prepared = false;
    previewState.voice.status = { ...previewState.voice.status, isRunning: false };
    await desktop.command('app.page', { page: 'dashboard' });
  });
  await waitPageReady(page);
  expect(await page.getByRole('button', { name: 'Stop All' }).count(), 'Idle saved Xbox Dashboard must hide Stop All').toBe(0);
  await expect(page.getByRole('button', { name: 'Capture: Play' })).toBeEnabled();

  await page.evaluate(async () => {
    const { previewState, desktop } = await import('/src/api.ts');
    // Controller = Setup (enabled), Capture = On (green), Voice = Setup (enabled)
    previewState.controller.status = { ...previewState.controller.status, connected: false, outputActive: false };
    previewState.vision.status = { ...previewState.vision.status, session: { running: true } };
    previewState.voice.prepared = true;
    previewState.voice.devices = { ...previewState.voice.devices, microphones: [] };
    previewState.voice.status = { ...previewState.voice.status, isRunning: false };
    await desktop.command('app.page', { page: 'dashboard' });
  });
  await waitPageReady(page);
  const voiceSetup = page.getByRole('button', { name: 'Audio & Captions: Setup' });
  await expect(voiceSetup).toBeEnabled();
  await voiceSetup.click();
  await waitPageReady(page);
  await expect(page.getByRole('heading', { name: 'Audio & Captions', exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Dashboard', exact: true }).click();
  await waitPageReady(page);

  await page.evaluate(async () => {
    const { previewState, desktop } = await import('/src/api.ts');
    // Controller = Setup (enabled), Capture = On (green), Voice = Off (enabled navy)
    previewState.controller.status = { ...previewState.controller.status, connected: false, outputActive: false };
    previewState.vision.status = { ...previewState.vision.status, session: { running: true } };
    previewState.voice.prepared = false;
    previewState.voice.status = { ...previewState.voice.status, isRunning: false };
    previewState.marketplace = {
      loaded: true,
      entries: [
        {
          id: 'example-game',
          name: 'Example Game',
          description: 'Example profiles, input assistance, visual feedback and guided training for a sample game.',
          author: 'AccessRelay',
          version: '2.1.20',
          installedVersion: '2.1.20',
          kind: 'training-plugin',
          gameId: 'example-game',
          license: '0BSD',
          tags: ['example-game'],
          installed: true,
          nativeCode: true,
          trainingPluginId: 'example-game',
          coverUrl: 'data:image/svg+xml,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" width="640" height="360"><rect width="640" height="360" fill="#173b54"/></svg>'),
        },
        {
          id: 'sample-script',
          name: 'Adaptive trigger script',
          description: 'Optional Lua script for smoother trigger curves.',
          author: 'Community',
          version: '1.0.0',
          kind: 'script',
          license: '0BSD',
          tags: ['controller'],
          installed: false,
        },
      ],
    };
    await desktop.command('app.page', { page: 'dashboard' });
  });
  await waitPageReady(page);
  await auditCurrentView(page, 'light:Dashboard:mixed');
  await expect(page.getByRole('button', { name: 'Stop All', exact: true })).toBeVisible();

  const dashboardCheck = await page.evaluate(() => {
    const heroCount = document.querySelectorAll('.workspace-hero').length;
    const duplicateToolsCount = document.querySelectorAll('.workspace-tools, .tool-card').length;
    const sessionItems = [...document.querySelectorAll<HTMLElement>('.session-item')].map(el => {
      const r = el.getBoundingClientRect();
      return { width: r.width, bottom: r.bottom };
    });
    const powerButtons = [...document.querySelectorAll<HTMLButtonElement>('.session-power')];
    const powerRects = powerButtons.map(b => {
      const r = b.getBoundingClientRect();
      const pressed = new DOMMatrix(getComputedStyle(b).transform).m42; // An On button sits pressed in.
      return { width: r.width, bottom: r.bottom - pressed };
    });
    const controlsRect = document.querySelector('.dashboard-controls')?.getBoundingClientRect() ?? null;
    const resourcesRect = document.querySelector('.dashboard-resources')?.getBoundingClientRect() ?? null;
    const offColors = powerButtons
      .filter(b => b.textContent?.trim() === 'Off')
      .map(b => getComputedStyle(b).backgroundColor);
    const disabledLabels = powerButtons
      .filter(b => b.disabled)
      .map(b => b.textContent?.trim());
    const navWidths = [...document.querySelectorAll<HTMLElement>('.sidebar .nav-item')]
      .map(el => ({ label: el.textContent?.trim(), w: el.getBoundingClientRect().width }));
    return {
      heroCount,
      duplicateToolsCount,
      sessionItems,
      powerRects,
      controlsRect: controlsRect ? { left: controlsRect.left, right: controlsRect.right } : null,
      resourcesRect: resourcesRect ? { left: resourcesRect.left, right: resourcesRect.right } : null,
      offColors,
      disabledLabels,
      navWidths,
    };
  });

  expect(dashboardCheck.heroCount, 'Oversized hero must be removed').toBe(0);
  expect(dashboardCheck.duplicateToolsCount, 'Duplicate tool cards must be removed').toBe(0);
  expect(dashboardCheck.sessionItems).toHaveLength(3);
  expect(dashboardCheck.powerRects).toHaveLength(3);
  for (const item of dashboardCheck.sessionItems) {
    expect(Math.abs(item.width - dashboardCheck.sessionItems[0].width), 'All Controls tiles must have equal width').toBeLessThanOrEqual(2);
    expect(Math.abs(item.bottom - dashboardCheck.sessionItems[0].bottom), 'All Controls tiles must share bottom edge').toBeLessThanOrEqual(2);
  }
  for (const rect of dashboardCheck.powerRects) {
    expect(Math.abs(rect.width - dashboardCheck.powerRects[0].width), 'All Controls action buttons must have equal width').toBeLessThanOrEqual(2);
    expect(Math.abs(rect.bottom - dashboardCheck.powerRects[0].bottom), 'All Controls action buttons must share bottom edge').toBeLessThanOrEqual(2);
  }
  expect(dashboardCheck.controlsRect).not.toBeNull();
  expect(dashboardCheck.resourcesRect).not.toBeNull();
  expect(Math.abs(dashboardCheck.controlsRect!.left - dashboardCheck.resourcesRect!.left), 'Outer cards must align left').toBeLessThanOrEqual(1);
  expect(Math.abs(dashboardCheck.controlsRect!.right - dashboardCheck.resourcesRect!.right), 'Outer cards must align right').toBeLessThanOrEqual(1);
  await expect(page.getByRole('button', { name: 'Controls: Setup', exact: true })).toBeEnabled();
  expect(new Set(dashboardCheck.offColors).size, 'All Off buttons must share one color').toBeLessThanOrEqual(1);
  expect(dashboardCheck.offColors.length).toBeGreaterThanOrEqual(1);
  expect(dashboardCheck.disabledLabels).toEqual([]);
  const firstW = dashboardCheck.navWidths[0].w;
  for (const item of dashboardCheck.navWidths) {
    expect(Math.abs(item.w - firstW), `Sidebar nav width mismatch on ${item.label}`).toBeLessThanOrEqual(1);
  }

  for (const theme of ['light', 'dark'] as const) {
    if (theme === 'dark') {
      await page.getByRole('button', { name: 'Switch to dark mode' }).click();
      await waitPageReady(page);
    }
    await page.getByRole('button', { name: 'Marketplace', exact: true }).click();
    await waitPageReady(page);
    await auditCurrentView(page, `${theme}:Marketplace:populated`);

    const cardCheck = await page.evaluate(() => {
      const main = document.querySelector('main.app-main')!;
      const text = main.textContent ?? '';
      const detailsCount = main.querySelectorAll('details').length;
      const metaRow = main.querySelector('.marketplace-card-meta');
      const metaText = metaRow?.querySelector('span');
      const sourceBtn = metaRow?.querySelector('.marketplace-card-source');
      const card = main.querySelector('.marketplace-card');
      const footer = main.querySelector('.marketplace-card-actions');
      const midY = (el: Element | null | undefined) => {
        if (!el) return null;
        const r = el.getBoundingClientRect();
        return r.top + r.height / 2;
      };
      const metaMid = midY(metaText);
      const srcMid = midY(sourceBtn);
      return {
        hasPluginRuntime: /Plugin runtime/i.test(text),
        hasVisionAddonLabel: /\bVision add-on\b/i.test(text),
        detailsCount,
        rowAlignmentDelta: metaMid !== null && srcMid !== null ? Math.abs(metaMid - srcMid) : null,
        cardBg: card ? getComputedStyle(card).backgroundColor : null,
        footerBg: footer ? getComputedStyle(footer).backgroundColor : null,
      };
    });

    expect(cardCheck.hasPluginRuntime, 'Plugin runtime clutter must be removed').toBe(false);
    expect(cardCheck.hasVisionAddonLabel, 'Vision add-on tag must be removed').toBe(false);
    expect(cardCheck.detailsCount, 'Marketplace cards should have zero <details> boxes').toBe(0);
    expect(cardCheck.rowAlignmentDelta, 'Meta text and Source button must align vertically').not.toBeNull();
    expect(cardCheck.rowAlignmentDelta!).toBeLessThanOrEqual(4);
    expect(cardCheck.footerBg === 'rgba(0, 0, 0, 0)' || cardCheck.footerBg === cardCheck.cardBg,
      `Footer background (${cardCheck.footerBg}) should match card (${cardCheck.cardBg})`).toBe(true);
  }

  expect(errors).toEqual([]);
});

test('audits the voice models category at desktop and narrow widths', async ({ page }) => {
  await page.goto('/');
  await waitPageReady(page);
  for (const theme of ['light', 'dark'] as const) {
    if (theme === 'dark') await page.getByRole('button', { name: 'Switch to dark mode' }).click();
    for (const width of [1440, 760]) {
      await page.setViewportSize({ width, height: 930 });
      await page.getByRole('button', { name: 'Dashboard', exact: true }).click();
      await page.getByRole('button', { name: 'Marketplace', exact: true }).click();
      await page.getByRole('heading', { name: 'Example voice (4-bit)' }).waitFor();
      if (process.env.MODEL_SHOTS) await page.screenshot({ path: `${process.env.MODEL_SHOTS}/all-${theme}-${width}.png`, fullPage: true });
      await page.getByRole('button', { name: 'Find more voice models' }).click();
      await page.getByRole('button', { name: 'See files in example/meanvc2-voices' }).waitFor();
      await waitPageReady(page);
      await auditCurrentView(page, `${theme}:Marketplace:voice-models:${width}`);
      if (process.env.MODEL_SHOTS) await page.screenshot({ path: `${process.env.MODEL_SHOTS}/${theme}-${width}.png`, fullPage: true });
      await page.getByRole('combobox', { name: 'Category' }).click();
      await page.getByRole('option', { name: 'Text to speech models' }).click();
      await page.getByRole('heading', { name: 'Example speech (8-bit)' }).waitFor();
      await page.getByRole('button', { name: 'See files in example/meanvc2-voices' }).waitFor();
      await waitPageReady(page);
      await auditCurrentView(page, `${theme}:Marketplace:speech-models:${width}`);
      if (process.env.MODEL_SHOTS) await page.screenshot({ path: `${process.env.MODEL_SHOTS}/speech-${theme}-${width}.png`, fullPage: true });
      await page.getByRole('combobox', { name: 'Category' }).click();
      await page.getByRole('option', { name: 'Speech to text models' }).click();
      await page.getByRole('heading', { name: 'Example writer (8-bit)' }).waitFor();
      await page.getByRole('button', { name: 'See files in example/meanvc2-voices' }).waitFor();
      await waitPageReady(page);
      await auditCurrentView(page, `${theme}:Marketplace:transcription-models:${width}`);
    }
  }
  await page.getByRole('combobox', { name: 'Category' }).click();
  await page.getByRole('option', { name: 'Voice models', exact: true }).click();
  await page.getByRole('button', { name: 'Install Example voice (4-bit)' }).click();
  await expect(page.getByRole('meter')).toBeVisible();
  if (process.env.MODEL_SHOTS) await page.screenshot({ path: `${process.env.MODEL_SHOTS}/download.png` });
  await expect(page.getByRole('button', { name: 'Test speed of Example voice (4-bit)' })).toBeEnabled({ timeout: 10000 });
  await page.getByRole('button', { name: 'See files in example/meanvc2-voices' }).click();
  await expect(page.getByRole('dialog').getByRole('button', { name: 'Install meanvc2-shared' })).toBeEnabled();
  if (process.env.MODEL_SHOTS) await page.screenshot({ path: `${process.env.MODEL_SHOTS}/files.png` });
});
