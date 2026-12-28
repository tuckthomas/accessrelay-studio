// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { VisionPage } from './VisionPage';
import { selectValue } from '../select-test-helper';

afterEach(cleanup);
const state = {
  plugins: [{ id: 'example-game', name: 'Example Game' }], selectedPluginId: 'example-game',
  sources: [{ id: 'game-window', title: 'A different game' }], selectedSourceId: 'game-window',
  profiles: [], settings: {}, status: {}
};

it('previews any game without game plugin controls, Example profiles, or training clutter', async () => {
  const command = vi.fn().mockResolvedValue(null);
  render(<VisionPage state={state} status={{}} command={command} />);
  expect(screen.queryByRole('combobox', { name: 'Game add-on' })).toBeNull();
  expect(screen.queryByRole('combobox', { name: 'Action profile' })).toBeNull();
  expect(screen.queryByText('Action overlay')).toBeNull();
  expect(screen.queryByText('Ready when you are')).toBeNull();
  expect(screen.queryByRole('button', { name: 'Record training clip' })).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Start capture' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('start', { loadModel: false }));
});

it('chooses Xbox or an open window with the same capture source picker', async () => {
  const command = vi.fn().mockResolvedValue(null);
  const view = render(<VisionPage state={state} status={{}} command={command} />);
  const picker = screen.getByRole('combobox', { name: 'Capture source' });
  expect(screen.getAllByRole('combobox')).toHaveLength(1);
  expect(picker.textContent).toContain('A different game');
  selectValue(picker, 'xbox');
  await waitFor(() => expect(command).toHaveBeenCalledWith('captureMode', { id: 'xbox' }));
  view.rerender(<VisionPage state={state} status={{ xbox: { direct: true } }} command={command} />);
  expect(picker.textContent).toContain('Direct Xbox Remote Play');
  selectValue(picker, 'game-window');
  await waitFor(() => expect(command).toHaveBeenCalledWith('sourceSelect', { id: 'game-window' }));
});

it('shows small packet loss and the interval count without rounding a loss to zero', () => {
  const command = vi.fn().mockResolvedValue(null);
  const page = (packetLossPercent: number, recentLost: number) =>
    <VisionPage state={state} command={command} status={{ xbox: { direct: true, connected: true,
      statistics: { packetLossPercent, recentLost } } }} />;
  const view = render(page(100 / 2993, 1));
  expect(screen.getByText('0.03%')).toBeTruthy();
  expect(screen.getByText('1 lost in last interval')).toBeTruthy();
  view.rerender(page(.003, 1));
  expect(screen.getByText('<0.01%')).toBeTruthy();
  view.rerender(page(0, 0));
  expect(screen.getByText('0.00%')).toBeTruthy();
  expect(screen.getByText('0 lost in last interval')).toBeTruthy();
});

it('offers the player overlays for a captured window and not for the built-in player', async () => {
  const command = vi.fn().mockResolvedValue(null);
  const view = render(<VisionPage state={state} status={{ xbox: { windowOverlays: true } }} command={command} />);
  const overlays = screen.getByRole('checkbox', { name: 'Show player overlays on this window' }) as HTMLInputElement;
  expect(overlays.checked).toBe(true);
  fireEvent.click(overlays);
  await waitFor(() => expect(command).toHaveBeenCalledWith('windowOverlaysSet', { enabled: false }));
  view.rerender(<VisionPage state={state} status={{ xbox: { direct: true, windowOverlays: true } }} command={command} />);
  expect(screen.queryByRole('checkbox', { name: 'Show player overlays on this window' })).toBeNull();
});

it('keeps automatic discovery free of cancel actions and uses the host selection without reconnecting', async () => {
  const command = vi.fn().mockResolvedValue(null);
  const xbox = { direct: true, signedIn: true, discovering: true, consoles: [] };
  const view = render(<VisionPage state={state} status={{ xbox }} command={command} />);
  const button = (name: string) => screen.getByRole('button', { name }) as HTMLButtonElement;
  expect(screen.getByText('Checking consoles…')).toBeTruthy();
  expect(button('Refresh consoles').disabled).toBe(true);
  expect(button('Connect Xbox').disabled).toBe(true);
  expect(command).not.toHaveBeenCalled();
  expect(screen.queryByRole('button', { name: 'Cancel' })).toBeNull();
  const consoles = [{ id: 'one', name: 'Office', powerState: 'Off' }, { id: 'two', name: 'Den', powerState: 'On' }];
  const ready = { ...xbox, discovering: false, consoles, consoleId: 'two', lastDiscovery: '9:00 AM' };
  view.rerender(<VisionPage state={state} status={{ xbox: ready }} command={command} />);
  const picker = screen.getByRole('combobox', { name: 'Xbox console' }) as HTMLButtonElement;
  expect(picker.textContent).toContain('Den · On');
  expect(button('Refresh consoles').title).toBe('Consoles last checked 9:00 AM.');
  await waitFor(() => expect(button('Connect Xbox').disabled).toBe(false));
  expect(command).not.toHaveBeenCalled();
  view.rerender(<VisionPage state={state} status={{ xbox: { ...ready, discovering: true } }} command={command} />);
  expect(picker.disabled).toBe(false);
  expect(button('Connect Xbox').disabled).toBe(true);
  selectValue(picker, 'one');
  await waitFor(() => expect(command).toHaveBeenCalledWith('xboxConsole', { id: 'one' }));
  view.rerender(<VisionPage state={state} status={{ xbox: { ...ready, consoleId: null } }} command={command} />);
  expect(button('Connect Xbox').disabled).toBe(true);
  await waitFor(() => expect(button('Refresh consoles').disabled).toBe(false));
  fireEvent.click(button('Refresh consoles'));
  await waitFor(() => expect(command).toHaveBeenLastCalledWith('xboxRefresh', undefined));
});

