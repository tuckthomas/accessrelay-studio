import { expect, test } from '@playwright/test';
import { selectOption } from './select-control';

test('opt-in narration follows keyboard focus, preserves screen reader output, and stops', async ({ page }) => {
  await page.goto('/');
  const settings = page.getByRole('button', { name: 'Settings', exact: true });
  await expect(settings).toBeVisible();
  await page.evaluate(async () => {
    const { desktop } = await import('/src/api.ts');
    const original = desktop.command.bind(desktop);
    (window as any).requests = [];
    desktop.command = async (method: string, args?: any) => {
      if (method.startsWith('app.narration.')) (window as any).requests.push([method, args?.text]);
      return original(method, args);
    };
  });
  const requests = () => page.evaluate(() => (window as any).requests);
  await settings.click();
  const mode = page.getByRole('combobox', { name: 'Narration mode' });
  await expect(mode).toHaveText('Off');
  expect(await requests()).toHaveLength(0);
  await selectOption(mode, 'onDemand');
  const voice = page.getByRole('combobox', { name: 'Narration voice' });
  await expect(voice).toBeEnabled();
  await expect(voice).toHaveText('Windows default');
  await mode.focus();
  await page.keyboard.press('Tab');
  await expect(voice).toBeFocused();
  await expect.poll(requests).toContainEqual(['app.narration.speak', 'Narration voice, Windows default']);
  await expect(page.getByRole('status', { name: 'Studio status updates' })).toHaveCount(1);
  await page.getByRole('button', { name: 'Pause narration' }).click();
  await expect(page.getByRole('button', { name: 'Resume narration' })).toBeVisible();
  await page.getByRole('button', { name: 'Resume narration' }).click();
  await expect(page.getByRole('button', { name: 'Pause narration' })).toBeVisible();
  await page.keyboard.press('F9');
  await expect(page.getByRole('button', { name: 'Resume narration' })).toBeVisible();
  await page.getByRole('slider', { name: 'Speech volume' }).fill('50');
  await expect(page.getByRole('button', { name: 'Resume narration' })).toBeVisible();
  await selectOption(mode, 'off');
  await expect(voice).toHaveCount(0);
  await expect(page.locator('.topbar-actions').getByRole('button', { name: /Stop/i })).toHaveCount(0);
});
