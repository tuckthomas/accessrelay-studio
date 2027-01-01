import { expect, test, type Page } from '@playwright/test';

// Match a 1600 x 1200 display at 200% without altering Windows accessibility settings.
test.use({ viewport: { width: 800, height: 600 }, deviceScaleFactor: 2, forcedColors: 'active', reducedMotion: 'reduce' });

async function tabTo(page: Page, name: string) {
  const button = page.getByRole('button', { name, exact: true });
  for (let i = 0; i < 18; i++) {
    await page.keyboard.press('Tab');
    if (await button.evaluate(node => node === document.activeElement)) {
      await expect(button).toBeInViewport({ ratio: 1 });
      await expect(button).toBeEnabled();
      expect(await button.evaluate(node => {
        const style = getComputedStyle(node);
        return style.outlineStyle !== 'none' && parseFloat(style.outlineWidth) > 0;
      })).toBe(true);
      return;
    }
  }
  throw new Error('Tab did not reach ' + name);
}

test('keyboard reaches emergency controls after a workspace load failure in forced colors', async ({ page }) => {
  await page.route('**/pages/VoicePage.tsx*', route => route.abort());
  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'Dashboard' })).toBeVisible();
  expect(await page.evaluate(() => [
    window.devicePixelRatio, matchMedia('(forced-colors: active)').matches,
    matchMedia('(prefers-reduced-motion: reduce)').matches
  ])).toEqual([2, true, true]);
  await tabTo(page, 'Audio & Captions');
  await page.keyboard.press('Enter');
  await expect(page.getByRole('button', { name: 'Try opening this workspace again' })).toBeVisible();
  await tabTo(page, 'Stop All');
  await page.keyboard.press('Enter');
  // The preview intentionally has no native hardware bridge.
  await expect(page.getByText('This is a design preview. System actions are available in the installed desktop app.')).toBeVisible();
});
