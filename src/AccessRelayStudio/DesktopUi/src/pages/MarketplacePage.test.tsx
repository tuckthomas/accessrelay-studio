// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MarketplacePage } from './MarketplacePage';
import { selectValue } from '../select-test-helper';

afterEach(cleanup);
const entries = [
  { id: 'pulse', name: 'Pulse script', description: 'A script', author: 'Example author', version: '1.0.0', kind: 'script', license: '0BSD', tags: ['switch'], installed: false },
  { id: 'switch-kit', name: 'Switch plugin', description: 'A plugin', author: 'Example author', version: '1.0.0', kind: 'plugin', license: '0BSD', tags: ['switch'], installed: true }
];

it('loads Marketplace on opening and requests only the chosen package for installation', async () => {
  const command = vi.fn().mockImplementation(async action => ({ loaded: true, entries: entries.map(entry => ({ ...entry, installed: action === 'install' || entry.installed })) }));
  render(<MarketplacePage state={{ loaded: false }} command={command} />);
  await screen.findByRole('heading', { name: 'Pulse script' });
  expect(command).toHaveBeenCalledWith('refresh', undefined);
  fireEvent.click(screen.getByRole('button', { name: 'Install' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', { id: 'pulse', version: '1.0.0' }));
  await screen.findByText(/Package installed. Open Controller/);
  expect(command.mock.calls.some(([action]) => ['outputStart', 'scriptsSet', 'profileCreate'].includes(action))).toBe(false);
});

it('groups game add-ons onto a game card with cover art provided by the add-on and opens the bespoke Demo Adventure page when installed', async () => {
  const command = vi.fn(), openGameAddon = vi.fn().mockResolvedValue(null), openTraining = vi.fn().mockResolvedValue(null);
  const coverUrl = 'https://media.accessrelay.test/marketplace/cover/example-hash';
  render(<MarketplacePage state={{
    loaded: true,
    entries: [{ ...entries[1], id: 'sample-key', name: 'Demo Adventure', kind: 'training-plugin', gameId: 'sample-key', installed: true, trainingPluginId: 'sample-key', coverUrl }]
  }} command={command} openGameAddon={openGameAddon} openTraining={openTraining} />);

  const cover = screen.getByRole('img', { name: 'Demo Adventure cover art' }) as HTMLImageElement;
  expect(cover.getAttribute('src')).toBe(coverUrl);
  const openButton = screen.getByRole('button', { name: 'Open Demo Adventure' });
  expect(openButton.textContent).toBe('Open');
  fireEvent.click(openButton);
  await waitFor(() => expect(openGameAddon).toHaveBeenCalledWith({ gameId: 'sample-key', pluginId: 'sample-key', title: 'Demo Adventure', coverUrl }));

  fireEvent.click(screen.getByRole('button', { name: 'Open training' }));
  await waitFor(() => expect(openTraining).toHaveBeenCalledWith('sample-key'));
  expect(screen.getByRole('button', { name: /Source/ })).toBeTruthy();
  expect(command).not.toHaveBeenCalled();
});

it('opens a validated installed game while the catalog is loading and after an offline failure', async () => {
  let fail!: () => void;
  const command = vi.fn(() => new Promise((_, reject) => { fail = () => reject(new Error('Catalog offline')); }));
  const openGameAddon = vi.fn().mockResolvedValue(null);
  const local = { id: 'example-game', packageId: 'example-game', version: '2.1.16' };
  const props = { installedPlugins: [{ id: local.id, name: 'Example Game' }], gameDescriptors: [local],
    command, openGameAddon };
  const { rerender } = render(<MarketplacePage state={{ loaded: false }} {...props} />);
  const game = screen.getByRole('button', { name: 'Open Example Game' });
  expect((game as HTMLButtonElement).disabled).toBe(false);
  fail();
  await screen.findByText('Catalog offline');
  fireEvent.click(game);
  await waitFor(() => expect(openGameAddon).toHaveBeenCalledWith(expect.objectContaining({ pluginId: local.id })));
  expect(screen.queryByRole('button', { name: 'Install' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Source' })).toBeNull();
  rerender(<MarketplacePage {...props} state={{ loaded: true, entries: [{ ...entries[1], ...local,
    installed: true, gameId: local.id, kind: 'training-plugin', trainingPluginId: local.id }] }} />);
  await screen.findByRole('button', { name: /Source/ });
  expect(screen.getAllByRole('button', { name: 'Open Example Game' })).toHaveLength(1);
});

it('filters scripts/plugins using shared controls and offers no second install', () => {
  const command = vi.fn();
  render(<MarketplacePage state={{ loaded: true, entries }} command={command} />);
  selectValue(screen.getByRole('combobox', { name: 'Category' }), 'plugin');
  expect(screen.queryByRole('heading', { name: 'Pulse script' })).toBeNull();
  expect(screen.getByText('Installed')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Install' })).toBeNull();
  fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'missing' } });
  expect(screen.getByText('No matching add-ons')).toBeTruthy();
  expect(command).not.toHaveBeenCalled();
});

it('requires explicit installation before opening a game add-on and filters every content type', async () => {
  const command = vi.fn().mockResolvedValue(null), openGameAddon = vi.fn(), openTraining = vi.fn();
  const training = { ...entries[0], id: 'example-game-training', name: 'Example Training', kind: 'training-plugin', gameId: 'example-game', installed: false };
  render(<MarketplacePage state={{ loaded: true, entries: [...entries, training,
    { ...entries[0], id: 'profile', name: 'Controller config', kind: 'controller-profile', gameId: 'another-game', installed: false }] }}
    command={command} openGameAddon={openGameAddon} openTraining={openTraining} />);

  expect(screen.queryByRole('button', { name: 'Open Example Game' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Open training' })).toBeNull();

  selectValue(screen.getByRole('combobox', { name: 'Category' }), 'training-plugin');
  expect(screen.getByRole('heading', { name: 'Example Training' })).toBeTruthy();
  expect(screen.queryByRole('heading', { name: 'Pulse script' })).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Install' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', { id: training.id, version: training.version }));
  expect(openGameAddon).not.toHaveBeenCalled();
  expect(openTraining).not.toHaveBeenCalled();

  selectValue(screen.getByRole('combobox', { name: 'Category' }), 'controller-profile');
  expect(screen.getByRole('heading', { name: 'Controller config' })).toBeTruthy();
  selectValue(screen.getByRole('combobox', { name: 'Game' }), 'example-game');
  expect(screen.queryByRole('heading', { name: 'Controller config' })).toBeNull();
});

it('keeps Open Example Game available and offers Update instead of Install when a newer repo version exists', async () => {
  const command = vi.fn().mockResolvedValue(null), openGameAddon = vi.fn();
  render(<MarketplacePage state={{
    loaded: true,
    entries: [{ ...entries[1], id: 'example-game', name: 'Example Game', kind: 'training-plugin', gameId: 'example-game',
      version: '2.1.1', installed: true, installedVersion: '2.1.0', updateAvailable: true, trainingPluginId: 'example-game' }]
  }} command={command} openGameAddon={openGameAddon} />);

  expect(screen.queryByRole('button', { name: 'Install' })).toBeNull();
  expect(screen.getByRole('button', { name: 'Open Example Game' }).textContent).toBe('Open');
  fireEvent.click(screen.getByRole('button', { name: 'Update to 2.1.1' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', { id: 'example-game', version: '2.1.1' }));
});

it('indexes and filters plugins by gameName even when the game name is omitted from title', () => {
  const command = vi.fn();
  render(<MarketplacePage state={{
    loaded: true,
    entries: [
      { ...entries[1], id: 'sample-a', name: 'Feature A', gameId: 'sample-a', gameName: 'Sample Title', tags: ['action'] },
      { ...entries[1], id: 'sample-b', name: 'Feature B', gameId: 'sample-b', gameName: 'Sample Title', tags: ['utility'] },
      { ...entries[1], id: 'other-c', name: 'Feature C', gameId: 'other-c', gameName: 'Other Title', tags: ['utility'] },
    ],
  }} command={command} />);

  fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'Sample Title' } });
  expect(screen.getByRole('heading', { name: 'Feature A' })).toBeTruthy();
  expect(screen.getByRole('heading', { name: 'Feature B' })).toBeTruthy();
  expect(screen.queryByRole('heading', { name: 'Feature C' })).toBeNull();

  fireEvent.change(screen.getByRole('searchbox'), { target: { value: '' } });
  selectValue(screen.getByRole('combobox', { name: 'Game' }), 'Sample Title');
  expect(screen.getByRole('heading', { name: 'Feature A' })).toBeTruthy();
  expect(screen.getByRole('heading', { name: 'Feature B' })).toBeTruthy();
  expect(screen.queryByRole('heading', { name: 'Feature C' })).toBeNull();
});

const offers = [
  ...entries.map((entry, i) => ({ ...entry, installed: true, installedVersion: '1.0.0',
    version: '1.0.1', manifestSha256: (i ? 'b' : 'a').repeat(64), updateAvailable: true })),
  { ...entries[0], id: 'new-addon', name: 'New listing', installed: false },
];

it('discovers updates without permission to install and applies only checked manifests', async () => {
  const catalog = { loaded: true, entries: offers };
  const command = vi.fn().mockResolvedValue(catalog);
  render(<MarketplacePage state={{ loaded: false }} command={command} />);
  await screen.findByText('Available updates');
  expect(command.mock.calls.map(call => call[0])).toEqual(['refresh']);
  expect(screen.getByRole('button', { name: 'Update selected (0)' })).toHaveProperty('disabled', true);
  expect(screen.getAllByRole('checkbox')).toHaveLength(3);
  fireEvent.click(screen.getByRole('checkbox', { name: /Switch plugin/ }));
  fireEvent.click(screen.getByRole('button', { name: 'Update selected (1)' }));
  await screen.findByText('Updated Switch plugin.');
  expect(command.mock.calls.slice(1)).toEqual([['install', { id: 'switch-kit', version: '1.0.1', manifestSha256: 'b'.repeat(64) }]]);
});

it('updates several packages serially, reports a partial failure and leaves the failed update available', async () => {
  const command = vi.fn().mockRejectedValueOnce(new Error('Busy')).mockResolvedValueOnce({ loaded: true, entries: [offers[0]] });
  render(<MarketplacePage state={{ loaded: true, entries: offers }} command={command} />);
  fireEvent.click(screen.getByRole('checkbox', { name: 'Select all updates' }));
  fireEvent.click(screen.getByRole('button', { name: 'Update selected (2)' }));
  await screen.findByText(/Could not update Pulse script.*Busy/);
  expect(screen.getByText('Updated Switch plugin.')).toBeTruthy();
  expect(screen.getByRole('button', { name: 'Update to 1.0.1' })).toHaveProperty('disabled', false);
  expect(command.mock.calls.map(call => call[1].id)).toEqual(['pulse', 'switch-kit']);
});

it('resets a selection when the listing changes, even with the same ID and version', async () => {
  const command = vi.fn();
  const page = render(<MarketplacePage state={{ loaded: true, entries: offers }} command={command} />);
  fireEvent.click(screen.getByRole('checkbox', { name: /Pulse script/ }));
  page.rerender(<MarketplacePage state={{ loaded: true, entries: [{ ...offers[0], manifestSha256: 'e'.repeat(64) }, offers[1]] }} command={command} />);
  await waitFor(() => expect(screen.getByRole('button', { name: 'Update selected (0)' })).toHaveProperty('disabled', true));
  expect(command).not.toHaveBeenCalled();
});
