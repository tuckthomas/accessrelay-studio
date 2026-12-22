import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { DashboardPage } from './DashboardPage';
import { previewState } from '../api';

afterEach(cleanup);
function fixture() {
  const state = structuredClone(previewState);
  state.voice.microphoneId = 'mic'; state.voice.devices.microphones = [{ id: 'mic', name: 'Test microphone' }];
  state.vision.selectedProfile = { id: 'shot' }; state.vision.selectedSourceId = 'window';
  const status = { controller: { ...state.controller.status, connected: true }, voice: { ...state.voice.status }, vision: {} as any, system: {} as any };
  return { state, status, command: vi.fn().mockResolvedValue(null), navigate: vi.fn() };
}

describe('dashboard controls and resource use', () => {
  it('only samples when the enabled panel is visible or its keyboard control has focus', async () => {
    const props = fixture();
    const disconnect = vi.fn();
    let intersect!: (ratio: number) => void;
    vi.stubGlobal('chrome', { webview: {} });
    vi.stubGlobal('IntersectionObserver', class {
      constructor(callback: (entries: Partial<IntersectionObserverEntry>[]) => void) {
        intersect = ratio => callback([{ isIntersecting: ratio > 0, intersectionRatio: ratio }]);
      }
      observe() {}
      disconnect = disconnect;
    });
    try {
      const view = render(<DashboardPage {...props} />);
      intersect(0);
      expect(props.command).not.toHaveBeenCalled();
      const toggle = screen.getByRole('button', { name: 'Resource monitoring' });
      toggle.focus();
      expect(props.command).toHaveBeenLastCalledWith('app.resourceVisibility', { visible: true });
      intersect(.25);
      toggle.blur();
      await Promise.resolve();
      expect(props.command).toHaveBeenCalledTimes(1);
      intersect(0);
      expect(props.command).toHaveBeenLastCalledWith('app.resourceVisibility', { visible: false });
      intersect(.5);
      expect(props.command).toHaveBeenCalledTimes(3);
      props.state.settings.resourceMonitoringEnabled = false;
      view.rerender(<DashboardPage {...props} />);
      expect(disconnect).toHaveBeenCalledTimes(1);
      expect(props.command).toHaveBeenLastCalledWith('app.resourceVisibility', { visible: false });
      intersect(1);
      expect(props.command).toHaveBeenCalledTimes(4);
      expect(props.command).not.toHaveBeenCalledWith('app.resourceMonitoringSet', expect.anything());
      view.unmount();
    } finally { vi.unstubAllGlobals(); }
  });
  it('keeps visible resource sampling available on an older desktop runtime', () => {
    const props = fixture();
    vi.stubGlobal('chrome', { webview: {} });
    vi.stubGlobal('IntersectionObserver', undefined);
    try {
      const view = render(<DashboardPage {...props} />);
      expect(props.command).toHaveBeenCalledWith('app.resourceVisibility', { visible: true });
      view.unmount();
      expect(props.command).toHaveBeenLastCalledWith('app.resourceVisibility', { visible: false });
    } finally { vi.unstubAllGlobals(); }
  });
  it('opens without starting features and removes the requested filler', () => {
    const props = fixture(); render(<DashboardPage {...props} />);
    expect(props.command).not.toHaveBeenCalled();
    expect(screen.getByRole('button', { name: 'Controller output: Connect' }).getAttribute('data-state')).toBe('off');
    expect(screen.getByRole('button', { name: 'Capture: Play' }).getAttribute('data-state')).toBe('off');
    expect(screen.getByRole('button', { name: 'Voice processing: Off' }).getAttribute('data-state')).toBe('off');
    expect(screen.getByRole('button', { name: 'Controller output: Connect' }).getAttribute('aria-pressed')).toBe('false');
    expect(screen.getByRole('button', { name: 'Capture: Play' }).getAttribute('aria-pressed')).toBe('false');
    expect(screen.getByRole('button', { name: 'Voice processing: Off' }).getAttribute('aria-pressed')).toBe('false');
    expect(screen.queryByRole('button', { name: 'Stop All' })).toBeNull();
    expect(screen.queryByText('Everything has its own space.')).toBeNull();
    expect(screen.queryByText('Your PC is the workspace.')).toBeNull();
    expect(screen.queryByText('Pick up where you need to')).toBeNull();
    expect(screen.queryByText('Make the controls yours')).toBeNull();
  });
  it('opens each feature page from its Controls card action', () => {
    const props = fixture(); render(<DashboardPage {...props} />);
    fireEvent.click(screen.getByRole('button', { name: 'Open Controller' }));
    fireEvent.click(screen.getByRole('button', { name: 'Open Capture' }));
    fireEvent.click(screen.getByRole('button', { name: 'Open Voice' }));
    expect(props.navigate.mock.calls).toEqual([['controller'], ['vision'], ['voice']]);
  });
  it('shows Stop All only when at least one control or player session is active', () => {
    const props = fixture();
    const view = render(<DashboardPage {...props} />);
    expect(screen.queryByRole('button', { name: 'Stop All' })).toBeNull();
    props.status.vision = { ...props.status.vision, xbox: { direct: true, signedIn: true, hasSavedConsole: true, connected: true } };
    view.rerender(<DashboardPage {...props} />);
    const stopAll = screen.getByRole('button', { name: 'Stop All' });
    expect(stopAll.getAttribute('aria-keyshortcuts')).toBe('F9');
  });
  it('launches, cancels, and disconnects a saved Direct Xbox player with the Play button', async () => {
    const props = fixture();
    props.status.vision = { ...props.status.vision, selectedSourceId: '', xbox: { direct: true, signedIn: true, hasSavedConsole: true, connected: false, discovering: false } };
    const view = render(<DashboardPage {...props} />);
    const play = screen.getByRole('button', { name: 'Capture: Play' }) as HTMLButtonElement;
    expect(play.disabled).toBe(false);
    expect(screen.getByText('Ready to launch your saved Xbox console.')).toBeTruthy();
    fireEvent.click(play);
    await waitFor(() => expect(props.command).toHaveBeenCalledWith('vision.xboxConnect'));

    props.status.vision.xbox = { direct: true, signedIn: true, hasSavedConsole: true, connected: false, discovering: true };
    view.rerender(<DashboardPage {...props} />);
    fireEvent.click(screen.getByRole('button', { name: 'Capture: Cancel' }));
    await waitFor(() => expect(props.command).toHaveBeenCalledWith('vision.xboxCancel'));

    props.status.vision.xbox = { direct: true, signedIn: true, hasSavedConsole: true, connected: true, discovering: false };
    view.rerender(<DashboardPage {...props} />);
    expect(screen.getByText('Xbox Remote Play is open')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Capture: On' }));
    await waitFor(() => expect(props.command).toHaveBeenCalledWith('vision.xboxDisconnect'));
  });
  it('starts the chosen feature, includes mapped scripts for the controller, and never arms vision', async () => {
    const props = fixture(); render(<DashboardPage {...props} />);
    fireEvent.click(screen.getByRole('button', { name: /^Controller output:/ }));
    await waitFor(() => expect(props.command).toHaveBeenCalledWith('controller.scriptsSet', { enabled: true }));
    fireEvent.click(screen.getByRole('button', { name: /^Capture:/ }));
    await waitFor(() => expect(props.command).toHaveBeenCalledWith('vision.start', { loadModel: false }));
    fireEvent.click(screen.getByRole('button', { name: /^Voice processing:/ }));
    await waitFor(() => expect(props.command).toHaveBeenCalledWith('voice.start', undefined));
    expect(props.command.mock.calls.map(([method]) => method).sort()).toEqual(['controller.scriptsSet', 'vision.start', 'voice.start']);
  });
  it('stops live features even if their original devices and source are unavailable', async () => {
    const props = fixture(); props.status.controller = { ...props.status.controller, connected: false, outputActive: true };
    props.state.vision.selectedSourceId = ''; props.status.vision = { session: { running: true }, training: { isRecording: true } };
    props.state.voice.devices.microphones = []; props.status.voice = { ...props.status.voice, isRunning: true };
    render(<DashboardPage {...props} />);
    for (const name of ['Controller output', 'Capture', 'Voice processing']) expect(screen.getByRole('button', { name: new RegExp(`^${name}: On$`) }).getAttribute('data-state')).toBe('on');
    for (const name of ['Controller output', 'Capture', 'Voice processing']) fireEvent.click(screen.getByRole('button', { name: new RegExp(`^${name}: On$`) }));
    await waitFor(() => expect(props.command.mock.calls.map(([method]) => method).sort()).toEqual(['controller.outputStop', 'vision.stop', 'voice.stop']));
  });
  it('keeps cancellation available while voice startup is pending', async () => {
    const props = fixture(); let finish!: () => void;
    const starting = new Promise<void>(resolve => { finish = resolve; });
    props.command.mockImplementation((method: string) => method === 'voice.start' ? starting : Promise.resolve(null));
    render(<DashboardPage {...props} />);
    const toggle = screen.getByRole('button', { name: /^Voice processing:/ });
    fireEvent.click(toggle); expect(toggle.textContent).toContain('Cancel'); expect((toggle as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(toggle); await waitFor(() => expect(props.command).toHaveBeenCalledWith('voice.stop', undefined));
    await act(async () => { finish(); await starting; });
    expect(toggle.getAttribute('aria-pressed')).toBe('false');
  });
  it('offers enabled Setup navigation buttons instead of Unavailable when devices or sources are missing', () => {
    const props = fixture(); props.status.controller.connected = false; props.status.vision.selectedSourceId = ''; props.state.voice.devices.microphones = [];
    render(<DashboardPage {...props} />);
    const connect = screen.getByRole('button', { name: 'Controller: Setup' }) as HTMLButtonElement;
    const captureSetup = screen.getByRole('button', { name: 'Capture: Setup' }) as HTMLButtonElement;
    const voiceSetup = screen.getByRole('button', { name: 'Voice: Setup' }) as HTMLButtonElement;
    expect(connect.disabled).toBe(false);
    expect(captureSetup.disabled).toBe(false);
    expect(voiceSetup.disabled).toBe(false);
    expect(screen.queryByRole('button', { name: /Unavailable$/ })).toBeNull();
    fireEvent.click(connect);
    fireEvent.click(captureSetup);
    fireEvent.click(voiceSetup);
    expect(props.navigate.mock.calls).toEqual([['controller'], ['vision'], ['voice']]);
    expect(props.command).not.toHaveBeenCalled();
    expect(screen.getByText('Connect a gamepad in Controller.')).toBeTruthy();
    expect(screen.getByText('Choose a gameplay window in Capture.')).toBeTruthy();
    expect(screen.getByText('Choose a microphone in Voice.')).toBeTruthy();
  });
  describe('with a controller plugged in and Xbox Remote Play closed', () => {
    const closedXbox = { direct: true, signedIn: true, hasSavedConsole: true, connected: false, discovering: false };
    const connectButton = () => screen.getByRole('button', { name: 'Controller output: Connect' }) as HTMLButtonElement;

    it('opens the Xbox and then connects the controller without leaving the Dashboard', async () => {
      const props = fixture(); props.status.vision = { xbox: closedXbox };
      let opened!: () => void;
      props.command.mockImplementation((method: string) => method === 'vision.xboxConnect'
        ? new Promise<void>(resolve => { opened = resolve; }) : Promise.resolve(null));
      render(<DashboardPage {...props} />);
      expect(screen.queryByRole('button', { name: 'Controller: Setup' })).toBeNull();
      fireEvent.click(connectButton());
      expect(props.command.mock.calls).toEqual([['vision.xboxConnect']]);
      await act(async () => { opened(); });
      expect(props.command.mock.calls).toEqual([['vision.xboxConnect'], ['controller.scriptsSet', { enabled: true }]]);
      expect(props.navigate).not.toHaveBeenCalled();
    });
    it('does not connect the controller after a cancelled or failed Xbox connection', async () => {
      const props = fixture(); props.status.vision = { xbox: closedXbox };
      let opened!: () => void;
      props.command.mockImplementation((method: string) => method === 'vision.xboxConnect'
        ? new Promise<void>(resolve => { opened = resolve; }) : Promise.resolve(null));
      render(<DashboardPage {...props} />);
      fireEvent.click(connectButton());
      fireEvent.click(screen.getByRole('button', { name: 'Controller output: Cancel' }));
      await waitFor(() => expect(props.command).toHaveBeenCalledWith('vision.xboxCancel'));
      await act(async () => { opened(); });
      props.command.mockRejectedValue(new Error('Xbox could not be reached.'));
      await act(async () => { fireEvent.click(connectButton()); });
      expect(connectButton().disabled).toBe(false);
      expect(props.command).not.toHaveBeenCalledWith('controller.scriptsSet', expect.anything());
    });
    it('waits while the Xbox is already opening or closing', () => {
      const props = fixture();
      const view = render(<DashboardPage {...props} />);
      for (const change of [{ closing: true }, { discovering: true }]) {
        props.status.vision = { xbox: { ...closedXbox, ...change } };
        view.rerender(<DashboardPage {...props} />);
        expect((screen.getByRole('button', { name: 'Controller output: Unavailable' }) as HTMLButtonElement).disabled).toBe(true);
      }
    });
    it('connects straight away when the Xbox is already open', async () => {
      const props = fixture(); props.status.vision = { xbox: { ...closedXbox, connected: true } };
      render(<DashboardPage {...props} />);
      await act(async () => { fireEvent.click(connectButton()); });
      expect(props.command.mock.calls).toEqual([['controller.scriptsSet', { enabled: true }]]);
    });
  });
  it('keeps Unavailable disabled when Capture or Voice is genuinely busy', () => {
    const props = fixture();
    props.status.vision = { busy: true };
    props.status.voice = { ...props.status.voice, busy: true, isStarting: false };
    render(<DashboardPage {...props} />);
    expect((screen.getByRole('button', { name: 'Capture: Unavailable' }) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByRole('button', { name: 'Voice processing: Unavailable' }) as HTMLButtonElement).disabled).toBe(true);
  });
  it('turns off native sampling, waits for confirmed state, and hides the readings', async () => {
    const props = fixture(); const { rerender } = render(<DashboardPage {...props} />);
    fireEvent.click(screen.getByRole('button', { name: 'Resource monitoring' }));
    await waitFor(() => expect(props.command).toHaveBeenCalledWith('app.resourceMonitoringSet', { enabled: false }));
    props.state.settings.resourceMonitoringEnabled = false; rerender(<DashboardPage {...props} />);
    expect(screen.getByRole('button', { name: 'Resource monitoring' }).getAttribute('aria-pressed')).toBe('false');
    expect(screen.getByText('Monitoring is off. Resource polling and GPU counters are stopped.')).toBeTruthy();
    expect(screen.queryByText('System RAM')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Resource monitoring' }));
    await waitFor(() => expect(props.command).toHaveBeenCalledWith('app.resourceMonitoringSet', { enabled: true }));
  });
  it('shows system and host usage, bounded trends and capacity without inventing unavailable readings', () => {
    const props = fixture(); props.status.system = { cpuPercent: 12.5, memoryUsedBytes: 8 * 1024 ** 3, memoryTotalBytes: 16 * 1024 ** 3,
      gpuPercent: null, appCpuPercent: 1.5, appMemoryBytes: 256 * 1024 ** 2, appPrivateBytes: 300 * 1024 ** 2, appThreadCount: 24,
      logicalProcessors: 8, sampledAtUtc: '2026-11-12T13:00:00Z', history: [{ cpuPercent: 10 }, { cpuPercent: 12.5 }] };
    render(<DashboardPage {...props} />);
    expect(screen.getByText('8.00 GiB')).toBeTruthy(); expect(screen.getByText('256 MiB')).toBeTruthy();
    expect(screen.getByRole('meter', { name: 'System RAM used' }).getAttribute('aria-valuenow')).toBe('50');
    expect(screen.getByText('Average 11.3% · Peak 12.5%')).toBeTruthy();
    expect(screen.getByText('8 logical processors')).toBeTruthy();
    expect(screen.getByText('Threads (every 10 s)')).toBeTruthy();
    expect(screen.getByText('24')).toBeTruthy();
    expect(screen.queryByRole('meter', { name: 'Video memory used' })).toBeNull();
  });
});
