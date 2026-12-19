import { expect, test, type Page } from '@playwright/test';

async function waitPageReady(page: Page) {
  await page.waitForSelector('main.app-main', { timeout: 10000 });
  await page.waitForFunction(
    () => document.querySelector('main.app-main')?.getAttribute('aria-busy') !== 'true',
    null,
    { timeout: 10000 },
  ).catch(() => {});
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
      if (topButtons.length !== 1) {
        problems.push(`Expected exactly 1 topbar button (theme toggle), found ${topButtons.length}`);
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

    return problems;
  });

  expect(issues, `[${label}] UI audit failed:\n${issues.join('\n')}`).toEqual([]);
}

test('audits all Studio pages and tabs in light mode (1440x900)', async ({ page }) => {
  const errors: string[] = [];
  page.on('console', msg => { if (msg.type() === 'error') errors.push(msg.text()); });
  page.on('pageerror', err => errors.push(String(err)));

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await waitPageReady(page);

  const navPages = ['Workspace', 'Controller', 'Live Gameplay', 'Model Training', 'Voice', 'Add-Ons', 'Settings'];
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

  for (const name of ['Workspace', 'Controller', 'Voice', 'Add-Ons']) {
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

  for (const name of ['Workspace', 'Controller', 'Voice', 'Add-Ons']) {
    await page.getByRole('button', { name, exact: true }).click();
    await waitPageReady(page);
    await auditCurrentView(page, `narrow:${name}`);
  }

  await page.goto('/?surface=gallery');
  await waitPageReady(page);
  await auditCurrentView(page, 'narrow:gallery');
  expect(errors).toEqual([]);
});

test('audits forced-colors mode on Workspace, Voice, and gallery', async ({ page }) => {
  const errors: string[] = [];
  page.on('console', msg => { if (msg.type() === 'error') errors.push(msg.text()); });
  page.on('pageerror', err => errors.push(String(err)));

  await page.emulateMedia({ forcedColors: 'active' });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await waitPageReady(page);
  await auditCurrentView(page, 'forced:Workspace');

  await page.getByRole('button', { name: 'Voice', exact: true }).click();
  await waitPageReady(page);
  await auditCurrentView(page, 'forced:Voice');

  await page.goto('/?surface=gallery');
  await waitPageReady(page);
  await auditCurrentView(page, 'forced:gallery');
  expect(errors).toEqual([]);
});
