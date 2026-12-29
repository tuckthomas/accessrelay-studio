import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { selectValue } from '../../select-test-helper';
import { PoseSettings } from './PoseSettings';

afterEach(cleanup);

function harness() {
  const state = {
    provider: 'CUDA', selected: 'auto', active: 'rtmo-s', measuredAt: '2026-01-01T00:00:00Z',
    games: [{ key: 'xbox-99', name: 'Example game', selected: 'inherit', choices: [{ ms: 30, id: 'rtmo-s' }] }],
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
