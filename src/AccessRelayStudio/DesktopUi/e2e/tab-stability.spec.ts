import { expect, test, type Page } from '@playwright/test';

// Headless runs hide scrollbars by default, which would hide the shift they cause.
test.use({ launchOptions: { ignoreDefaultArgs: ['--hide-scrollbars'] } });

async function settle(page: Page) {
  await page.waitForFunction(() => document.querySelector('main.app-main')?.getAttribute('aria-busy') !== 'true');
  await page.locator('main.app-main h1').first().waitFor();
  await page.waitForTimeout(150);
}

// Horizontal position and width of the page and of every tab in each tab row that is on screen.
const layout = (page: Page) => page.evaluate(() => {
  const main = document.querySelector<HTMLElement>('main.app-main')!;
  const box = (el: Element) => {
    const rect = el.getBoundingClientRect();
    return [rect.left, rect.width].map(value => Math.round(value * 10) / 10).join('/');
  };
  return {
    content: main.clientWidth,
    windowScrolls: document.documentElement.scrollHeight > window.innerHeight,
    rows: [...main.querySelectorAll('[role="tablist"]')].map(row => ({
      name: row.getAttribute('aria-label') ?? '',
      row: box(row),
      tabs: [...row.querySelectorAll('[role="tab"]')].map(tab => `${tab.textContent}:${box(tab)}`).join(' '),
    })),
  };
});

for (const viewport of [{ width: 1440, height: 900 }, { width: 1920, height: 1000 }, { width: 1000, height: 800 }]) {
  test(`changing tabs never moves the page sideways (${viewport.width}x${viewport.height})`, async ({ page }) => {
    test.setTimeout(120_000);
    await page.setViewportSize(viewport);
    await page.goto('/');
    await settle(page);

    const shifts: string[] = [];
    let contentWidth: number | undefined;
    for (const name of ['Dashboard', 'Controller', 'Capture', 'Model Training', 'Voice', 'Library', 'Plugins', 'Marketplace', 'Settings']) {
      await page.getByRole('button', { name, exact: true }).click();
      await settle(page);
      const first = await layout(page);
      if (first.windowScrolls) shifts.push(`${name}: the whole window scrolls`);
      contentWidth ??= first.content;
      if (first.content !== contentWidth) shifts.push(`${name}: page width ${contentWidth} -> ${first.content}`);

      const tabs = page.locator('main.app-main [role="tablist"]').first().locator('[role="tab"]');
      for (let i = 1; i < await tabs.count(); i++) {
        const label = await tabs.nth(i).textContent();
        await tabs.nth(i).click();
        await settle(page);
        const next = await layout(page);
        if (next.content !== first.content) shifts.push(`${name} > ${label}: page width ${first.content} -> ${next.content}`);
        if (next.windowScrolls) shifts.push(`${name} > ${label}: the whole window scrolls`);
        const [before, after] = [first.rows[0], next.rows[0]];
        if (after.row !== before.row) shifts.push(`${name} > ${label}: tab row ${before.row} -> ${after.row}`);
        if (after.tabs !== before.tabs) shifts.push(`${name} > ${label}: tabs\n    ${before.tabs}\n    ${after.tabs}`);
      }
    }
    expect(shifts, shifts.join('\n')).toEqual([]);
  });
}

test('switching workspace tabs never moves the other tabs', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await settle(page);
  await page.evaluate(async () => {
    const { previewState, desktop } = await import('/src/api.ts');
    const games = [{ id: 'first-game', name: 'First Game' }, { id: 'second-game', name: 'Second Game' }];
    previewState.vision.plugins = games;
    previewState.gamePlugins = games.map(game => ({ id: game.id, packageId: game.id, version: '1.0.0', uiModule: '' }));
    previewState.marketplace = { loaded: true, entries: games.map(game => ({ ...game, author: 'Test', license: '0BSD', tags: [],
      kind: 'training-plugin', gameId: game.id, trainingPluginId: game.id, installed: true, version: '1.0.0', description: 'Fixture plugin' })) };
    await desktop.command('app.page', { page: 'dashboard' });
  });
  for (const game of ['First Game', 'Second Game']) {
    await page.getByRole('button', { name: 'Marketplace', exact: true }).click();
    await page.getByRole('button', { name: `Open ${game}`, exact: true }).click();
    await page.getByRole('heading', { name: game, exact: true, level: 1 }).waitFor();
  }

  const nav = page.getByRole('navigation', { name: 'Workspace tabs' });
  const positions = () => nav.evaluate(row => [...row.children].map(tab => {
    const rect = tab.getBoundingClientRect();
    return `${tab.textContent}:${rect.left.toFixed(1)}/${rect.width.toFixed(1)}`;
  }));
  const before = await positions();
  for (const name of ['First Game', 'Workspace: Marketplace', 'Second Game']) {
    await nav.getByRole('button', { name, exact: true }).click();
    await expect(nav.getByRole('button', { name, exact: true })).toHaveAttribute('aria-current', 'page');
    await page.waitForTimeout(200);
    expect(await positions(), name).toEqual(before);
  }
});
