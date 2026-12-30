// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { PluginsPage } from './PluginsPage';
import { GameAddonPage } from './GameAddonPage';

afterEach(cleanup);
const pack = { id: 'sample', name: 'Sample', kind: 'script' as const, version: '2.0.0',
  installedVersion: '1.0.0', installed: true, description: 'A script', author: 'Publisher' };

it('shows shared library art on independent local add-ons and refreshes an open page on account changes', () => {
  const coverUrl = 'https://store-images.s-microsoft.com/image/poster?w=400&q=80';
  const plugins = [{ id: 'assist', name: 'Assist' }, { id: 'timing', name: 'Timing' }];
  const descriptors = plugins.map(({ id }) => ({ id, packageId: id, version: '1.0.0', coverUrl }));
  const { rerender } = render(<PluginsPage installedPlugins={plugins} gameDescriptors={descriptors} openMarketplace={vi.fn()} />);
  expect(screen.getAllByRole('img', { name: /cover art/ }).map(image => image.getAttribute('src'))).toEqual([coverUrl, coverUrl]);
  const page = (url: string | null) => <GameAddonPage state={{ plugins }} command={vi.fn()} onBack={vi.fn()}
    addon={{ pluginId: 'assist', gameId: 'assist', title: 'Assist' }} gameDescriptors={[{ id: 'assist', coverUrl: url }]} />;
  rerender(page(null));
  expect(screen.queryByRole('img', { name: 'Assist cover art' })).toBeNull();
  rerender(page(coverUrl));
  fireEvent.error(screen.getByRole('img', { name: 'Assist cover art' }));
  expect(screen.queryByRole('img', { name: 'Assist cover art' })).toBeNull();
  rerender(page(coverUrl + '&v=2'));
  expect(screen.getByRole('img', { name: 'Assist cover art' }).getAttribute('src')).toBe(coverUrl + '&v=2');
  rerender(page(null));
  expect(screen.queryByRole('img', { name: 'Assist cover art' })).toBeNull();
});

it('requires confirmation and sends the installed version, keeping failed removals visible', async () => {
  const uninstall = vi.fn().mockRejectedValueOnce(new Error('Stop playback first.'));
  render(<PluginsPage marketplace={{ entries: [pack] }} openMarketplace={vi.fn()} uninstall={uninstall} />);
  const icon = screen.getByRole('button', { name: 'Uninstall Sample' });
  expect(icon.tagName).toBe('svg');
  expect(icon.closest('button')).toBeNull();
  expect(icon.querySelector('title')?.textContent).toBe('Uninstall');
  expect(icon.tabIndex).toBe(0);
  fireEvent.keyDown(icon, { key: 'Enter' });
  fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
  expect(uninstall).not.toHaveBeenCalled();
  fireEvent.click(icon);
  fireEvent.click(screen.getByRole('button', { name: 'Uninstall' }));
  expect(await screen.findByText('Stop playback first.')).toBeTruthy();
  expect(uninstall).toHaveBeenCalledWith('sample', '1.0.0');
});

it('selects one package on a shared game card and exposes offline workspaces', async () => {
  const uninstall = vi.fn().mockResolvedValue({});
  render(<PluginsPage marketplace={{ entries: [{ ...pack, gameId: 'example' },
    { ...pack, gameId: 'example', id: 'second', name: 'Second' }] }}
    workspaceDescriptors={[{ id: 'workspace', packageId: 'local', name: 'Workshop', version: '1',
      sidebarPage: { id: 'desk', label: 'Desk', icon: 'code' } }]}
    openMarketplace={vi.fn()} uninstall={uninstall} />);
  expect(screen.getByRole('button', { name: 'Uninstall Workshop' })).toBeTruthy();
  fireEvent.click(screen.getAllByRole('button', { name: /^Uninstall / })[0]);
  fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Second' }));
  fireEvent.click(screen.getByRole('button', { name: 'Uninstall' }));
  await waitFor(() => expect(uninstall).toHaveBeenCalledWith('second', '1.0.0'));
  expect(uninstall).toHaveBeenCalledTimes(1);
});

it('labels local and listed add-ons by game and opens each by its own ID', async () => {
  const open = vi.fn().mockResolvedValue(null);
  const installedPlugins = [{ id: 'one', name: 'Assist' }, { id: 'two', name: 'Timing' }];
  const listed = { ...pack, id: 'one', name: 'Assist', gameId: 'one', gameName: 'Sample Game' };
  const named = { ...pack, id: 'combo', name: 'Another Game Assist', gameId: 'combo', gameName: 'Another Game' };
  render(<PluginsPage marketplace={{ entries: [listed, named] }} installedPlugins={installedPlugins}
    gameDescriptors={[{ id: 'two', packageId: 'two', version: '1', gameName: 'Sample Game' }]}
    openMarketplace={vi.fn()} openGameAddon={open} />);
  expect(screen.getByRole('heading', { name: 'Another Game Assist', level: 3 })).toBeTruthy();
  for (const { id, name } of installedPlugins) {
    const title = 'Sample Game — ' + name;
    expect(screen.getByRole('heading', { name: title, level: 3 })).toBeTruthy();
    expect(screen.queryByRole('heading', { name })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Open ' + title }));
    await waitFor(() => expect(open).toHaveBeenCalledWith({ gameId: id, pluginId: id, title: name }));
  }
});

it('renders cover artwork on installed general add-ons and offline workspaces', () => {
  const ytCover = 'https://media.accessrelay.test/marketplace/cover/youtube-audio/1.0.2';
  const wsCover = 'https://plugins.accessrelay.test/plugins/development-workshop/abc/data/cover.webp';
  render(
    <PluginsPage
      marketplace={{ entries: [{ ...pack, id: 'youtube-audio', name: 'YouTube links for Voice', kind: 'plugin', coverUrl: ytCover }] }}
      workspaceDescriptors={[{
        id: 'development-workshop', packageId: 'development-workshop', name: 'Development Workshop',
        version: '1.0.4', coverUrl: wsCover, sidebarPage: { id: 'development', label: 'Development', icon: 'code' },
      }]}
      openMarketplace={vi.fn()}
    />
  );
  const ytCard = screen.getByRole('heading', { name: 'YouTube links for Voice' }).closest('.marketplace-card')!;
  const wsCard = screen.getByRole('heading', { name: 'Development Workshop' }).closest('.marketplace-card')!;
  expect(ytCard.querySelector('img')?.getAttribute('src')).toBe(ytCover);
  expect(wsCard.querySelector('img')?.getAttribute('src')).toBe(wsCover);
});
