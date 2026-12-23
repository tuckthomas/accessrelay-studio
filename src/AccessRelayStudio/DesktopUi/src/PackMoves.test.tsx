import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { selectValue } from './select-test-helper';
import { ControllerPage } from './pages/ControllerPage';
import { PluginsPage } from './pages/PluginsPage';
import { MarketplacePage } from './pages/MarketplacePage';
import { previewState } from './api';

afterEach(cleanup);
const hash = 'a'.repeat(64);
const pack = {
  key: 'test-moves@1.1.0', manifestSha256: hash, models: [],
  moves: [{ path: 'scripts/cross.lua', label: 'Cross' }, { path: 'scripts/half-spin.lua', label: 'Half spin' }, { path: 'scripts/hop.lua', label: 'Hop' }],
  manifest: { id: 'test-moves', version: '1.1.0', name: 'Test moves', description: 'Common moves', license: '0BSD', gameId: 'test-game', assets: [], bindings: [], presets: [],
    tuning: [{ id: 'flick-ms', label: 'Flick length', kind: 'range', minimum: 20, maximum: 200, step: 5, default: 60, choices: [] }] },
};
const other = { ...pack, key: 'other@1.0.0', moves: [], manifest: { ...pack.manifest, id: 'other', version: '1.0.0', name: 'Other pack', gameId: '' } };
function setup(scripts: any[] = []) {
  const state = structuredClone(previewState.controller);
  state.gamePacks = [other, structuredClone(pack)];
  state.activeProfile.luaScripts = scripts;
  for (const script of scripts) if (script.control)
    Object.assign(state.activeProfile.bindings.find((item: any) => item.control === script.control), { script: 'lua', luaScriptId: script.id });
  return state;
}
const added = (path: string, extra: any = {}, control?: string) => ({ id: path, name: path, control,
  origin: { packId: 'test-moves', version: '1.1.0', manifestSha256: hash, path, edited: false, tuning: { 'flick-ms': 80 }, ...extra } });

it('adds chosen moves with a free button and the shown tuning', async () => {
  const command = vi.fn().mockResolvedValue({ message: 'Added.' });
  render(<ControllerPage state={setup([added('scripts/hop.lua', {}, 'largeLeft')])} status={previewState.controller.status} command={command} initialPackId="test-moves" />);
  expect((screen.getByLabelText('Installed package') as HTMLButtonElement).value).toBe(pack.key);
  expect(screen.getByText(/In this profile · Large left paddle/)).toBeTruthy();
  expect((screen.getByRole('button', { name: 'Add moves' }) as HTMLButtonElement).disabled).toBe(true);
  expect(screen.queryByRole('button', { name: 'Create profile from pack' })).toBeNull();
  fireEvent.click(screen.getByRole('checkbox', { name: 'Cross' }));
  fireEvent.click(screen.getByRole('checkbox', { name: 'Half spin' }));
  fireEvent.keyDown(screen.getByRole('combobox', { name: 'Button for Cross' }), { key: 'ArrowDown' });
  expect(screen.getAllByRole('option').some(option => option.getAttribute('data-value') === 'largeLeft')).toBe(false);
  fireEvent.click(screen.getAllByRole('option').find(option => option.getAttribute('data-value') === 'largeRight')!);
  fireEvent.click(screen.getByRole('button', { name: 'Add moves' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('packAddMoves', { key: pack.key, values: { 'flick-ms': 80 },
    moves: [{ path: 'scripts/cross.lua', control: 'largeRight' }, { path: 'scripts/half-spin.lua', control: null }] }));
  expect(command).toHaveBeenCalledTimes(1);
});

it('will not give two moves the same button', () => {
  render(<ControllerPage state={setup()} status={previewState.controller.status} command={vi.fn()} initialPackId="test-moves" />);
  fireEvent.click(screen.getByRole('checkbox', { name: 'Cross' }));
  fireEvent.click(screen.getByRole('checkbox', { name: 'Hop' }));
  selectValue(screen.getByRole('combobox', { name: 'Button for Cross' }), 'largeRight');
  fireEvent.keyDown(screen.getByRole('combobox', { name: 'Button for Hop' }), { key: 'ArrowDown' });
  expect(screen.getAllByRole('option').some(option => option.getAttribute('data-value') === 'largeRight')).toBe(false);
});

it('tunes the moves of this pack in the current profile', async () => {
  const command = vi.fn().mockResolvedValue({ message: 'Saved.' });
  render(<ControllerPage state={setup([added('scripts/hop.lua')])} status={previewState.controller.status} command={command} initialPackId="test-moves" />);
  fireEvent.change(screen.getByLabelText('Flick length'), { target: { value: '100' } });
  fireEvent.click(screen.getByRole('button', { name: 'Save pack tuning' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('packTuneMoves', { key: pack.key, values: { 'flick-ms': 100 } }));
});

it('updates older moves only when asked and offers a fresh copy of an edited one', async () => {
  const command = vi.fn().mockResolvedValue({ message: 'Updated.' });
  const old = { version: '1.0.0', manifestSha256: 'b'.repeat(64) };
  render(<ControllerPage state={setup([added('scripts/cross.lua', old), added('scripts/hop.lua', { ...old, edited: true })])}
    status={previewState.controller.status} command={command} initialPackId="test-moves" />);
  expect(screen.getByRole('checkbox', { name: 'Hop: add a fresh copy' })).toBeTruthy();
  expect(command).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole('button', { name: 'Update moves' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('packUpdateMoves', { key: pack.key }));
});

it('opens the pack from its game in Plugins and Marketplace', () => {
  const open = vi.fn();
  const entries = [{ id: 'test-moves', name: 'Test moves', description: 'Common moves', author: 'Author', version: '1.1.0', kind: 'script' as const, gameId: 'test-game', installed: true, tags: [] }];
  render(<PluginsPage marketplace={{ entries }} controllerPacks={[other, pack]} openControllerPacks={open} openMarketplace={vi.fn()} />);
  fireEvent.click(screen.getByRole('button', { name: 'Set up moves' }));
  expect(open).toHaveBeenLastCalledWith('test-moves');
  cleanup(); open.mockClear();
  // A pack imported from a folder has no catalog entry.
  render(<PluginsPage marketplace={{ entries: [] }} controllerPacks={[pack]} openControllerPacks={open} openMarketplace={vi.fn()} />);
  fireEvent.click(screen.getByRole('button', { name: 'Set up moves' }));
  expect(open).toHaveBeenLastCalledWith('test-moves');
  cleanup(); open.mockClear();
  render(<MarketplacePage state={{ loaded: true, entries }} controllerPacks={[pack]} openControllerPacks={open} command={vi.fn()} />);
  fireEvent.click(screen.getByRole('button', { name: 'Set up moves' }));
  expect(open).toHaveBeenLastCalledWith('test-moves');
});
