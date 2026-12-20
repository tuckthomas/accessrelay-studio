import { act, cleanup, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { useState } from 'react';
import { defaultNarration, focusPhrase, useNarration, type NarrationSettings, type NarrationState } from './narration';
import { useStatusAnnouncements } from './announcements';
import { NarrationPanel } from './pages/NarrationPanel';
import { selectValue } from './select-test-helper';

const send = vi.hoisted(() => vi.fn(async (..._args: any[]) => undefined));
vi.mock('./api', () => ({ desktop: { command: send }, isDesignPreview: false }));
beforeEach(() => { send.mockClear(); });
afterEach(() => { cleanup(); vi.useRealTimers(); });
const enabled: NarrationSettings = { ...defaultNarration, mode: 'onDemand' };
function Fixture({ settings, connected = false, error = '', phase = '' }:
  { settings: NarrationSettings; connected?: boolean; error?: string; phase?: string }) {
  const announcement = useStatusAnnouncements(true, { connected }, { isRunning: true, message: phase }, {}, error);
  useNarration({ settings }, 'Controller', announcement);
  return <><button>Skip</button><button aria-label="Start scanning">Go</button>
    <label htmlFor="edit">Name</label><input id="edit" defaultValue="secret text" />
    <input type="password" aria-label="PIN" defaultValue="sensitive" />
    <label><input type="checkbox" defaultChecked />One switch</label></>;
}
const spoken = () => send.mock.calls.filter(([method]) => method === 'app.narration.speak').map(([, args]) => args);

describe('Studio narration', () => {
  it('announces vision assistance turning on and off in the live region and narration', () => {
    const { result, rerender } = renderHook((armed: boolean) =>
      useStatusAnnouncements(true, {}, {}, { output: { armed } }, ''), { initialProps: false });
    expect(result.current.polite).toBe('');
    rerender(true);
    expect(result.current).toMatchObject({ polite: 'Vision assistance is on.', narration: 'Vision assistance is on.' });
    rerender(false);
    expect(result.current).toMatchObject({ polite: 'Vision assistance is off.', narration: 'Vision assistance is off.' });
  });

  it('does no voice discovery or bridge work when off', () => {
    vi.useFakeTimers();
    const view = render(<Fixture settings={defaultNarration} />);
    screen.getByText('Skip').focus();
    view.rerender(<Fixture settings={defaultNarration} connected />);
    vi.advanceTimersByTime(500);
    expect(send).not.toHaveBeenCalled();
  });

  it('reads the final focus, skips edits and cancels delayed speech on F9 and blur', () => {
    vi.useFakeTimers();
    render(<Fixture settings={enabled} />);
    screen.getByText('Skip').focus();
    screen.getByText('Go').focus();
    vi.advanceTimersByTime(80);
    expect(spoken()).toEqual([{ kind: 'focus', text: 'Controller page.' }, { kind: 'focus', text: 'Start scanning' }]);
    const edit = screen.getByLabelText('Name');
    expect(focusPhrase(edit)).toBe('Name');
    expect(focusPhrase(screen.getByLabelText('PIN'))).toBe('');
    expect(focusPhrase(screen.getByRole('checkbox'))).toBe('One switch, on.');
    edit.focus();
    fireEvent.change(edit, { target: { value: 'private' } });
    fireEvent.blur(window);
    vi.advanceTimersByTime(80);
    expect(send).toHaveBeenCalledWith('app.narration.interrupt');
    screen.getByText('Skip').focus();
    window.dispatchEvent(new Event('accessrelay-stop-all'));
    vi.advanceTimersByTime(100);
    expect(spoken()).toHaveLength(2);
  });

  it('announces known transitions once without reading raw notices, paths or errors', () => {
    const settings = { ...enabled, readFocus: false };
    const view = render(<Fixture settings={settings} />);
    view.rerender(<Fixture settings={settings} connected phase="File near private path" />);
    view.rerender(<Fixture settings={settings} connected phase="Changed to personal voice" />);
    view.rerender(<Fixture settings={settings} connected phase="Changed to personal voice" error="Private device path" />);
    expect(spoken()).toEqual([
      { kind: 'status', text: 'Controller connected.' },
      { kind: 'status', text: 'Studio needs your attention. Check the message on screen.' }
    ]);
    view.rerender(<Fixture settings={defaultNarration} />);
    expect(spoken()).toHaveLength(2);
  });

  it('keeps a missing voice recoverable without reading private profile data', async () => {
    const profile = 'pocket:profile:11111111111111111111111111111111';
    const command = vi.fn(async (..._args: any[]) => ({ voices: [
      { id: 'windows', label: 'Windows default' }, { id: 'kitten:luna', label: 'Luna' }
    ], packInstalled: true, profilesInstalled: true }));
    render(<NarrationPanel initial={{ settings: { ...enabled, voice: profile } }} command={command} />);
    const unavailable = await screen.findByText('Saved voice unavailable');
    expect(unavailable).toBeTruthy();
    expect(document.body.textContent).not.toContain(profile);
    expect((screen.getByRole('button', { name: 'Preview voice' }) as HTMLButtonElement).disabled).toBe(true);
    selectValue(screen.getByLabelText('Narration voice'), 'windows');
    await waitFor(() => expect(command).toHaveBeenCalledWith('narration.configure', enabled));
  });

  it('does not interrupt an explicit preview with the delayed button label', async () => {
    vi.useFakeTimers();
    const command = vi.fn(async () => ({ voices: [{ id: 'windows', label: 'Windows default' }], packInstalled: false }));
    await act(async () => {
      render(<><Fixture settings={enabled} /><NarrationPanel initial={{ settings: enabled }} command={command} /></>);
    });
    const preview = screen.getByRole('button', { name: 'Preview voice' });
    preview.focus();
    await act(async () => { fireEvent.click(preview); });
    vi.advanceTimersByTime(100);
    expect(command).toHaveBeenCalledWith('narration.preview', undefined);
    expect(spoken()).toEqual([{ kind: 'focus', text: 'Controller page.' }]);
  });

  it('lists voices only on enable and keeps controls separate from microphone selection', async () => {
    const command = vi.fn();
    function Panel() {
      const [initial, set] = useState<NarrationState>({ settings: defaultNarration });
      command.mockImplementation(async (action: string, options: NarrationSettings) => {
        if (action === 'narration.choices') return { packInstalled: true, voices: [
          { id: 'windows', label: 'Windows default' }, { id: 'kitten:luna', label: 'Luna' }
        ] };
        if (action === 'narration.configure') set({ settings: options });
      });
      return <NarrationPanel initial={initial} command={command} />;
    }
    render(<Panel />);
    expect(command).not.toHaveBeenCalled();
    const mode = screen.getByRole('combobox', { name: 'Narration mode' });
    selectValue(mode, 'onDemand');
    await waitFor(() => expect(command).toHaveBeenCalledWith('narration.choices'));
    await waitFor(() => expect((screen.getByLabelText('Narration voice') as HTMLButtonElement).disabled).toBe(false));
    selectValue(screen.getByLabelText('Narration voice'), 'kitten:luna');
    await waitFor(() => expect((screen.getByText('Preview voice').closest('button') as HTMLButtonElement).disabled).toBe(false));
    expect(screen.queryByLabelText('Speech speed')).toBeNull();
    await act(async () => fireEvent.click(screen.getByText('Preview voice')));
    expect(command).toHaveBeenCalledWith('narration.preview', undefined);
    selectValue(mode, 'off');
    await waitFor(() => expect(screen.queryByText('Preview voice')).toBeNull());
    expect(command.mock.calls.every(([method]) => method.startsWith('narration.'))).toBe(true);
  });
});