it('keeps a selected console while the old player closes, then allows an explicit reconnect', async () => {
  const command = vi.fn().mockResolvedValue(null);
  const xbox = { direct: true, signedIn: true, consoleId: 'one', consoles: [{ id: 'one', name: 'Den', powerState: 'On' }] };
  const closing = { ...xbox, closing: true, message: 'Closing Xbox Remote Play…' };
  const view = render(<VisionPage state={state} status={{ xbox: closing }} command={command} />);
  const button = (name: string) => screen.getByRole('button', { name }) as HTMLButtonElement;
  expect(screen.getByText(closing.message)).toBeTruthy();
  for (const name of ['Connect Xbox', 'Sign out', 'Refresh consoles']) expect(button(name).disabled).toBe(true);
  expect((screen.getByRole('combobox', { name: 'Xbox console' }) as HTMLButtonElement).disabled).toBe(true);
  const ended = { ...xbox, closing: false, message: 'Xbox Remote Play ended. Choose Connect to start a new session.' };
  view.rerender(<VisionPage state={state} status={{ xbox: ended }} command={command} />);
  expect(screen.getByText(ended.message)).toBeTruthy();
  expect(screen.getByRole('combobox', { name: 'Xbox console' }).textContent).toContain('Den');
  expect(command).not.toHaveBeenCalled();
  fireEvent.click(button('Connect Xbox'));
  await waitFor(() => expect(command).toHaveBeenCalledWith('xboxConnect', undefined));
});

it('locks capture source selection during live capture', () => {
  const command = vi.fn();
  render(<VisionPage state={{ ...state, plugins: [] }} status={{ session: { running: true } }} command={command} />);
  expect((screen.getByRole('combobox', { name: 'Capture source' }) as HTMLButtonElement).disabled).toBe(true);
  expect(screen.getByRole('button', { name: 'Stop capture' })).toBeTruthy();
  expect(command).not.toHaveBeenCalled();
});

it('detaches through the host and renders the preview in only one window', async () => {
  const command = vi.fn().mockResolvedValue(null), detach = vi.fn().mockResolvedValue(null), attach = vi.fn().mockResolvedValue(null);
  const status = { session: { running: true }, preview: { url: 'https://media.accessrelay.test/vision/preview?v=1' } };
  const view = render(<VisionPage state={state} status={status} command={command} captureWindow={{ detach, attach }} />);
  expect(screen.getByRole('img', { name: 'Live gameplay capture' })).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Detach' }));
  await waitFor(() => expect(detach).toHaveBeenCalledOnce());
  view.rerender(<VisionPage state={state} status={status} command={command} captureWindow={{ detach, attach, detached: true }} />);
  expect(screen.queryByRole('img')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Bring back' }));
  await waitFor(() => expect(attach).toHaveBeenCalledOnce());
  expect(command).not.toHaveBeenCalled();
});

it('opens direct Xbox sign-in and allows cancelling a pending code', async () => {
  const command = vi.fn().mockResolvedValue(null);
  const view = render(<VisionPage state={state} status={{ xbox: { direct: true } }} command={command} />);
  expect(screen.queryByRole('combobox', { name: 'Gameplay window' })).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Sign in to Xbox' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('xboxSignIn', undefined));
  view.rerender(<VisionPage state={state} status={{ busy: true, xbox: { direct: true, signInCode: 'ABCD', verificationPage: 'https://microsoft.com/link' } }} command={command} />);
  expect(screen.getByText('ABCD')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('xboxCancel', undefined));
});

it('shows the connected console and measured stats while capture is independent of output', async () => {
  const command = vi.fn().mockResolvedValue(null);
  render(<VisionPage state={state} status={{ selectedSourceId: 'xhome', xbox: { direct: true, signedIn: true, consoleId: 'a',
    consoles: [{ id: 'a', name: 'Living room', powerState: 'On' }], connected: true,
    statistics: { width: 1920, height: 1080, decodedFps: 59.7, jitterMs: 1.1, decodeMs: 3.4, rttMs: null } } }} command={command} />);
  expect(screen.getByText('59.7 FPS')).toBeTruthy();
  expect(screen.getByText('ICE RTT').closest('.ui-metric-tile')?.textContent).toContain('—');
  fireEvent.click(screen.getByRole('button', { name: 'Start capture' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('start', { loadModel: false }));
  expect(command).toHaveBeenCalledTimes(1);
});

it('restores the Xbox player during capture and shows whether controller output reaches the Xbox channel', async () => {
  const command = vi.fn().mockResolvedValue(null);
  const xbox = { direct: true, signedIn: true, consoleId: 'a', connected: true };
  const view = render(<VisionPage state={state} status={{ session: { running: true }, xbox }} command={command} />);
  expect(screen.getByText('Xbox controller output is off.')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Show Xbox player' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('xboxShowPlayer', undefined));
  fireEvent.click(screen.getByRole('button', { name: 'Connect controller' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('connectOutput', undefined));
  view.rerender(<VisionPage state={state} status={{ session: { running: true }, xbox: { ...xbox, controllerConnected: true } }} command={command} />);
  expect(screen.getByText('Xbox controller output is on.')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Disconnect controller' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('xboxControllerDisconnect', undefined));
});
