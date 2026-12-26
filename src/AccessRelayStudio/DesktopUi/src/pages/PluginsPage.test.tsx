// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { PluginsPage } from './PluginsPage';

afterEach(cleanup);
const pack = { id: 'sample', name: 'Sample', kind: 'script' as const, version: '2.0.0',
  installedVersion: '1.0.0', installed: true, description: 'A script', author: 'Publisher' };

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
