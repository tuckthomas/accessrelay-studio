import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { App } from '../../App';
import { previewState } from '../../api';
import { HistoryStorage } from './HistoryStorage';

const command = vi.hoisted(() => vi.fn());
vi.mock('../../api', async original => ({
  ...await original<typeof import('../../api')>(), isDesignPreview: true,
  desktop: { command, subscribe: () => () => {} },
}));

const available = {state: 'ready', owners: [{id: 'practice', name: 'Practice', count: 7}]};
const click = (name: string) => fireEvent.click(screen.getByRole('button', {name}));
afterEach(() => { cleanup(); command.mockReset(); });

describe('gameplay history storage', () => {
  it('only submits a clear after confirmation and includes the displayed owner and exact count', async () => {
    command.mockResolvedValue(available);
    render(<HistoryStorage />);
    fireEvent.click(await screen.findByRole('button', {name: 'Clear Practice history (7)'}));
    click('Cancel');
    expect(command).toHaveBeenCalledTimes(1);
    click('Clear Practice history (7)');
    click('Clear history');
    await screen.findByText(/Original files are unchanged/);
    expect(command.mock.calls).toEqual([
      ['vision.historyOverview'],
      ['vision.historyClearOwner', {owner: 'practice', count: 7, confirmed: true}],
      ['vision.historyOverview'],
    ]);
  });

  it('keeps mutation and backup disabled during recovery and reports the refreshed backup name', async () => {
    command.mockResolvedValueOnce({ ...available, state: 'unavailable', recoveryPending: true })
      .mockImplementation(async (name: string) => name === 'vision.historyBackup'
        ? {state: 'ready', fileName: 'Backup-fixture.db'} : available);
    render(<HistoryStorage />);
    await screen.findByText(/Recovery is pending/);
    for (const name of ['Save database backup', 'Clear Practice history (7)', 'Open history folder'])
      expect((screen.getByRole('button', {name}) as HTMLButtonElement).disabled).toBe(true);
    click('Refresh history');
    await waitFor(() => expect((screen.getByRole('button', {name: 'Save database backup'}) as HTMLButtonElement).disabled).toBe(false));
    click('Save database backup');
    await screen.findByText('Backup saved as Backup-fixture.db.');
    expect(command.mock.calls.map(([name]) => name)).toEqual([
      'vision.historyOverview', 'vision.historyOverview', 'vision.historyBackup', 'vision.historyOverview',
    ]);
  });

  it('publishes Settings without a plugin owner before the first history read after an add-on', async () => {
    const state: any = structuredClone(previewState);
    state.vision.plugins = [{id: 'practice', name: 'Practice'}];
    state.vision.selectedPluginId = 'practice';
    state.vision.status = {session: {running: true}};
    state.gamePlugins = [{id: 'practice', packageId: 'practice', version: '1.0', uiModule: ''}];
    command.mockImplementation(async (name: string) => name === 'app.bootstrap' ? state
      : name === 'vision.historyOverview' ? available : null);
    render(<App />);
    const nav = await screen.findByRole('navigation', {name: 'Workspace tabs'}, {timeout: 10000});
    fireEvent.click(within(nav).getByRole('button', {name: /Practice \(Running\)/}));
    await screen.findByRole('heading', {name: 'Practice'}, {timeout: 10000});
    click('Settings');
    fireEvent.click(await screen.findByText('Diagnostics', {}, {timeout: 10000}));
    await screen.findByText('Gameplay history', {}, {timeout: 10000});
    const calls = command.mock.calls;
    const addon = calls.findIndex(([name, args]) => name === 'app.page' && args.page === 'gameAddon' && args.pluginId === 'practice');
    const settings = calls.findIndex(([name, args]) => name === 'app.page' && args.page === 'settings');
    const history = calls.findIndex(([name]) => name === 'vision.historyOverview');
    expect(addon).toBeGreaterThanOrEqual(0);
    expect(settings).toBeGreaterThan(addon);
    expect(calls[settings][1]).not.toHaveProperty('pluginId');
    expect(history).toBeGreaterThan(settings);
    expect(calls[history]).toEqual(['vision.historyOverview']);
  }, 30000);
});
