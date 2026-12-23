import { selectOption } from './select-control';
import { expect, test } from '@playwright/test';

test('pack tuning renders a declared schema, creates a separate setup and pauses execution', async ({ page }) => {
  await page.goto('/');
  await page.evaluate(async () => {
    const { previewState, desktop } = await import('/src/api.ts');
    previewState.controller.gamePacks = [{ key: 'example@1', manifestSha256: 'a'.repeat(64), models: [], manifest: {
      id: 'example', version: '1', name: 'Synthetic switch example', description: 'Synthetic preview only.', license: '0BSD', assets: [],
      tuning: [{ id: 'press-ms', label: 'Press duration', kind: 'range', minimum: 20, maximum: 500, step: 10, default: 100, choices: [] }],
      presets: [{ name: 'Slow press', values: { 'press-ms': 300 } }],
    } }];
    await desktop.command('app.page', { page: 'dashboard' });
  });
  await page.getByRole('button', { name: 'Controller', exact: true }).click();
  await page.getByRole('tab', { name: 'Plugins', exact: true }).click();
  await selectOption(page.getByLabel('Tuning preset', { exact: true }), '0');
  await expect(page.getByLabel('Press duration', { exact: true })).toHaveValue('300');
  await page.getByRole('tab', { name: 'Button mapping', exact: true }).click();
  await expect(page.getByRole('dialog')).toBeVisible();
  await page.getByRole('button', { name: 'Keep editing', exact: true }).click();
  await page.getByRole('button', { name: 'Create profile from pack', exact: true }).click();
  await expect(page.getByRole('combobox', { name: 'Controller profile', exact: true })).toContainText('Synthetic switch example');
  await expect(page.getByText('This controller profile is linked to this pack and version.', { exact: false })).toBeVisible();
  await page.getByLabel('Press duration', { exact: true }).fill('200');
  await page.getByRole('button', { name: 'Save pack tuning', exact: true }).click();
  await expect(page.getByText('Game pack updated.', { exact: true })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Save pack tuning', exact: true })).toBeDisabled();
  await page.getByRole('tab', { name: 'Button mapping', exact: true }).click();
  await page.getByRole('tab', { name: 'Plugins', exact: true }).click();
  await expect(page.getByLabel('Press duration', { exact: true })).toHaveValue('200');
});

test('pack moves join the current controller profile from a chosen pack', async ({ page }, testInfo) => {
  await page.goto('/');
  await page.evaluate(async () => {
    const { previewState, desktop } = await import('/src/api.ts');
    const sha = 'a'.repeat(64);
    previewState.controller.gamePacks = [{ key: 'moves@1', manifestSha256: sha, models: [],
      moves: ['Cross', 'Half spin', 'Hop', 'Step'].map(label => ({ path: `scripts/${label}.lua`, label })), manifest: {
        id: 'moves', version: '1', name: 'Synthetic moves', description: 'Synthetic preview only.', license: '0BSD', gameId: 'example', assets: [], bindings: [], presets: [],
        tuning: [{ id: 'flick-ms', label: 'Flick length', kind: 'range', minimum: 20, maximum: 200, step: 5, default: 60, choices: [] }] } }];
    const profile = previewState.controller.activeProfile;
    profile.luaScripts = [['Hop', false], ['Step', true]].map(([label, edited]) => ({ id: label, name: label,
      origin: { packId: 'moves', version: '0', manifestSha256: 'b'.repeat(64), path: `scripts/${label}.lua`, edited, tuning: { 'flick-ms': 60 } } }));
    Object.assign(profile.bindings.find((item: any) => item.control === 'largeLeft'), { script: 'lua', luaScriptId: 'Hop' });
    await desktop.command('app.page', { page: 'dashboard' });
  });
  await page.getByRole('button', { name: 'Plugins', exact: true }).click();
  await page.getByRole('button', { name: 'Set up moves', exact: true }).click();
  await expect(page.getByText('In this profile · Large left paddle', { exact: true })).toBeVisible();
  await page.getByRole('checkbox', { name: 'Cross', exact: true }).check();
  await selectOption(page.getByRole('combobox', { name: 'Button for Cross', exact: true }), 'largeRight');
  await expect(page.getByRole('button', { name: 'Add moves', exact: true })).toBeEnabled();
  await page.screenshot({ path: testInfo.outputPath('moves.png'), fullPage: true });
});
