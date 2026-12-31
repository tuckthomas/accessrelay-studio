// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MarketplacePage } from './MarketplacePage';
import { selectValue } from '../select-test-helper';

const postNotification = vi.fn();
vi.mock('../NotificationCenter', () => ({ postNotification: (...args: any[]) => postNotification(...args) }));

beforeEach(() => { postNotification.mockClear(); });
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
  await waitFor(() => expect(postNotification).toHaveBeenCalledWith(expect.stringMatching(/Package installed\. Open Controls/), { tone: 'success', title: 'Marketplace' }));
  expect(command.mock.calls.some(([action]) => ['outputStart', 'scriptsSet', 'profileCreate'].includes(action))).toBe(false);
});

it('shows library art and opens the add-on without retaining an account-specific URL in the tab', async () => {
  const command = vi.fn(), openGameAddon = vi.fn().mockResolvedValue(null);
  const coverUrl = 'https://store-images.s-microsoft.com/image/example?w=400&q=80';
  render(<MarketplacePage state={{
    loaded: true,
    entries: [{ ...entries[1], id: 'sample-key', name: 'Demo Adventure', kind: 'training-plugin', gameId: 'sample-key', installed: true, trainingPluginId: 'sample-key', coverUrl }]
  }} command={command} openGameAddon={openGameAddon} />);

  const cover = screen.getByRole('img', { name: 'Demo Adventure cover art' }) as HTMLImageElement;
  expect(cover.getAttribute('src')).toBe(coverUrl);
  const openButton = screen.getByRole('button', { name: 'Open Demo Adventure' });
  expect(openButton.textContent).toBe('Open');
  fireEvent.click(openButton);
  await waitFor(() => expect(openGameAddon).toHaveBeenCalledWith({ gameId: 'sample-key', pluginId: 'sample-key', title: 'Demo Adventure' }));

  expect(screen.queryByRole('button', { name: 'Open training' })).toBeNull();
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
  await waitFor(() => expect(postNotification).toHaveBeenCalledWith('Catalog offline', { tone: 'danger', title: 'Marketplace' }));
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
  const command = vi.fn().mockResolvedValue(null), openGameAddon = vi.fn();
  const training = { ...entries[0], id: 'example-game-training', name: 'Example Training', kind: 'training-plugin', gameId: 'example-game', installed: false };
  render(<MarketplacePage state={{ loaded: true, entries: [...entries, training,
    { ...entries[0], id: 'profile', name: 'Controller config', kind: 'controller-profile', gameId: 'another-game', installed: false }] }}
    command={command} openGameAddon={openGameAddon} />);

  expect(screen.queryByRole('button', { name: 'Open Example Game' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Open training' })).toBeNull();

  selectValue(screen.getByRole('combobox', { name: 'Category' }), 'training-plugin');
  expect(screen.getByRole('heading', { name: 'Example Training' })).toBeTruthy();
  expect(screen.queryByRole('heading', { name: 'Pulse script' })).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Install' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', { id: training.id, version: training.version }));
  expect(openGameAddon).not.toHaveBeenCalled();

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
  expect(screen.getByRole('heading', { name: 'Sample Title — Feature A', level: 3 })).toBeTruthy();
  expect(screen.getByRole('heading', { name: 'Sample Title — Feature B', level: 3 })).toBeTruthy();
  expect(screen.queryByRole('heading', { name: 'Other Title — Feature C' })).toBeNull();

  fireEvent.change(screen.getByRole('searchbox'), { target: { value: '' } });
  selectValue(screen.getByRole('combobox', { name: 'Game' }), 'Sample Title');
  expect(screen.getByRole('heading', { name: 'Sample Title — Feature A', level: 3 })).toBeTruthy();
  expect(screen.getByRole('heading', { name: 'Sample Title — Feature B', level: 3 })).toBeTruthy();
  expect(screen.queryByRole('heading', { name: 'Other Title — Feature C' })).toBeNull();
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
  expect(screen.getAllByRole('checkbox', { name: /Select all updates|Pulse script|Switch plugin/ })).toHaveLength(3);
  fireEvent.click(screen.getByRole('checkbox', { name: /Switch plugin/ }));
  fireEvent.click(screen.getByRole('button', { name: 'Update selected (1)' }));
  await waitFor(() => expect(postNotification).toHaveBeenCalledWith('Updated Switch plugin.', { tone: 'success', title: 'Marketplace' }));
  expect(command.mock.calls.slice(1)).toEqual([['install', { id: 'switch-kit', version: '1.0.1', manifestSha256: 'b'.repeat(64) }]]);
});

it('updates several packages serially, reports a partial failure and leaves the failed update available', async () => {
  const command = vi.fn().mockRejectedValueOnce(new Error('Busy')).mockResolvedValueOnce({ loaded: true, entries: [offers[0]] });
  render(<MarketplacePage state={{ loaded: true, entries: offers }} command={command} />);
  fireEvent.click(screen.getByRole('checkbox', { name: 'Select all updates' }));
  fireEvent.click(screen.getByRole('button', { name: 'Update selected (2)' }));
  await waitFor(() => expect(postNotification).toHaveBeenCalledWith(expect.stringMatching(/Could not update Pulse script.*Busy/), { tone: 'danger', title: 'Marketplace' }));
  expect(postNotification).toHaveBeenCalledWith('Updated Switch plugin.', { tone: 'success', title: 'Marketplace' });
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

it('hides installed entries, local games and update offers while retaining search results', () => {
  const installed = { ...entries[1], updateAvailable: true, installedVersion: '0.9.0' };
  render(<MarketplacePage state={{ loaded: true, entries: [entries[0], installed] }} command={vi.fn()}
    installedPlugins={[{ id: 'local', name: 'Local game' }]}
    gameDescriptors={[{ id: 'local', packageId: 'local', version: '1.0.0' }]} />);
  const toggle = screen.getByRole('checkbox', { name: 'Show Installed Addons' });
  expect(toggle).toHaveProperty('checked', true);
  expect(screen.getByText('Switch plugin update')).toBeTruthy();
  expect(screen.getByText('Installed on this PC')).toBeTruthy();
  fireEvent.click(toggle);
  expect(screen.queryByText('Switch plugin')).toBeNull();
  expect(screen.queryByText('Switch plugin update')).toBeNull();
  expect(screen.queryByText('Installed on this PC')).toBeNull();
  expect(screen.getByText('Pulse script')).toBeTruthy();
  fireEvent.click(toggle);
  expect(screen.getByText('Switch plugin update')).toBeTruthy();
});

it('prompts to install missing prerequisites in dependency order and cancels cleanly', async () => {
  const h = (ch: string) => ch.repeat(64);
  const base = { author: 'Example author', version: '1.0.0', kind: 'plugin' as const, license: '0BSD', tags: ['sample'], gameName: 'Sample Game', nativeCode: true };
  const catalog = {
    loaded: true,
    entries: [
      { ...base, id: 'core-a', name: 'Core A', description: 'Base A', gameId: 'core-a', installed: true, manifestSha256: h('a') },
      { ...base, id: 'core-b', name: 'Core B', description: 'Base B', gameId: 'core-b', installed: false, manifestSha256: h('b') },
      { ...base, id: 'mid-c', name: 'Mid C', description: 'Depends on Core B', gameId: 'mid-c', installed: false, manifestSha256: h('c'), prerequisites: ['core-b'] },
      { ...base, id: 'top-d', name: 'Top D', description: 'Top add-on', gameId: 'top-d', installed: false, manifestSha256: h('d'), prerequisites: ['core-a', 'mid-c'] },
    ],
  };
  const command = vi.fn().mockImplementation(async () => ({
    loaded: true,
    entries: catalog.entries.map(item => ({ ...item, installed: true })),
  }));
  render(<MarketplacePage state={catalog} command={command} />);

  const topCard = screen.getByRole('heading', { name: 'Sample Game — Top D' }).closest('.marketplace-card')!;
  fireEvent.click(topCard.querySelector('button.button-primary')!);
  await screen.findByText('Install Top D and required add-ons?');
  const dialog = screen.getByRole('dialog');
  expect(within(dialog).getByText(/Agreeing to install Top D/)).toBeTruthy();
  expect(within(dialog).queryByText('Core A')).toBeNull();
  expect(within(dialog).getByText('Core B')).toBeTruthy();
  expect(within(dialog).getByText('Mid C')).toBeTruthy();

  fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
  expect(command).not.toHaveBeenCalled();

  fireEvent.click(topCard.querySelector('button.button-primary')!);
  await screen.findByText('Install Top D and required add-ons?');
  fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Install all' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', {
    id: 'top-d',
    version: '1.0.0',
    manifestSha256: h('d'),
    prerequisites: [
      { id: 'core-b', version: '1.0.0', manifestSha256: h('b') },
      { id: 'mid-c', version: '1.0.0', manifestSha256: h('c') },
    ],
  }));
  await waitFor(() => expect(postNotification).toHaveBeenCalledWith(expect.stringMatching(/Installed Core B, Mid C, Top D/), { tone: 'success', title: 'Marketplace' }));
});

it('installs directly without modal when all prerequisites are already installed', async () => {
  const h = (ch: string) => ch.repeat(64);
  const catalog = {
    loaded: true,
    entries: [
      { id: 'core-a', name: 'Core A', description: 'Base A', author: 'A', version: '1.0.0', kind: 'plugin', license: '0BSD', tags: [], installed: true, manifestSha256: h('a') },
      { id: 'top-d', name: 'Top D', description: 'Top add-on', author: 'A', version: '1.0.0', kind: 'plugin', license: '0BSD', tags: [], installed: false, manifestSha256: h('d'), prerequisites: ['core-a'] },
    ],
  };
  const command = vi.fn().mockResolvedValue({
    loaded: true,
    entries: catalog.entries.map(item => ({ ...item, installed: true })),
  });
  render(<MarketplacePage state={catalog} command={command} />);
  fireEvent.click(screen.getByRole('button', { name: 'Install' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', {
    id: 'top-d',
    version: '1.0.0',
    manifestSha256: h('d'),
  }));
  expect(screen.queryByText('Install Top D and required add-ons?')).toBeNull();
});

it('keeps separate titles and one game filter for offline add-ons sharing a game', () => {
  const plugins = [{ id: 'one', name: 'Assist' }, { id: 'two', name: 'Timing' }];
  const gameDescriptors = plugins.map(({ id }) => ({ id, packageId: id, version: '1', gameName: 'Sample Game' }));
  render(<MarketplacePage state={{ loaded: true, entries: [] }} installedPlugins={plugins}
    gameDescriptors={gameDescriptors} command={vi.fn()} openGameAddon={vi.fn()} />);
  fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'Sample Game' } });
  selectValue(screen.getByRole('combobox', { name: 'Game' }), 'Sample Game');
  for (const plugin of plugins) {
    expect(screen.getByRole('heading', { name: 'Sample Game — ' + plugin.name, level: 3 })).toBeTruthy();
    expect(screen.queryByRole('heading', { name: plugin.name })).toBeNull();
  }
});

