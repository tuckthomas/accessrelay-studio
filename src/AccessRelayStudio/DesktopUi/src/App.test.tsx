import { selectValue } from './select-test-helper';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
const harness = vi.hoisted(() => ({ listeners: new Set<(message: any) => void>(), command: vi.fn() }));
vi.mock('./api', async importOriginal => {
  const actual = await importOriginal<typeof import('./api')>();
  return { ...actual, isDesignPreview: true, desktop: { command: harness.command, subscribe: (listener: any) => {
    harness.listeners.add(listener); return () => harness.listeners.delete(listener);
  } } };
});
import { App } from './App';
import { SwitchNavigation } from './SwitchNavigation';
import { initializeTheme } from './theme';
import { previewState } from './api';
let state: any;
beforeEach(() => {
  state = structuredClone(previewState);
  harness.listeners.clear(); harness.command.mockReset();
  harness.command.mockImplementation(async (method: string) => method === 'app.bootstrap' ? structuredClone(state) : null);
});
afterEach(cleanup);
const emit = (message: any) => act(() => { harness.listeners.forEach(listener => listener(message)); });
async function changeStickyControls() {
  fireEvent.click(screen.getByRole('button', { name: 'Controls' }));
  fireEvent.click(await screen.findByRole('tab', { name: 'Accessibility' }));
  fireEvent.click(screen.getByLabelText('A button'));
}
async function openStickyDraft() {
  render(<App />);
  await screen.findByRole('heading', { name: 'Dashboard' });
  await changeStickyControls();
}
describe('opening workspaces on demand', () => {
  it('opens Library with the first-frame preload and requests only the unfinished PC list', async () => {
    state.preparedPage = 'dashboard';
    render(<App />);
    await screen.findByRole('heading', { name: 'Dashboard' });
    await waitFor(() => expect(harness.command).toHaveBeenCalledWith('app.firstFrame'));
    fireEvent.click(screen.getByRole('button', { name: 'Library' }));
    emit({ type: 'snapshot', state: { ...state, preparedPage: 'library', library: {
      xbox: { signedIn: true, installedKnown: true, games: [{ id: '7', name: 'Example Racer', installed: true, canStart: true }] },
      pc: null
    } } });
    await screen.findByRole('heading', { name: 'Example Racer' });
    expect(harness.command).toHaveBeenCalledWith('app.library.load', { refresh: false });
    expect(harness.command.mock.calls.some(([method]) => method === 'vision.libraryLoad')).toBe(false);
  });

  it('offers clips in Script Builder and keeps Controls focused on assignments', async () => {
    state.voice.soundboard = { sounds: [{ id: 'clip', name: 'Bell', profileId: 'board' }], profiles: [{ id: 'board', name: 'Favorites' }], bindings: [], enabled: false, destination: 'headphones' };
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Controls' }));
    await screen.findByLabelText('What should it do?');
    expect(screen.queryByRole('button', { name: 'Soundboard shortcuts' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Script Builder' }));
    fireEvent.click((await screen.findAllByRole('button', { name: 'New macro' }))[0]);
    const board = await screen.findByRole('group', { name: 'Favorites' });
    expect(within(board).getByRole('button', { name: 'Add sound Bell' })).toBeTruthy();
  });

  it('uses a new capture snapshot immediately even after receiving a live status', async () => {
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Capture' }));
    const source = await screen.findByRole('combobox', { name: 'Capture source' }) as HTMLButtonElement;
    const idle = { session: null, diagnosticRecording: null };
    emit({ type: 'status', status: { vision: idle } });
    expect(source.disabled).toBe(false);
    const recording = { ...idle, diagnosticRecording: { isRecording: true, isFinalized: false } };
    emit({ type: 'snapshot', state: { ...state, vision: { ...state.vision, status: recording } } });
    expect(source.disabled).toBe(true);
    emit({ type: 'status', status: { vision: idle } });
    expect(source.disabled).toBe(false);
    emit({ type: 'status', status: { vision: recording } });
    emit({ type: 'snapshot', state: { ...state, vision: { ...state.vision, status: idle } } });
    expect(source.disabled).toBe(false);
  });
  it('handles unmodified F9 once in the editor and releases the shortcut on unmount', async () => {
    const view = render(<App />);
    await screen.findByRole('heading', { name: 'Dashboard' });
    expect(screen.queryByRole('button', { name: 'Stop All' })).toBeNull();
    expect(within(document.querySelector('.topbar-actions')!).queryByRole('button', { name: /Stop/i })).toBeNull();
    const stops = () => harness.command.mock.calls.filter(([method]) => method === 'app.stopAll');
    for (const modifier of ['repeat', 'ctrlKey', 'altKey', 'shiftKey', 'metaKey'])
      fireEvent.keyDown(document.body, { key: 'F9', [modifier]: true });
    expect(stops()).toHaveLength(0);
    fireEvent.keyDown(document.body, { key: 'F9' });
    await screen.findByText('Processing stopped.');
    expect(stops()).toHaveLength(1);
    view.unmount();
    fireEvent.keyDown(window, { key: 'F9' });
    expect(stops()).toHaveLength(1);
  });
  it('keeps Stop All available through a failed page request and retry', async () => {
    state.preparedPage = 'dashboard';
    state.voice = { prepared: false, status: {} };
    state.settings.startupError = 'Controller monitoring is unavailable.';
    let fail = true;
    harness.command.mockImplementation(async (method: string, args: any) => {
      if (method === 'app.bootstrap') return structuredClone(state);
      if (method === 'app.page' && args.page === 'controller' && fail) throw new Error('Failed to open the library');
      if (method === 'app.stopAll') return { message: 'Processing stopped.' };
    });
    render(<App />);
    await screen.findByText('Controller monitoring is unavailable.');
    expect(harness.command).toHaveBeenCalledWith('app.bootstrap', { home: true });
    fireEvent.click(screen.getByRole('button', { name: 'Controls' }));
    await screen.findByText('Failed to open the library');
    fireEvent.click(screen.getByRole('button', { name: 'Stop All' }));
    await screen.findByText('Processing stopped.');
    expect(harness.command).toHaveBeenCalledWith('app.stopAll', {});
    fail = false;
    fireEvent.click(screen.getByRole('button', { name: 'Try again' }));
    await screen.findByText('Opening Controls…');
    emit({ type: 'snapshot', state: { ...state, preparedPage: 'voice' } });
    expect(screen.queryByLabelText('What should it do?')).toBeNull();
    emit({ type: 'snapshot', state: { ...state, preparedPage: 'controller' } });
    await screen.findByLabelText('What should it do?');
  });
});

describe('live captions', () => {
  it('are a tab of the audio page, with no page or sidebar button of their own', async () => {
    const captions = { version: 1, enabled: false, status: 'Off', lines: [], speakers: [], settings: {} };
    harness.command.mockImplementation(async (method: string) => method === 'app.bootstrap' ? structuredClone(state)
      : method === 'captions.models' ? { speech: [{ id: 'local', name: 'Local' }], speakers: [] }
      : method.startsWith('captions.') ? captions : null);
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Audio & Captions' }));
    expect(screen.queryByRole('button', { name: /^(Voice|Live captions)$/i })).toBeNull();
    await screen.findByRole('heading', { name: 'Audio & Captions' });
    fireEvent.click(screen.getByRole('tab', { name: 'Live Captions' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Captions' }));
    await waitFor(() => expect(harness.command).toHaveBeenCalledWith('captions.enable', { enabled: true }));
    expect(screen.getAllByRole('heading', { level: 1 })).toHaveLength(1);
    expect(harness.command.mock.calls.some(([method, args]) => method === 'app.page' && args.page === 'captions')).toBe(false);
  });
});

describe('previous desktop settings', () => {
  const switchKey = 'accessrelay-switch-navigation-v1';
  function restore() {
    localStorage.setItem(switchKey, JSON.stringify({ mode: 'step', source: 'keyboard', intervalMs: 2300,
      debounceMs: 250, stepKey: 'F13', activateKey: 'F14', step: 'dPadRight', activate: 'a' }));
    act(() => { window.dispatchEvent(new Event(switchKey + '-imported')); });
  }
  afterEach(() => {
    localStorage.removeItem('accessrelay.theme'); localStorage.removeItem(switchKey);
    initializeTheme();
  });
  it('reflects a late theme import in the existing workspace without restarting it', async () => {
    render(<App />);
    const workspace = await screen.findByRole('heading', { name: 'Dashboard' });
    localStorage.setItem('accessrelay.theme', 'dark');
    act(() => { window.dispatchEvent(new Event('accessrelay.theme-imported')); });
    expect(document.documentElement.dataset.theme).toBe('dark');
    const themeBtn = screen.getByRole('button', { name: 'Switch to light mode' });
    expect(themeBtn).toBeTruthy();
    expect(themeBtn.textContent).toBe('');
    expect(harness.command).toHaveBeenCalledWith('app.themeSet', { theme: 'dark' });
    expect(screen.getByRole('heading', { name: 'Dashboard' })).toBe(workspace);
  });
  it('asks the host for an installed theme again once add-ons have loaded', async () => {
    state.themes = [{ id: 'ember', name: 'Ember', version: '1.0.0', base: 'dark', colors: { accent: '#ff8a2a' } }];
    localStorage.setItem('accessrelay.theme', 'dark');
    localStorage.setItem('accessrelay.custom-themes', JSON.stringify({ dark: state.themes[0] }));
    initializeTheme();
    render(<App />);
    await screen.findByRole('heading', { name: 'Dashboard' });
    const requests = () => harness.command.mock.calls.filter(([method]) => method === 'app.themeSet').map(([, args]) => args);
    expect(requests()).toEqual([{ theme: 'dark', id: 'ember' }, { theme: 'dark', id: 'ember' }]);
    emit({ type: 'snapshot', state: { ...state, themes: [] } });
    expect(requests().at(-1)).toEqual({ theme: 'dark' });
    expect(document.documentElement.style.getPropertyValue('--accent')).toBe('');
    localStorage.removeItem('accessrelay.custom-themes');
  });
  it('renders an icon-only theme toggle and launches the media player for the most recent connection', async () => {
    state.vision = {
      ...state.vision,
      selectedSourceId: '',
      xbox: { direct: true, signedIn: true, connected: false, hasSavedConsole: true },
    };
    const { unmount } = render(<App />);
    await screen.findByRole('heading', { name: 'Dashboard' });
    const darkBtn = screen.getByRole('button', { name: 'Switch to dark mode' });
    expect(darkBtn.textContent).toBe('');
    fireEvent.click(screen.getByRole('button', { name: 'Launch media player (saved Xbox console)' }));
    await waitFor(() => expect(harness.command).toHaveBeenCalledWith('vision.xboxConnect', {}));
    unmount();

    harness.command.mockClear();
    state.vision = {
      ...state.vision,
      selectedSourceId: 'window-1',
      xbox: { direct: false, signedIn: false, connected: false },
    };
    state.gameplayWindow = { detached: false };
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Launch media player (recent connection)' }));
    await waitFor(() => {
      expect(harness.command).toHaveBeenCalledWith('vision.start', { loadModel: false });
      expect(harness.command).toHaveBeenCalledWith('app.gameplayDetach', {});
    });
  });
  it('loads the previous switch settings before opening the scanner', async () => {
    render(<SwitchNavigation controller={{}} status={{}} command={harness.command} />);
    restore();
    fireEvent.click(screen.getByRole('button', { name: 'Switch navigation' }));
    const mode = await screen.findByLabelText('Scan mode');
    expect(mode.textContent).toContain('Two switches');
    expect(screen.queryByLabelText('Scan interval (ms)')).toBeNull();
    selectValue(mode, 'automatic');
    expect((await screen.findByLabelText('Scan interval (ms)') as HTMLInputElement).value).toBe('2300');
  });
  it('preserves switch settings being edited when a late import arrives', async () => {
    render(<SwitchNavigation controller={{}} status={{}} command={harness.command} />);
    fireEvent.click(screen.getByRole('button', { name: 'Switch navigation' }));
    const interval = await screen.findByLabelText('Scan interval (ms)') as HTMLInputElement;
    fireEvent.change(interval, { target: { value: '2000' } });
    restore();
    expect(interval.value).toBe('2000');
  });
});

describe('optional startup measurements', () => {
  const marks = () => harness.command.mock.calls.filter(([method]) => method === 'app.benchmark');
  it('sends no marks by default', async () => {
    render(<App />);
    await screen.findByRole('heading', { name: 'Dashboard' });
    expect(marks()).toEqual([]);
  });
  it('marks the populated render once and ignores synthetic input and status updates', async () => {
    state.settings.benchmarkTrace = true;
    render(<App />);
    await screen.findByRole('heading', { name: 'Dashboard' });
    await waitFor(() => expect(marks()).toHaveLength(2));
    fireEvent.keyDown(window, { key: 'Tab' });
    fireEvent.pointerDown(window);
    emit({ type: 'status', status: {} });
    emit({ type: 'snapshot', state: structuredClone(state) });
    expect(marks()).toEqual([
      ['app.benchmark', { stage: 'commit' }],
      ['app.benchmark', { stage: 'frame' }]
    ]);
  });
});
describe('workspace draft and capture visibility', () => {
  it('keeps unsaved controller changes through status updates and a cancelled navigation', async () => {
    await openStickyDraft();
    emit({ type: 'status', status: { controller: { ...state.controller.status, meanPollMs: 4.2 } } });
    fireEvent.click(screen.getByRole('button', { name: 'Audio & Captions' }));
    expect(screen.getByRole('dialog', { name: 'Discard unsaved changes?' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }));
    expect((screen.getByLabelText('A button') as HTMLInputElement).checked).toBe(true);
    expect(harness.command).toHaveBeenCalledWith('app.draftState', { dirty: true });
  });
  it('selects CPU color conversion for Direct Xbox in Settings', async () => {
    render(<App />); await screen.findByRole('heading', { name: 'Dashboard' });
    fireEvent.click(screen.getByRole('button', { name: 'Settings' }));
    fireEvent.click(await screen.findByRole('tab', { name: 'Devices' }));
    const selector = await screen.findByRole('combobox', { name: 'Capture color conversion' });
    expect(selector.textContent).toContain('Automatic');
    selectValue(selector, 'cpu');
    await waitFor(() => expect(harness.command).toHaveBeenCalledWith('app.xboxColorConversionSet', { forceCpu: true }));
  });
  it('changes pages only after the user explicitly discards a draft', async () => {
    await openStickyDraft();
    fireEvent.click(screen.getByRole('button', { name: 'Settings' }));
    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    expect(await screen.findByRole('heading', { name: 'Settings' })).toBeTruthy();
    await waitFor(() => expect(harness.command).toHaveBeenCalledWith('app.draftState', { dirty: false }));
  });
  it('handles a native Close request without discarding edits until requested', async () => {
    await openStickyDraft();
    emit({ type: 'closeRequested' });
    expect(screen.getByRole('dialog', { name: 'Close Studio and discard unsaved work?' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }));
    expect((screen.getByLabelText('A button') as HTMLInputElement).checked).toBe(true);
    expect(harness.command.mock.calls.some(([method]) => method === 'app.close')).toBe(false);
    let acknowledgeClose!: (value: null) => void;
    const closeAcknowledgement = new Promise<null>(resolve => { acknowledgeClose = resolve; });
    harness.command.mockImplementation((method: string) => method === 'app.close' ? closeAcknowledgement : Promise.resolve(null));
    emit({ type: 'closeRequested' });
    fireEvent.click(screen.getByRole('button', { name: 'Close and discard' }));
    await waitFor(() => expect(harness.command).toHaveBeenCalledWith('app.close', { discard: true }));
    await act(async () => { acknowledgeClose(null); await closeAcknowledgement; });
    expect((screen.getByRole('button', { name: 'Keep editing' }) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByRole('button', { name: 'Close and discard' }) as HTMLButtonElement).disabled).toBe(true);
  });
  it('keeps runtime badges out of the navbar while voice is running', async () => {
    state.voice.status = { ...state.voice.status, isRunning: true, destination: 'headphones' };
    render(<App />); await screen.findByRole('heading', { name: 'Dashboard' });
    expect(screen.queryByText('Mic live')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Settings' }));
    expect(screen.queryByText('Mic live')).toBeNull();
    expect(harness.command.mock.calls.some(([method]) => method === 'voice.start')).toBe(false);
  });
  it('uses live system readings only in the Dashboard resource section', async () => {
    render(<App />); await screen.findByRole('heading', { name: 'Dashboard' });
    emit({ type: 'status', status: { system: { cpuPercent: 12.5, gpuPercent: null, memoryUsedBytes: 8 * 1024 ** 3, memoryTotalBytes: 16 * 1024 ** 3 } } });
    expect(screen.getByText('12.5%')).toBeTruthy();
    expect(screen.queryByText('All quiet')).toBeNull();
    expect(document.querySelector('.local-indicator')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Controls' }));
    expect(screen.queryByText('Resource use')).toBeNull();
  });
});

describe('semantic hardware and model announcements', () => {
  const updates = () => screen.getByRole('status', { name: 'Studio status updates' });
  const errors = () => screen.getByRole('alert', { name: 'Studio errors' });
  it('announces command lifecycle/faults without adding a navbar badge', async () => {
    render(<App />); await screen.findByRole('heading', { name: 'Dashboard' });
    emit({ type: 'status', status: { voice: { commands: { recognition: { running: true, ready: true }, output: { enabled: true } } } } });
    await waitFor(() => expect(updates().textContent).toBe('Local voice commands are listening.'));
    expect(screen.queryByText('Mic live')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Settings' }));
    expect(screen.queryByText('Mic live')).toBeNull();
    emit({ type: 'status', status: { voice: { commands: { recognition: { running: false, error: 'Local recognizer fell behind.' }, output: { enabled: false } } } } });
    await waitFor(() => expect(errors().textContent).toBe('Local recognizer fell behind.'));
    expect(screen.queryByText('Mic live')).toBeNull();
  });
  it('announces feedback device failures without reading cue statistics', async () => {
    render(<App />); await screen.findByRole('heading', { name: 'Dashboard' });
    emit({ type: 'status', status: { controller: { feedback: { error: 'Audio cue unavailable: endpoint closed.', played: 0, dropped: 0 } } } });
    await waitFor(() => expect(errors().textContent).toBe('Audio cue unavailable: endpoint closed.'));
    emit({ type: 'status', status: { controller: { feedback: { error: 'Audio cue unavailable: endpoint closed.', played: 10, dropped: 2 } } } });
    expect(errors().textContent).toBe('Audio cue unavailable: endpoint closed.');
  });
  it('announces an existing failure on bootstrap without reading ordinary initial state', async () => {
    state.voice.status.error = 'The microphone is unavailable.';
    render(<App />); await screen.findByRole('heading', { name: 'Dashboard' });
    await waitFor(() => expect(errors().textContent).toBe('The microphone is unavailable.'));
    expect(updates().textContent).toBe('');
  });
  it('starts quietly and announces transitions without repeating telemetry snapshots', async () => {
    render(<App />); await screen.findByRole('heading', { name: 'Dashboard' });
    expect(updates().textContent).toBe('');
    emit({ type: 'status', status: { controller: { connected: true }, voice: { isStarting: true } } });
    await waitFor(() => expect(updates().textContent).toBe('Controller connected. Starting voice processing.'));
    const observerCallback = vi.fn();
    const observer = new MutationObserver(observerCallback);
    observer.observe(updates(), { childList: true, characterData: true, subtree: true });
    try {
      for (const meanPollMs of [2, 4, 6]) emit({ type: 'status', status: {
        controller: { connected: true, meanPollMs }, voice: { isStarting: true, inputPeak: meanPollMs / 10 }
      } });
      await act(async () => { await new Promise(resolve => setTimeout(resolve, 80)); });
      expect(observerCallback).not.toHaveBeenCalled();
    } finally { observer.disconnect(); }
    emit({ type: 'status', status: { controller: { connected: false }, voice: { isRunning: true } } });
    await waitFor(() => expect(updates().textContent).toBe('Controller disconnected. Voice processing is live.'));
  });
  it('announces asynchronous voice and capture failures once, independently of the visible page', async () => {
    render(<App />); await screen.findByRole('heading', { name: 'Dashboard' });
    fireEvent.click(screen.getByRole('button', { name: 'Settings' }));
    emit({ type: 'status', status: { voice: { error: 'Microphone disconnected.' }, vision: {
      session: { captureFailed: true, message: 'Capture window closed.' }
    } } });
    await waitFor(() => expect(errors().textContent).toBe('Microphone disconnected. Capture window closed.'));
    emit({ type: 'status', status: { voice: { error: 'Microphone disconnected.', inputPeak: 0 }, vision: {
      session: { captureFailed: true, message: 'Capture window closed.', frames: 99 }
    } } });
    expect(errors().textContent).toBe('Microphone disconnected. Capture window closed.');
  });
  it('announces readiness and measured calibration notices without reading per-frame decisions', async () => {
    render(<App />); await screen.findByRole('heading', { name: 'Dashboard' });
    emit({ type: 'status', status: { vision: { session: { running: true, modelReady: true },
      notice: 'Measured calibration is ready for your review.' } } });
    await waitFor(() => expect(updates().textContent).toContain('Vision model ready.'));
    expect(updates().textContent).toContain('Measured calibration is ready for your review.');
    emit({ type: 'status', status: { vision: { session: { running: true, modelReady: true, frames: 100 },
      output: { state: 'trackingShot', lastConfidence: .95 }, notice: 'Measured calibration is ready for your review.' } } });
    expect(updates().textContent).not.toContain('trackingShot');
  });
  it('delivers hardware errors inside the active profile dialog without duplicate visible alerts', async () => {
    render(<App />); await screen.findByRole('heading', { name: 'Dashboard' });
    fireEvent.click(screen.getByRole('button', { name: 'Controls' }));
    fireEvent.click(screen.getByRole('button', { name: 'Create controller profile' }));
    const dialog = screen.getByRole('dialog', { name: 'Create controller profile' });
    emit({ type: 'status', status: { voice: { error: 'Microphone disconnected.' } } });
    await waitFor(() => expect(within(dialog).getByRole('alert', { name: 'Studio errors' }).textContent).toBe('Microphone disconnected.'));
    expect(screen.getAllByRole('alert').every(element => element.hasAttribute('data-status-announcer') || element.closest('[data-status-announcer]'))).toBe(true);
  });
});

it('notifies without navigating or installing, stays under the bell when dismissed and pops up again for a changed set', async () => {
  state.addOnUpdates = { count: 1, key: 'first' };
  render(<App />);
  await screen.findByText('One add-on update is available.');
  fireEvent.click(screen.getByRole('button', { name: 'Dismiss notification' }));
  emit({ type: 'snapshot', state: structuredClone(state) });
  expect(screen.queryByRole('button', { name: 'Review updates' })).toBeNull();
  state.addOnUpdates = { count: 2, key: 'second' };
  state.marketplace = { loaded: true, entries: [] };
  emit({ type: 'snapshot', state });
  expect(screen.getByText('2 add-on updates are available.')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Review updates' }));
  await screen.findByRole('heading', { name: 'Marketplace' });
  expect(harness.command.mock.calls.some(([m]) => m === 'app.marketplace.install')).toBe(false);
});

it('shows a ready Studio update without interrupting the workspace and checks again from Settings', async () => {
  state.studioUpdate = { phase: 'ready', version: '2.0.1', message: 'Studio 2.0.1 will install after you close Studio.' };
  render(<App />);
  await screen.findByText(/Studio 2.0.1 will install/);
  fireEvent.click(screen.getByRole('button', { name: 'Dismiss notification' }));
  expect(screen.queryByText(/Studio 2.0.1 will install/)).toBeNull();
  state.studioUpdate = { phase: 'current', message: 'Studio is up to date.' };
  emit({ type: 'snapshot', state });
  fireEvent.click(screen.getByRole('button', { name: 'Settings' }));
  fireEvent.click(await screen.findByRole('tab', { name: 'Updates and About' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Check for Studio updates' }));
  expect(harness.command.mock.calls.some(([m]) => m === 'app.checkStudioUpdate')).toBe(true);
});

it('updates a local installation only on request and keeps the update button busy during the build', async () => {
  state.studioUpdate = { phase: 'local', commit: 'e32a18dc9' + 'c'.repeat(31), message: 'Save your work first.' };
  render(<App />);
  fireEvent.click(await screen.findByRole('button', { name: 'Settings' }));
  fireEvent.click(await screen.findByRole('tab', { name: 'Updates and About' }));
  const button = await screen.findByRole('button', { name: 'Update and restart Studio' });
  expect(screen.getByText('e32a18dc9')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Check for Studio updates' })).toBeNull();
  const requests = () => harness.command.mock.calls.filter(([m]) => m === 'app.updateLocalStudio').length;
  expect(requests()).toBe(0);
  fireEvent.click(button);
  expect(requests()).toBe(1);
  state.studioUpdate = { ...state.studioUpdate, localUpdating: true, message: 'Checking local files.' };
  emit({ type: 'snapshot', state });
  expect(await screen.findByText('Checking local files.')).toBeTruthy();
  expect(button.getAttribute('aria-busy')).toBe('true');
  fireEvent.click(button);
  expect(requests()).toBe(1);
  state.studioUpdate = { ...state.studioUpdate, localUpdating: false, message: 'Studio is current.' };
  emit({ type: 'snapshot', state });
  expect(await screen.findByText('Studio is current.')).toBeTruthy();
  expect(button.hasAttribute('disabled')).toBe(false);
});

it('offers a newer local build on any page, explains a refusal, and stays dismissed until the next commit', async () => {
  const commit = 'b'.repeat(40);
  state.studioUpdate = { phase: 'local', commit: 'a'.repeat(40), message: 'Save your work first.' };
  render(<App />);
  await screen.findByRole('button', { name: 'Settings' });
  expect(screen.queryByRole('button', { name: 'Update and restart Studio' })).toBeNull();
  state.studioUpdate = { ...state.studioUpdate, available: { commit, count: 2 } };
  emit({ type: 'snapshot', state });
  expect(await screen.findByText(/newer Studio build is ready to install \(2 changes\)/)).toBeTruthy();
  const requests = () => harness.command.mock.calls.filter(([m]) => m === 'app.updateLocalStudio').length;
  expect(requests()).toBe(0);
  fireEvent.click(screen.getByRole('button', { name: 'Update and restart Studio' }));
  expect(requests()).toBe(1);
  state.studioUpdate = { ...state.studioUpdate, message: 'Stop any active sessions before updating Studio.' };
  emit({ type: 'snapshot', state });
  expect(await screen.findByText('Stop any active sessions before updating Studio.')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Dismiss notification' }));
  expect(screen.queryByRole('button', { name: 'Update and restart Studio' })).toBeNull();
  state.studioUpdate = { ...state.studioUpdate, available: { commit: 'c'.repeat(40), count: 1 } };
  emit({ type: 'snapshot', state });
  expect(await screen.findByText(/ready to install \(1 change\)/)).toBeTruthy();
});

it('shows the installed commit for a development installation and pauses even a staged update', async () => {
  state.studioUpdate = { development: true, phase: 'ready', commit: '71da39839' + 'c'.repeat(31),
    version: 'bb43def62', message: 'Verified main build bb43def62 is ready.' };
  render(<App />);
  fireEvent.click(await screen.findByRole('button', { name: 'Settings' }));
  fireEvent.click(await screen.findByRole('tab', { name: 'Updates and About' }));
  expect(await screen.findByText('Development · main')).toBeTruthy();
  expect(screen.getByText('71da39839')).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Pause development updates' }));
  await waitFor(() => expect(harness.command).toHaveBeenCalledWith('app.developmentUpdatesPaused', { paused: true }));
  state.studioUpdate = { ...state.studioUpdate, phase: 'paused', paused: true, message: 'Development updates are paused.' };
  emit({ type: 'snapshot', state });
  expect(screen.queryByText('Verified main build bb43def62 is ready.')).toBeNull();
  expect(screen.getByRole('button', { name: 'Check for Studio updates' }).hasAttribute('disabled')).toBe(true);
  fireEvent.click(screen.getByRole('button', { name: 'Resume development updates' }));
  await waitFor(() => expect(harness.command).toHaveBeenCalledWith('app.developmentUpdatesPaused', { paused: false }));
  state.studioUpdate = { phase: 'current', message: 'Studio is up to date.' };
  emit({ type: 'snapshot', state });
  expect(screen.queryByText('Development · main')).toBeNull();
  expect(screen.queryByRole('button', { name: /development updates/i })).toBeNull();
});

describe('topbar plugin tabs', () => {
  it('opens the detected Xbox plugin once without starting assistance', async () => {
    state.vision.selectedPluginId = 'test-game';
    state.vision.status = { xbox: { automaticPlugin: { id: 'test-game', name: 'Test Game', activation: 'one' } } };
    state.gamePlugins = [{ id: 'test-game', packageId: 'test-game', version: '1.0.0', uiModule: '' }];
    render(<App />);
    const nav = await screen.findByRole('navigation', { name: 'Workspace tabs' });
    fireEvent.click(within(nav).getByRole('button', { name: 'Close Test Game tab' }));
    await waitFor(() => expect(screen.queryByRole('navigation', { name: 'Workspace tabs' })).toBeNull());
  });

  it('shows opened plugins in the topbar for switching between plugins and main pages and closes on x', async () => {
    state.vision.plugins = [{ id: 'test-game', name: 'Test Game' }];
    state.vision.selectedPluginId = 'test-game';
    state.gamePlugins = [{ id: 'test-game', packageId: 'test-game', version: '1.0.0', uiModule: '' }];
    state.marketplace = {
      loaded: true,
      entries: [{ id: 'test-game', name: 'Test Game', author: 'Test', license: '0BSD', tags: [], kind: 'training-plugin', gameId: 'test-game', trainingPluginId: 'test-game', installed: true, version: '1.0.0', description: 'Fixture plugin' }]
    };
    render(<App />);
    await screen.findByRole('heading', { name: 'Dashboard' });
    fireEvent.click(screen.getByRole('button', { name: 'Marketplace' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Open Test Game' }));
    await screen.findByRole('heading', { name: 'Test Game' });

    const nav = screen.getByRole('navigation', { name: 'Workspace tabs' });
    expect(within(nav).getByRole('button', { name: 'Test Game' })).toBeTruthy();
    expect(within(nav).getByRole('button', { name: 'Close Test Game tab' })).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Controls' }));
    await screen.findByLabelText('What should it do?');
    expect(within(screen.getByRole('navigation', { name: 'Workspace tabs' })).getByRole('button', { name: 'Workspace: Controls' })).toBeTruthy();

    fireEvent.click(within(screen.getByRole('navigation', { name: 'Workspace tabs' })).getByRole('button', { name: 'Test Game' }));
    await screen.findByRole('heading', { name: 'Test Game' });

    fireEvent.click(within(screen.getByRole('navigation', { name: 'Workspace tabs' })).getByRole('button', { name: 'Workspace: Controls' }));
    await screen.findByLabelText('What should it do?');

    fireEvent.click(within(screen.getByRole('navigation', { name: 'Workspace tabs' })).getByRole('button', { name: 'Test Game' }));
    await screen.findByRole('heading', { name: 'Test Game' });
    fireEvent.click(within(screen.getByRole('navigation', { name: 'Workspace tabs' })).getByRole('button', { name: 'Close Test Game tab' }));
    await screen.findByLabelText('What should it do?');
    expect(screen.queryByRole('navigation', { name: 'Workspace tabs' })).toBeNull();
  });

  it('auto-displays a tab for a running plugin and keeps it closed after clicking x', async () => {
    state.vision.plugins = [{ id: 'test-game', name: 'Test Game' }];
    state.vision.selectedPluginId = 'test-game';
    state.vision.status = { session: { running: true } };
    state.gamePlugins = [{ id: 'test-game', packageId: 'test-game', version: '1.0.0', uiModule: '' }];
    render(<App />);
    await screen.findByRole('heading', { name: 'Dashboard' });

    const nav = await screen.findByRole('navigation', { name: 'Workspace tabs' });
    expect(within(nav).getByRole('button', { name: /Test Game \(Running\)/ })).toBeTruthy();
    fireEvent.click(within(nav).getByRole('button', { name: 'Close Test Game tab' }));
    await waitFor(() => expect(screen.queryByRole('navigation', { name: 'Workspace tabs' })).toBeNull());
  });
});

describe('dynamic sidebar workspace plugins', () => {
  it('renders installed workspace plugins in the main sidebar and guards unsaved changes', async () => {
    state.workspacePlugins = [{
      id: 'sample-workshop',
      packageId: 'sample-workshop',
      name: 'Sample Workshop',
      version: '1.0.0',
      uiModule: 'https://invalid.test/plugins/index.js',
      sidebarPage: { id: 'sample-dev', label: 'Development', icon: 'code', order: 80 },
    }];
    render(<App />);
    const devNav = await screen.findByRole('button', { name: 'Development' });
    expect(devNav).toBeTruthy();
    await changeStickyControls();
    fireEvent.click(devNav);
    expect(screen.getByRole('dialog', { name: 'Discard unsaved changes?' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    await screen.findByRole('heading', { name: 'Development' });
    expect(screen.queryByRole('button', { name: 'Model Training' })).toBeNull();
  });
});
