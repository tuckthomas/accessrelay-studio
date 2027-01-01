// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { desktop } from '../../api';
import { CaptionsTab } from './CaptionsTab';

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

function mount(installed = true) {
  let notify = () => {};
  vi.spyOn(desktop, 'subscribe').mockImplementation(cb => {
    notify = () => cb({ type: 'captionsChanged' });
    return () => {};
  });
  const line = (text: string, final: boolean) => ({ id: 8, at: new Date().toISOString(), speaker: 'North', text, final, formatted: '[North]: ' + text });
  let state = { version: 1, enabled: false, status: 'Off', lines: [line('Cut', false)], speakers: [],
    settings: { announce: true, visual: 'game', font: 'Segoe UI', size: 24, position: 'bottom', lines: 3,
      background: 'Black', ink: 'White', fade: 5, textOpacity: 100, opacity: 80, lead: 250, lag: 250, hold: 650 } };
  const command = vi.fn(async (key: string, data?: any) => {
    if (key === 'captions.models') return { speech: installed ? [{ id: 'test', name: 'Local' }] : [], speakers: [] };
    if (key === 'captions.enable') state = { ...state, enabled: data.enabled };
    if (key === 'captions.clear') state = { ...state, lines: [] };
    if (key === 'captions.configure') state = { ...state, settings: data };
    return { ...state, version: ++state.version };
  });
  const browse = vi.fn();
  const { container } = render(<CaptionsTab command={command} openModels={browse} openSpeakers={vi.fn()} />);
  return { command, browse, live: () => container.querySelector('[aria-live="polite"]')?.textContent,
    push: (text: string, final: boolean) => { state = { ...state, lines: [line(text, final)] }; notify(); } };
}

describe('Live captions', () => {
  it('announces only finalized lines and clears all displayed text', async () => {
    const { push, live, command } = mount();
    await screen.findByText('Cut …');
    expect(live()).toBe('');
    push('Cut left', false);
    await screen.findByText('Cut left …');
    expect(screen.queryByText('Cut …')).toBeNull();
    expect(live()).toBe('');
    push('Cut left', true);
    await waitFor(() => expect(live()).toBe('[North]: Cut left'));
    fireEvent.click(screen.getByRole('button', { name: 'Clear session' }));
    await waitFor(() => expect(live()).toBe(''));
    expect(command).toHaveBeenCalledWith('captions.clear', {});
    expect(screen.queryByText('Cut left')).toBeNull();
  });
  it('offers a model download before enabling', async () => {
    const { browse } = mount(false);
    const toggle = await screen.findByRole('button', { name: 'Captions' });
    expect(toggle.hasAttribute('disabled')).toBe(true);
    fireEvent.click(screen.getByText('Browse speech-to-text models'));
    expect(browse).toHaveBeenCalledOnce();
  });
  it('uses core controls for enable, preview and appearance', async () => {
    const { command } = mount();
    fireEvent.click(await screen.findByRole('button', { name: 'Captions' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('captions.enable', { enabled: true }));
    fireEvent.click(screen.getByRole('tab', { name: 'Speaker Indicator' }));
    fireEvent.click(screen.getByText('Preview region for 30 seconds'));
    await waitFor(() => expect(command).toHaveBeenCalledWith('captions.preview', { show: true }));
    fireEvent.click(screen.getByRole('tab', { name: 'Appearance' }));
    fireEvent.click(screen.getByRole('button', { name: 'Outline' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('captions.configure', expect.objectContaining({ outline: true })));
  });
});
