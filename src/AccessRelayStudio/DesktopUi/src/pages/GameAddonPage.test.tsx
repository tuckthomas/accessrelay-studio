import { cleanup, render } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import type { CommandFn, GameUiModule } from '../game-plugins/api';
import { GamePluginProvider } from '../game-plugins/registry';
import { GameAddonPage } from './GameAddonPage';

afterEach(cleanup);

const HISTORY = ['historyPage', 'historyAggregate', 'historyDetail', 'historyEvidence', 'historyEvidenceOpen'];

function open() {
  const seen: CommandFn[] = [];
  const Page: GameUiModule['VisionWorkspace'] = ({ command }) => { seen.push(command); return <p>Add-on</p>; };
  const command = vi.fn(async () => ({ state: 'ready' }));
  const initial = { shown: { VisionWorkspace: Page }, second: { VisionWorkspace: Page } };
  // Another add-on is running, so opening this page did not select it.
  const view = (pluginId: string, status = {}) => <GamePluginProvider initial={initial}>
    <GameAddonPage addon={{ gameId: 'game', pluginId }} command={command} onBack={() => {}} status={status}
      state={{ plugins: [{ id: 'shown' }, { id: 'second' }, { id: 'selected' }], selectedPluginId: 'selected' }} />
  </GamePluginProvider>;
  const page = render(view('shown'));
  return { command, seen, show: (pluginId: string, status?: object) => page.rerender(view(pluginId, status)) };
}

it.each(HISTORY)('reads the add-on on screen for %s, whatever the add-on asked for', async action => {
  const { command, seen } = open();
  const asked = { table: 'Shots', limit: 50, pluginId: 'selected' };
  for (const args of [asked, { ...asked, pluginId: null }, { table: 'Shots', limit: 50 }]) {
    await seen.at(-1)!(action, args);
    expect(command).toHaveBeenLastCalledWith(action, { table: 'Shots', limit: 50, pluginId: 'shown' });
  }
  await seen.at(-1)!(action);
  expect(command).toHaveBeenLastCalledWith(action, { pluginId: 'shown' });
  expect(asked.pluginId).toBe('selected');
});

it('follows the page to another add-on and keeps one command while the status changes', async () => {
  const { command, seen, show } = open();
  show('shown', { session: { running: true } });
  expect(new Set(seen).size).toBe(1);
  show('second');
  await seen.at(-1)!('historyPage', { pluginId: 'shown' });
  expect(command).toHaveBeenLastCalledWith('historyPage', { pluginId: 'second' });
});

it('leaves every other request as the add-on sent it, and returns the answer', async () => {
  const { command, seen } = open();
  const args = { id: 'selected' };
  expect(await seen[0]('pluginSelect', args)).toEqual({ state: 'ready' });
  expect(command).toHaveBeenLastCalledWith('pluginSelect', args);
  await seen[0]('feedbackHistoryRead');
  expect(command.mock.lastCall).toEqual(['feedbackHistoryRead', undefined]);
});
