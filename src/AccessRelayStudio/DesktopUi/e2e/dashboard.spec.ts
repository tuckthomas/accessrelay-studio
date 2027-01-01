import { expect, test } from '@playwright/test';
test('nonvisual feedback stays opt-in and persists independently of controller profile selection', async ({ page }) => {
  await page.goto('/');
  await page.getByRole('button', { name: 'Controls', exact: true }).click();
  await page.getByRole('tab', { name: 'Accessibility' }).click();
  await expect(page.getByRole('checkbox', { name: 'Audio cues', exact: true })).not.toBeChecked();
  await expect(page.getByRole('button', { name: 'Test feedback', exact: true })).toBeDisabled();
  await page.getByRole('checkbox', { name: 'Audio cues', exact: true }).check();
  await page.getByRole('checkbox', { name: 'Controller pulses', exact: true }).check();
  await page.getByLabel('Cue volume', { exact: true }).fill('30');
  await page.getByRole('button', { name: 'Save feedback preferences', exact: true }).click();
  await expect(page.getByText('Feedback preferences saved.', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Test feedback', exact: true }).click();
  await expect(page.getByText('Design preview only. Run the installed app to hear or feel feedback.')).toBeVisible();
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('button', { name: 'Controls', exact: true }).click();
  await page.getByRole('tab', { name: 'Accessibility' }).click();
  await expect(page.getByRole('checkbox', { name: 'Audio cues', exact: true })).toBeChecked();
  await expect(page.getByLabel('Cue volume', { exact: true })).toHaveValue('30');
});
test('smoothing saves independently per stick and persists across workspace navigation', async ({ page }) => {
  await page.goto('/');
  await page.getByRole('button', { name: 'Controls', exact: true }).click();
  await page.getByRole('tab', { name: 'Accessibility' }).click();
  const left = page.getByLabel('Left stick smoothing', { exact: true });
  await expect(left).toHaveValue('0');
  await left.fill('25');
  await page.getByRole('button', { name: 'Save smoothing', exact: true }).click();
  await expect(page.getByText('Stick smoothing saved.', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('button', { name: 'Controls', exact: true }).click();
  await page.getByRole('tab', { name: 'Accessibility' }).click();
  await expect(left).toHaveValue('25');
  await expect(page.getByLabel('Right stick smoothing', { exact: true })).toHaveValue('0');
});
test('sticky controls save with the setup and remain editable after navigating away', async ({ page }) => {
  await page.goto('/');
  await page.getByRole('button', { name: 'Controls', exact: true }).click();
  await page.getByRole('tab', { name: 'Accessibility' }).click();
  await page.getByLabel('A button', { exact: true }).check();
  await page.getByLabel('Left trigger', { exact: true }).check();
  await page.getByRole('button', { name: 'Save sticky controls' }).click();
  await expect(page.getByText('Sticky controls saved. Release the controls before pressing to latch.')).toBeVisible();
  await page.getByRole('button', { name: 'Settings', exact: true }).click();
  await page.getByRole('button', { name: 'Controls', exact: true }).click();
  await page.getByRole('tab', { name: 'Accessibility' }).click();
  await expect(page.getByLabel('A button', { exact: true })).toBeChecked();
  await expect(page.getByLabel('Left trigger', { exact: true })).toBeChecked();
  await expect(page.getByRole('button', { name: 'Save sticky controls' })).toBeDisabled();
});
test('task navigation remains usable at desktop widths without horizontal overflow', async ({ page }) => {
  const errors: string[] = []; page.on('pageerror', error => errors.push(error.message));
  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'Dashboard', exact: true })).toBeVisible();
  await expect(page.getByText('Design preview — no hardware, capture or audio sessions are connected.')).toBeVisible();
  for (const width of [1100, 1440, 1700]) {
    await page.setViewportSize({ width, height: 930 });
    for (const name of ['Dashboard', 'Controls', 'Capture', 'Audio & Captions', 'Add-ons', 'Marketplace', 'Settings']) {
      await page.getByRole('complementary', { name: 'Main navigation' }).getByRole('button', { name, exact: true }).click();
      await expect(page.locator('main h1')).toBeVisible();
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth);
      expect(overflow, name + ' overflows at ' + width).toBe(false);
    }
  }
  expect(errors).toEqual([]);
});
test('setup dialog works with keyboard and keeps the UI local in preview', async ({ page }) => {
  await page.goto('/');
  await page.getByRole('button', { name: 'Controls', exact: true }).click();
  await page.getByRole('button', { name: 'Create controller profile' }).click();
  const dialog = page.getByRole('dialog', { name: 'Create controller profile' });
  await expect(dialog).toBeVisible();
  await dialog.getByLabel('Profile name').fill('Keyboard setup');
  await dialog.getByLabel('Profile name').press('Enter');
  await expect(dialog).not.toBeVisible();
  await expect(page.getByRole('combobox', { name: 'Controller profile', exact: true })).toHaveAttribute('value', /.+/);
  await page.getByRole('tab', { name: 'Scripts 0', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Your script editor' })).toBeVisible();
});
test('a mapping changes with one click and can be undone without scrolling', async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 1536, height: 960 });
  await page.goto('/');
  await page.getByRole('button', { name: 'Controls', exact: true }).click();
  await page.getByRole('button', { name: 'Open Scripts', exact: true }).click();
  await page.getByRole('button', { name: 'Create a script', exact: true }).click();
  await page.getByLabel('Script name').fill('Hop step');
  await page.getByRole('button', { name: 'Save script', exact: true }).click();
  await expect(page.getByText('Script saved.', { exact: false })).toBeVisible();
  await page.getByRole('tab', { name: 'Button Mapping', exact: true }).click();
  const actions = page.getByRole('group', { name: 'What should it do?' });
  await expect(actions.getByRole('button', { name: /^Normal input/ })).toHaveAttribute('aria-pressed', 'true');
  await actions.getByRole('button', { name: 'Hop step', exact: true }).click();
  await expect(actions.getByRole('button', { name: 'Hop step', exact: true })).toHaveAttribute('aria-pressed', 'true');
  const undo = page.getByRole('button', { name: 'Undo', exact: true });
  await expect(undo).toBeInViewport();
  await undo.click();
  await expect(actions.getByRole('button', { name: /^Normal input/ })).toHaveAttribute('aria-pressed', 'true');
  await page.screenshot({ path: testInfo.outputPath('controller-final.png'), fullPage: false });
});
test('nested workspace resource tiles stay visually distinct from their parent card in light and dark mode', async ({ page }) => {
  await page.goto('/');
  const parent = page.locator('.dashboard-resources');
  const tile = page.locator('.resource-tile').first();
  await expect(tile).toBeVisible();
  const lightParentBg = await parent.evaluate(el => getComputedStyle(el).backgroundColor);
  const lightTileBg = await tile.evaluate(el => getComputedStyle(el).backgroundColor);
  expect(lightTileBg).not.toBe(lightParentBg);
  expect(lightTileBg).toBe('rgb(255, 255, 255)');
  await page.getByRole('button', { name: 'Switch to dark mode' }).click();
  const darkParentBg = await parent.evaluate(el => getComputedStyle(el).backgroundColor);
  const darkTileBg = await tile.evaluate(el => getComputedStyle(el).backgroundColor);
  expect(darkTileBg).not.toBe(darkParentBg);
});
test('sidebar nav suppresses duplicate title tooltips when expanded and keeps focus halo clear of sibling pills', async ({ page }) => {
  await page.setViewportSize({ width: 1200, height: 900 });
  await page.goto('/');
  const dashboard = page.getByRole('complementary', { name: 'Main navigation' }).getByRole('button', { name: 'Dashboard', exact: true });
  const controller = page.getByRole('complementary', { name: 'Main navigation' }).getByRole('button', { name: 'Controls', exact: true });
  await expect(controller).not.toHaveAttribute('title');
  await dashboard.focus();
  await page.keyboard.press('Tab');
  await expect(controller).toBeFocused();
  const [dashBox, ctrlBox, sidebarBox] = await Promise.all([
    dashboard.boundingBox(),
    controller.boundingBox(),
    page.locator('.sidebar').boundingBox()
  ]);
  expect(ctrlBox!.y - (dashBox!.y + dashBox!.height)).toBeGreaterThanOrEqual(10);
  expect((sidebarBox!.x + sidebarBox!.width) - (ctrlBox!.x + ctrlBox!.width)).toBeGreaterThanOrEqual(15);
  await page.setViewportSize({ width: 960, height: 760 });
  await expect(controller).toHaveAttribute('title', 'Controls');
});
