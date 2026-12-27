import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
const harness = vi.hoisted(() => ({ listeners: new Set<(message: any) => void>(), command: vi.fn() }));
vi.mock('./api', async importOriginal => ({ ...await importOriginal<typeof import('./api')>(), isDesignPreview: true,
  desktop: { command: harness.command, subscribe: (listener: any) => { harness.listeners.add(listener); return () => harness.listeners.delete(listener); } } }));
import { App } from './App';
import { previewState, type NotificationState } from './api';
import { pluginNotifications } from './game-plugins/registry';

let state: any, center: NotificationState;
const item = (id: string, values = {}) => ({ id, source: 'example', sourceName: 'Example game', tone: 'info' as const, title: null, message: 'Message ' + id,
  atUtc: new Date().toISOString(), read: false, quiet: false, offersPage: false, ...values });
const emit = (message: any) => act(() => { harness.listeners.forEach(listener => listener(message)); });
const receive = (...items: any[]) => { center = { ...center, items }; emit({ type: 'notifications', notifications: center }); };
const sent = (action: string) => harness.command.mock.calls.filter(([method]) => method === 'app.notifications.' + action).map(([, args]) => args);
const toasts = () => document.querySelectorAll('.ui-toast');
const bell = () => screen.getByRole('button', { name: /^Notifications/ });
async function open() {
  render(<App />);
  await screen.findByRole('heading', { name: 'Dashboard' });
  await act(async () => {});
}
beforeEach(() => {
  state = structuredClone(previewState); center = { items: [], sources: [], delivery: 'player' };
  harness.listeners.clear(); harness.command.mockReset();
  harness.command.mockImplementation(async (method: string) => method === 'app.bootstrap' ? structuredClone(state) : method === 'app.notifications.load' ? structuredClone(center) : null);
});
afterEach(() => { cleanup(); vi.useRealTimers(); });

it('keeps earlier messages under the bell and pops up only new ones', async () => {
  center.items = [item('old')];
  await open();
  expect(bell().getAttribute('aria-label')).toBe('Notifications, 1 unread');
  expect(toasts()).toHaveLength(0);
  receive(item('new', { title: 'Ready' }), item('old'));
  expect(toasts()).toHaveLength(1);
  expect(toasts()[0].textContent).toContain('Message new');
  receive(item('quiet', { quiet: true, read: true }), item('new'), item('old'));
  expect(toasts()).toHaveLength(1);
  receive(item('old'));
  expect(toasts()).toHaveLength(0);
});

it('hides a pop-up by itself, keeps it unread, and leaves an error until it is dismissed', async () => {
  await open();
  vi.useFakeTimers();
  receive(item('failed', { tone: 'danger' }), item('done', { tone: 'success' }));
  expect(toasts()).toHaveLength(2);
  act(() => { vi.advanceTimersByTime(11_000); });
  expect([...toasts()].map(toast => toast.textContent)).toEqual([expect.stringContaining('Message failed')]);
  expect(sent('read')).toEqual([]);
  fireEvent.click(screen.getByRole('button', { name: 'Dismiss notification' }));
  expect(toasts()).toHaveLength(0);
  expect(sent('read')).toEqual([{ id: 'failed' }]);
});

it('marks everything read when opened, closes with Escape and returns focus to the bell', async () => {
  center.items = [item('one'), item('two', { read: true })];
  await open();
  fireEvent.click(bell());
  const panel = screen.getByRole('dialog', { name: 'Notifications' });
  expect(document.activeElement).toBe(panel);
  expect(sent('read')).toHaveLength(1);
  expect([...panel.querySelectorAll('.unread')].map(row => row.textContent)).toEqual([expect.stringContaining('Message one')]);
  fireEvent.click(within(panel).getByRole('button', { name: 'Remove notification: Message two' }));
  expect(sent('dismiss')).toEqual([{ id: 'two' }]);
  fireEvent.keyDown(panel, { key: 'Escape' });
  expect(screen.queryByRole('dialog', { name: 'Notifications' })).toBeNull();
  expect(document.activeElement).toBe(bell());
});

