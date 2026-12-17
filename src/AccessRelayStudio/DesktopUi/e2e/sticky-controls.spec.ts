import { expect, test } from '@playwright/test';

for (const width of [1720, 800]) {
  test(`sticky controls keep their labels, spacing and keyboard access at ${width}px`, async ({ page }, info) => {
    await page.setViewportSize({ width, height: 960 });
    await page.goto('/');
    await page.getByRole('button', { name: 'Controller', exact: true }).click();
    await page.getByRole('tab', { name: 'Accessibility' }).click();
    const controls = page.locator('.sticky-controls');
    await expect(controls.getByRole('checkbox')).toHaveCount(16);
    await expect(controls.getByRole('group')).toHaveCount(4);
    for (const group of await controls.getByRole('group').all()) {
      await expect(group.getByRole('checkbox')).toHaveCount(4);
      let bottom = 0;
      for (const row of await group.locator('label').all()) {
        const knob = await row.getByRole('checkbox').boundingBox();
        const text = await row.locator('.toggle-label').boundingBox();
        expect(knob!.y - bottom).toBeGreaterThanOrEqual(12);
        const gap = text!.x - (knob!.x + knob!.width);
        expect(gap).toBeGreaterThanOrEqual(8);
        expect(gap).toBeLessThanOrEqual(20);
        expect(text!.x + text!.width).toBeLessThanOrEqual(width);
        bottom = knob!.y + knob!.height;
      }
    }
    const a = controls.getByRole('checkbox', { name: 'A button', exact: true });
    await a.focus();
    await page.keyboard.press('Space');
    await expect(a).toBeChecked();
    await expect(controls.locator('input:checked')).toHaveCount(1);
    await controls.locator('..').locator('..').screenshot({ path: info.outputPath(`sticky-${width}.png`) });
    await page.getByRole('button', { name: 'Discard edits', exact: true }).first().click();
    await expect(a).not.toBeChecked();
  });
}
