import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { selectValue } from '../../select-test-helper';
import { PoseSettings } from './PoseSettings';
import { desktop } from '../../api';
import { loadGameUiHost } from '../../game-plugins/registry';

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

function harness() {
  const state = {
    provider: 'CUDA', selected: 'auto', active: 'rtmo-s', measuredAt: '2026-01-01T00:00:00Z',
    games: [{ key: 'xbox-99', name: 'Example game', selected: 'inherit',
      choices: [{ ms: 30, id: 'rtmo-s', pluginId: 'demo', pluginName: 'Demo', selected: 'inherit' }] }],
    models: ['rtmo-t', 'rtmo-s', 'rtmo-m', 'rtmo-l'].map((id, i) => ({
      id, size: i ? 640 : 416, installed: i !== 3, bytes: 150000000,
      timing: { count: 40, medianMs: 10 + i, p95Ms: 17 + i }
    }))
  };
  const command = vi.fn(async (action: string, args?: { model: string; game: string }) => {
    if (action === 'poseSelectionSet' && args) {
      if (args.game) state.games[0].selected = args.model;
      else state.selected = args.model;
    }
    return structuredClone(state);
  });
  render(<PoseSettings command={command} />);
  return command;
}

test('selects a default and clears a title override independently', async () => {
  const command = harness();
  selectValue(await screen.findByRole('combobox', { name: 'Pose model' }), 'rtmo-m');
  await waitFor(() => expect(command).toHaveBeenCalledWith('poseSelectionSet', { game: '', model: 'rtmo-m' }));
  const game = () => screen.getByRole('combobox', { name: 'Example game' });
  await waitFor(() => expect(game().hasAttribute('disabled')).toBe(false));
  selectValue(game(), 'rtmo-l');
  await waitFor(() => expect(command).toHaveBeenCalledWith('poseSelectionSet', { game: 'xbox-99', model: 'rtmo-l' }));
  await waitFor(() => expect(game().hasAttribute('disabled')).toBe(false));
  selectValue(game(), 'inherit');
  await waitFor(() => expect(command).toHaveBeenCalledWith('poseSelectionSet', { game: 'xbox-99', model: 'inherit' }));
});

test('shows measured performance and starts the shared benchmark', async () => {
  const command = harness();
  expect(await screen.findByText('20.0 ms')).toBeTruthy();
  expect(screen.getByText(/Downloads up to 150 MB/)).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Benchmark all models' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('poseBenchmark', undefined));
});

test('scopes the picker to its host add-on and shows the effective budget when inheriting, overriding and clearing', async () => {
  const shot = { pluginId: 'shot', pluginName: 'Shot', ms: 40, id: 'rtmo-m', selected: 'inherit' };
  const movement = { pluginId: 'move', pluginName: 'Movement', ms: 80, id: 'rtmo-m', selected: 'inherit' };
  const game = { key: 'xbox-7', name: 'Example game', selected: 'rtmo-m', choices: [movement, shot] };
  const command = vi.spyOn(desktop, 'command').mockImplementation(async (action, args) => {
    if (action === 'app.poseSelectionSet') {
      shot.selected = args.model;
      shot.id = args.model === 'inherit' ? game.selected : 'rtmo-t';
    }
    return structuredClone({ selected: 'rtmo-l', games: [game], models: [
      { id: 'rtmo-m', size: 640, installed: true, timing: { p95Ms: 56.8 } },
      { id: 'rtmo-t', size: 416, installed: true, timing: { p95Ms: 35.9 } }
    ] });
  });
  const { PoseModelPicker } = await loadGameUiHost('shot');
  const Picker = PoseModelPicker!;
  const view = render(<Picker label="Shot pose model" />);
  const select = () => screen.getByRole('combobox', { name: 'Shot pose model' });
  expect(await screen.findByText(/40 ms budget.*RTMO-m.*56.8 ms P95.*over budget/)).toBeTruthy();
  expect(select().textContent).toContain('Use game setting');
  selectValue(select(), 'auto');
  await waitFor(() => expect(command).toHaveBeenCalledWith('app.poseSelectionSet', { game: 'xbox-7', pluginId: 'shot', model: 'auto' }));
  expect(await screen.findByText(/40 ms budget.*RTMO-t.*35.9 ms P95/)).toBeTruthy();
  await waitFor(() => expect(select().hasAttribute('disabled')).toBe(false));
  selectValue(select(), 'rtmo-t');
  await waitFor(() => expect(command).toHaveBeenCalledWith('app.poseSelectionSet', { game: 'xbox-7', pluginId: 'shot', model: 'rtmo-t' }));
  await waitFor(() => expect(select().hasAttribute('disabled')).toBe(false));
  selectValue(select(), 'inherit');
  expect(await screen.findByText(/40 ms budget.*RTMO-m.*over budget/)).toBeTruthy();
  expect(command).toHaveBeenCalledWith('app.poseSelectionSet', { game: 'xbox-7', pluginId: 'shot', model: 'inherit' });
  expect(game.selected).toBe('rtmo-m');
  expect(movement.selected).toBe('inherit');
  view.unmount();
});
