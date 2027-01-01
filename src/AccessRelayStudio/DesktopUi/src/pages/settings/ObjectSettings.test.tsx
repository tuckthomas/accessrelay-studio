import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { selectValue } from '../../select-test-helper';
import { ObjectSettings } from './ObjectSettings';

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

function harness(change: (state: any) => void = () => {}) {
  const state: any = {
    provider: 'CUDA', capturing: false, busy: false, progress: '', selected: 'heuristics',
    live: { state: 'off', consumers: 0, admitted: 0, completed: 0, queueDrops: 0, staleDrops: 0, outOfOrder: 0, reads: 0, lateReads: 0 },
    games: [{ key: 'xbox-99', name: 'Example game', selected: 'inherit',
      model: { id: 'ball@1.0.0', license: 'Apache-2.0', classes: ['ball', 'rim'], width: 640, height: 640, imported: true, cpuBudgetMs: 30,
        cuda: { count: 100, medianMs: 6, p95Ms: 8 }, cpu: { count: 100, medianMs: 41, p95Ms: 52 } },
      addons: [{ pluginId: 'demo', name: 'Demo', selected: 'inherit', effective: 'heuristics' }] }]
  };
  change(state);
  const command = vi.fn(async (action: string, args?: any) => {
    if (action === 'objectModeSet') {
      const target = args.pluginId ? state.games[0].addons[0] : state.games[0];
      target.selected = args.mode;
      state.games[0].addons[0].effective = args.mode === 'inherit' ? 'heuristics' : args.mode;
    }
    if (action === 'objectRemove') state.games[0].model = null;
    return structuredClone(state);
  });
  render(<ObjectSettings command={command} />);
  return command;
}

test('switches one game and one add-on between the three modes', async () => {
  const command = harness();
  selectValue(await screen.findByRole('combobox', { name: 'Example game detection' }), 'compare');
  await waitFor(() => expect(command).toHaveBeenCalledWith('objectModeSet', { game: 'xbox-99', mode: 'compare' }));
  expect(await screen.findByText('Now · Shadow compare')).toBeTruthy();
  selectValue(screen.getByRole('combobox', { name: 'Demo' }), 'heuristics');
  await waitFor(() => expect(command).toHaveBeenCalledWith('objectModeSet', { game: 'xbox-99', pluginId: 'demo', mode: 'heuristics' }));
  expect(await screen.findByText('Now · Heuristics only')).toBeTruthy();
});

test('can return to heuristics while a benchmark is running', async () => {
  const command = harness(state => { state.busy = true; state.progress = 'Timing ball@1.0.0 on CUDA…'; state.games[0].selected = 'auto'; });
  expect(await screen.findByText('Timing ball@1.0.0 on CUDA…')).toBeTruthy();
  expect((screen.getByRole('button', { name: 'Benchmark' }) as HTMLButtonElement).disabled).toBe(true);
  selectValue(screen.getByRole('combobox', { name: 'Example game detection' }), 'heuristics');
  await waitFor(() => expect(command).toHaveBeenCalledWith('objectModeSet', { game: 'xbox-99', mode: 'heuristics' }));
});

test('says when the CPU is too slow and asks before removing a detector', async () => {
  const command = harness();
  expect(await screen.findByText('Too slow (limit 30.0 ms)')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Remove detector' }));
  expect(command).not.toHaveBeenCalledWith('objectRemove', expect.anything());
  fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Remove detector' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('objectRemove', { game: 'xbox-99' }));
  expect(await screen.findByText(/No detector imported/)).toBeTruthy();
});

test('explains what is needed when no add-on uses detection', async () => {
  harness(state => { state.games = []; });
  expect(await screen.findByText('Install an add-on that uses object detection to choose a mode.')).toBeTruthy();
  expect((screen.getByRole('button', { name: 'Import detector' }) as HTMLButtonElement).disabled).toBe(true);
});

test('shows how often the detector and an add-on agree in Shadow compare', async () => {
  harness(state => { state.games[0].addons[0].comparison = { compared: 400, agreed: 390, detectorOnly: 7, fallbackOnly: 1 }; });
  const table = await screen.findByRole('table', { name: 'Example game shadow comparison' });
  expect(within(table).getAllByRole('cell').map(cell => cell.textContent)).toEqual(expect.arrayContaining(['400', '97.5%', '7', '1']));
  cleanup();
  harness();
  expect(await screen.findByRole('table', { name: 'Example game detector performance' })).toBeTruthy();
  expect(screen.queryByRole('table', { name: 'Example game shadow comparison' })).toBeNull();
});

test('shows measured live timings only during capture', async () => {
  harness(state => {
    state.capturing = true;
    state.live = { ...state.live, state: 'current', modelId: 'ball@1.0.0', provider: 'CUDA', consumers: 3, admitted: 50, completed: 48, queueDrops: 2,
      reads: 120, lateReads: 4, inference: { count: 48, p50Ms: 5.2, p95Ms: 7.7, p99Ms: 9.1 } };
  });
  expect(await screen.findByText('5.2 ms median · 7.7 ms P95 · 9.1 ms P99')).toBeTruthy();
  expect(screen.getByText('4 of 120')).toBeTruthy();
});

test('keeps absent native counters separate from measured zero and separates queues', async () => {
  harness(state => {
    state.capturing = true;
    state.live = { ...state.live, state: 'loading', modelId: 'ball', consumers: 1, metricsAvailable: false };
  });
  expect(await screen.findByText('Detector measurements unavailable.')).toBeTruthy();
  expect(screen.queryByText('0 of 0')).toBeNull();
  expect(screen.queryByText('ball on undefined')).toBeNull();
  cleanup();
  harness(state => {
    state.capturing = true;
    state.live = { ...state.live, state: 'current', consumers: 1, metricsAvailable: true, thumbnailDrops: 13,
      inferenceDrops: 7, reads: 40, lateReads: 0, admitted: 52, completed: 45 };
  });
  expect(await screen.findByText('Thumbnail queue drops')).toBeTruthy();
  expect(screen.getByText('Inference queue drops')).toBeTruthy();
  expect(screen.getByText('45 of 52')).toBeTruthy();
  expect(screen.getByText('0 of 40')).toBeTruthy();
});
