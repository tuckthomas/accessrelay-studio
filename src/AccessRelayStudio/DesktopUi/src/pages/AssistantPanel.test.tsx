// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { AssistantPanel } from './AssistantPanel';

vi.mock('../api', () => ({ isDesignPreview: false }));
afterEach(cleanup);

const draft = { id: 'one', group: 'Xbox streaming', takesEffect: 'Takes effect the next time you connect to the Xbox.', reason: '42 video packets arrived too late.',
  changes: [{ id: 'streamBuffer', label: 'Stream buffer', from: '25 ms (default)', to: '40 ms', help: 'You see the picture later.' }] };
const state = (value = {}) => ({ access: { enabled: true, drafts: true }, bridgeAvailable: true, drafts: [], settingDrafts: [draft], canUndo: false, ...value });
const click = async (name: string) => { await act(async () => { fireEvent.click(screen.getByRole('button', { name })); }); };

test('shows the whole suggestion before it is applied, then what changed and how to undo it', async () => {
  const command = vi.fn(async (action: string) => action === 'assistantApply' ? state({ settingDrafts: [], canUndo: true, lastSettings: draft })
    : state({ settingDrafts: [] }));
  render(<AssistantPanel initial={state()} command={command} />);
  const suggestion = within(screen.getByRole('region', { name: 'Suggested Xbox streaming changes' }));
  for (const text of ['Stream buffer', '25 ms (default) to 40 ms', '42 video packets arrived too late.', 'Stream buffer: You see the picture later.', draft.takesEffect])
    expect(suggestion.getByText(text)).toBeTruthy();
  expect(command).not.toHaveBeenCalled();
  await click('Apply changes');
  expect(command).toHaveBeenCalledWith('assistantApply', { id: 'one' });
  expect(screen.getByText('Last assistant change: Stream buffer, 25 ms (default) to 40 ms')).toBeTruthy();
  expect(screen.getByText(`Changes applied. ${draft.takesEffect}`)).toBeTruthy();
  await click('Undo last assistant change');
  expect(screen.getByText(`Your previous settings are back. ${draft.takesEffect}`)).toBeTruthy();
  expect(screen.queryByText(/Last assistant change:/)).toBeNull();
});

test('keeps a suggestion that Studio refuses to apply during a game', async () => {
  const command = vi.fn(async () => { throw new Error('Finish your game and close the Xbox player before changing streaming settings.'); });
  render(<AssistantPanel initial={state()} command={command} />);
  await click('Apply changes');
  expect(screen.getByText(/Finish your game/)).toBeTruthy();
  expect(screen.getByRole('button', { name: 'Apply changes' })).toBeTruthy();
});

test('supports unlimited access and auto-start on launch', async () => {
  const command = vi.fn(async (action: string, args?: any) => state({
    access: { enabled: true, drafts: false, offline: true, unlimited: true, expiresAtUtc: null, autoStart: Boolean(args?.autoStart), minutes: 0 },
    startup: { autoStart: Boolean(args?.autoStart), drafts: false, offline: true, minutes: 0 },
  }));
  render(<AssistantPanel initial={state({
    access: { enabled: true, drafts: false, offline: true, unlimited: true, expiresAtUtc: null, autoStart: false, minutes: 0 },
    startup: { autoStart: false, drafts: false, offline: true, minutes: 0 },
  })} command={command} />);

  expect(screen.getByText(/Active until turned off\./)).toBeTruthy();
  await act(async () => {
    fireEvent.click(screen.getByRole('checkbox', { name: /Start automatically when Studio opens/ }));
  });
  expect(command).toHaveBeenCalledWith('assistantStartup', { autoStart: true, drafts: false, offline: true, minutes: 0 });
  await click('Renew assistant access');
  expect(command).toHaveBeenCalledWith('assistantConfigure', { enabled: true, drafts: false, offline: true, minutes: 0, autoStart: true });
});