it('opens the add-on that sent a message', async () => {
  state.vision.plugins = [{ id: 'example', name: 'Example game' }];
  center.items = [item('one', { offersPage: true })];
  await open();
  fireEvent.click(bell());
  fireEvent.click(screen.getByRole('button', { name: 'Open Example game' }));
  await waitFor(() => expect(harness.command).toHaveBeenCalledWith('vision.pluginSelect', { id: 'example' }));
  expect(await screen.findByRole('navigation', { name: 'Workspace tabs' })).toBeTruthy();
});

it('keeps a waiting update under the bell after its pop-up is dismissed, and removes it once it is gone', async () => {
  state.addOnUpdates = { count: 1, key: 'first' };
  await open();
  fireEvent.click(screen.getByRole('button', { name: 'Dismiss notification' }));
  fireEvent.click(bell());
  expect(within(screen.getByRole('dialog', { name: 'Notifications' })).getByRole('button', { name: 'Review updates' })).toBeTruthy();
  emit({ type: 'snapshot', state: { ...state, addOnUpdates: null } });
  expect(screen.getByText('No notifications')).toBeTruthy();
});

it('shows a failed action even when the notification service fails, and records it quietly', async () => {
  harness.command.mockImplementation(async (method: string) => {
    if (method === 'app.bootstrap') return structuredClone(state);
    if (method.startsWith('app.notifications.') || method === 'app.stopAll') throw new Error('Could not stop.');
    return null;
  });
  await open();
  fireEvent.keyDown(document.body, { key: 'F9' });
  await waitFor(() => expect(toasts()).toHaveLength(1));
  expect(sent('post')).toEqual([{ tone: 'danger', message: 'Could not stop.', quiet: true }]);
});

it('saves where notifications go and which add-ons may pop up', async () => {
  center.sources = [{ id: 'example', name: 'Example game', muted: false }];
  await open();
  fireEvent.click(bell());
  fireEvent.click(screen.getByRole('button', { name: 'Notification settings' }));
  fireEvent.click(await screen.findByRole('checkbox', { name: 'Pop-ups from Example game' }));
  expect(sent('mute')).toEqual([{ source: 'example', muted: true }]);
  expect(screen.getByRole('combobox', { name: 'Show notifications' }).textContent).toContain('Over the game');
});

it('previews overlay settings, keeps edits through new messages and saves only on request', async () => {
  await open();
  fireEvent.click(bell());
  fireEvent.click(screen.getByRole('button', { name: 'Notification settings' }));
  const size = await screen.findByRole('slider', { name: 'Text size' }) as HTMLInputElement;
  const position = (name: string) => screen.getByRole('button', { name });
  expect(position('Bottom center').getAttribute('aria-pressed')).toBe('true');
  expect(size.value).toBe('14');
  fireEvent.change(size, { target: { value: '26' } });
  fireEvent.change(screen.getByLabelText('Text color'), { target: { value: '#dedede' } });
  fireEvent.change(screen.getByLabelText('Background color'), { target: { value: '#132435' } });
  fireEvent.change(screen.getByRole('slider', { name: 'Background transparency' }), { target: { value: '100' } });
  fireEvent.click(position('Top right'));
  emit({ type: 'notifications', notifications: { ...center, items: [item('another')] } });
  expect(screen.getByText('Recording saved').style.fontSize).toBe('26px');
  expect(position('Top right').getAttribute('aria-pressed')).toBe('true');
  expect(sent('overlay')).toHaveLength(0);
  fireEvent.click(position('Save overlay'));
  await waitFor(() => expect(sent('overlay')).toEqual([{
    fontSize: 26, textColor: '#dedede', backgroundColor: '#132435', transparency: 100, position: 'topRight',
  }]));
  emit({ type: 'notifications', notifications: { ...center, overlay: sent('overlay')[0] } });
  fireEvent.click(position('Restore defaults'));
  expect(size.value).toBe('14');
  expect(position('Bottom center').getAttribute('aria-pressed')).toBe('true');
  fireEvent.click(position('Discard edits'));
  expect(size.value).toBe('26');
  expect(sent('overlay')).toHaveLength(1);
});

it('sends an add-on page’s notification under that add-on’s id only', () => {
  pluginNotifications('example').post({ message: 'Saved', source: 'studio' } as any);
  expect(sent('post')).toEqual([{ tone: 'info', message: 'Saved', source: 'example' }]);
});