it('renders cover images and per-card Update buttons on general add-ons (with and without Open)', async () => {
  const h = (ch: string) => ch.repeat(64);
  const ytCover = 'https://media.accessrelay.test/marketplace/cover/' + h('1');
  const wsCover = 'https://media.accessrelay.test/marketplace/cover/' + h('2');
  const command = vi.fn().mockResolvedValue({ loaded: true, entries: [] });
  const openWorkspace = vi.fn();
  render(
    <MarketplacePage
      state={{
        loaded: true,
        entries: [
          {
            id: 'youtube-audio', name: 'YouTube links for Voice', description: 'Audio source add-on',
            author: 'AccessRelay', version: '1.0.2', kind: 'plugin', license: '0BSD', tags: ['voice'],
            installed: true, installedVersion: '1.0.1', updateAvailable: true,
            manifestSha256: h('a'), coverUrl: ytCover,
          },
          {
            id: 'development-workshop', name: 'Development Workshop', description: 'Workspace add-on',
            author: 'AccessRelay', version: '1.0.4', kind: 'plugin', license: '0BSD', tags: ['dev'],
            installed: true, installedVersion: '1.0.3', updateAvailable: true,
            manifestSha256: h('b'), coverUrl: wsCover,
          },
        ],
      }}
      workspaceDescriptors={[{
        id: 'development-workshop', packageId: 'development-workshop', name: 'Development Workshop',
        version: '1.0.3', sidebarPage: { id: 'development', label: 'Development', icon: 'code' },
      }]}
      command={command}
      openWorkspace={openWorkspace}
    />
  );

  const ytCard = screen.getByRole('heading', { name: 'YouTube links for Voice' }).closest('.marketplace-card')!;
  const wsCard = screen.getByRole('heading', { name: 'Development Workshop' }).closest('.marketplace-card')!;
  expect(ytCard.querySelector('img')?.getAttribute('src')).toBe(ytCover);
  expect(wsCard.querySelector('img')?.getAttribute('src')).toBe(wsCover);
  expect(within(wsCard).getByRole('button', { name: 'Open Development' })).toBeTruthy();
  expect(within(wsCard).getByRole('button', { name: 'Update Development Workshop' })).toBeTruthy();

  fireEvent.click(within(ytCard).getByRole('button', { name: 'Update YouTube links for Voice' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', {
    id: 'youtube-audio', version: '1.0.2', manifestSha256: h('a'),
  }));
});

it('shows release notes in the single update card', () => {
  render(<MarketplacePage state={{
    loaded: true,
    entries: [{
      ...entries[1],
      id: 'sample-addon',
      name: 'Sample Add-on',
      version: '1.1.0',
      installed: true,
      installedVersion: '1.0.0',
      updateAvailable: true,
      manifestSha256: 'c'.repeat(64),
      updateChangelog: [{ version: '1.1.0', date: '2026-12-30', notes: '- Improved detection accuracy.' }],
    }],
  }} command={vi.fn()} />);

  expect(screen.getByText('Changelog')).toBeTruthy();
  expect(screen.getByText('v1.1.0', { selector: '.ui-disclosure-meta' })).toBeTruthy();
  expect(screen.getByText('Improved detection accuracy.')).toBeTruthy();
});

it('shows each update changelog including multi-version ranges in Available updates', () => {
  const command = vi.fn();
  render(<MarketplacePage state={{
    loaded: true,
    entries: [
      {
        ...entries[1],
        id: 'sample-trainer',
        name: 'Sample Trainer',
        version: '2.2.19',
        installed: true,
        installedVersion: '2.2.17',
        updateAvailable: true,
        manifestSha256: '1'.repeat(64),
        updateChangelog: [
          { version: '2.2.19', date: '2026-12-30', notes: '- Match Studio Elite paddle numbering.' },
          { version: '2.2.18', date: '2026-12-30', notes: '- Use Title Case for tab labels.' },
        ],
      },
      {
        ...entries[1],
        id: 'dribble-moves',
        name: 'Dribble Moves',
        version: '2.1.0',
        installed: true,
        installedVersion: '2.0.4',
        updateAvailable: true,
        manifestSha256: '2'.repeat(64),
        changelog: [
          { version: '2.1.0', date: '2026-12-30', notes: '- Merge Quick Stop into Dribble Moves.' },
        ],
      },
    ],
  }} command={command} />);

  expect(screen.getByText('2 releases')).toBeTruthy();
  expect(screen.getByText('Match Studio Elite paddle numbering.')).toBeTruthy();
  expect(screen.getByText('Use Title Case for tab labels.')).toBeTruthy();
  expect(screen.getByText('Merge Quick Stop into Dribble Moves.')).toBeTruthy();

  fireEvent.click(screen.getByRole('checkbox', { name: /Sample Trainer/ }));
  expect(screen.getByRole('button', { name: 'Update selected (1)' })).toHaveProperty('disabled', false);
});
