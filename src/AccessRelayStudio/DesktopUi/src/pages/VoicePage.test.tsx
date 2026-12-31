import { selectValue } from '../select-test-helper';
// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { VoicePage } from './VoicePage';
import { VoiceClipModal } from './voice/VoiceClipModal';
import { hasUnsavedChanges } from '../ui';

afterEach(cleanup);

function fixture(overrides: any = {}) {
  return {
    musicRemovalAvailable: true,
    dataset: { analysisId: 'empty', maxMinutes: 60, referenceMs: 30_000, trainingMs: 600_000, maxTrainingMs: 1_800_000, recordings: [] },
    devices: { microphones: [{ id: 'mic-one', name: 'Desk microphone', isDefault: true }], outputs: [{ id: 'phones-one', name: 'Headphones', isDefault: true }] },
    models: [{ id: 'builtin', name: 'Built-in effects', usesReference: false }], profiles: [],
    microphoneId: 'mic-one', outputId: 'phones-one', destination: 'headphones', selectedModelId: 'builtin',
    settings: { preset: 'clean', pitchSemitones: 0, gainDb: 0, muted: false },
    status: { isRunning: false, isStarting: false, busy: false, message: 'Voice processing is off.' },
    ...overrides,
  };
}

describe('voice workflows', () => {
  it('creates a soundboard profile and shows only the selected sounds', async () => {
    const command = vi.fn().mockResolvedValue({ activeProfileId: 'party' });
    const soundboard = { profiles: [{ id: 'party', name: 'Party' }], activeProfileId: 'party',
      sounds: [{ id: 'one', name: 'Hello', profileId: 'party' }, { id: 'two', name: 'Bye' }], bindings: [] };
    render(<VoicePage initialTab="soundboard" state={fixture({ soundboard })} status={null} command={command} />);
    expect(screen.getByRole('button', { name: 'Play Hello' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Play Bye' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'New profile' }));
    fireEvent.change(screen.getByLabelText('Profile name'), { target: { value: 'Game' } });
    fireEvent.click(screen.getByRole('button', { name: 'Create profile' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('soundProfileCreate', { name: 'Game' }));
  });

  it.each(['', 'party'])('saves generated speech to soundboard destination "%s"', async boardProfileId => {
    const command = vi.fn().mockResolvedValue({ message: 'Saved' });
    const state = fixture({ soundboard: { profiles: [{ id: 'party', name: 'Party' }] },
      speech: { models: [{ id: 'model', name: 'Voice', ownVoice: true }] } });
    render(<VoicePage state={state} status={{ speech: { hasAudio: true, durationMs: 2200 } }} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Text to Speech' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save to soundboard' }));
    fireEvent.change(screen.getByLabelText('Sound name'), { target: { value: 'Hello' } });
    if (boardProfileId) selectValue(screen.getByRole('combobox', { name: 'Soundboard profile' }), boardProfileId);
    fireEvent.click(screen.getByRole('button', { name: 'Save sound' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('speechSaveSound', { name: 'Hello', boardProfileId }));
  });

  it('opens the local picker directly when Soundboard has no audio source add-on', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const soundboard = { sounds: [], bindings: [], enabled: false, destination: 'headphones' };
    render(<VoicePage state={fixture({ soundboard, audioSources: [] })} status={null} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Soundboard' }));
    fireEvent.click(screen.getByRole('button', { name: 'Import audio or video' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('soundBrowse', undefined));
    expect(screen.queryByRole('region', { name: 'Import source' })).toBeNull();
  });

  it('offers local files and YouTube links through Soundboard import and closes the chooser when trimming', async () => {
    const command = vi.fn().mockResolvedValue({ added: true });
    const soundboard = { sounds: [], bindings: [], enabled: false, destination: 'headphones' };
    const source = { id: 'youtube-audio', form: { label: 'Or paste a YouTube link', placeholder: 'Paste link', hint: '' } };
    const page = (clip?: object) => <VoicePage state={fixture({ soundboard: { ...soundboard, clip }, audioSources: [source] })} status={null} command={command} />;
    const { rerender } = render(page());
    fireEvent.click(screen.getByRole('tab', { name: 'Soundboard' }));
    const trigger = screen.getByRole('button', { name: 'Import audio or video' });
    expect(screen.queryByPlaceholderText('Paste link')).toBeNull();
    fireEvent.click(trigger);
    expect(trigger.getAttribute('aria-expanded')).toBe('true');
    expect(command).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: 'Choose a local file' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('soundBrowse', undefined));
    const input = screen.getByRole('textbox', { name: /YouTube link/ });
    fireEvent.change(input, { target: { value: 'clip-url' } });
    fireEvent.click(screen.getByRole('button', { name: 'Get audio' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('soundFetch', { source: 'youtube-audio', input: 'clip-url' }));
    rerender(page({ name: 'Clip', durationMs: 2400, waveform: [{ minimum: -.5, maximum: .5 }] }));
    expect(screen.getByText('Trim sound')).toBeTruthy();
    expect(screen.queryByPlaceholderText('Paste link')).toBeNull();
    rerender(page());
    expect(trigger.getAttribute('aria-expanded')).toBe('false');
  });

  it('binds a keyboard key and confirms deletion of a built-in sound', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const soundboard = { sounds: [{ id: 'duck', name: 'Duck Quack', durationMs: 460, builtIn: true, binding: '' }],
      bindings: ['Key Q'], enabled: false, destination: 'headphones' };
    render(<VoicePage initialTab="soundboard" state={fixture({ soundboard })} status={null} command={command} />);
    selectValue(screen.getByRole('combobox', { name: 'Keyboard key or controller button' }), 'Key Q');
    await waitFor(() => expect(command).toHaveBeenCalledWith('soundBind', { id: 'duck', binding: 'Key Q' }));
    fireEvent.click(screen.getByRole('button', { name: 'Delete Duck Quack' }));
    expect(command).not.toHaveBeenCalledWith('soundRemove', expect.anything());
    fireEvent.click(await screen.findByRole('button', { name: 'Delete' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('soundRemove', { id: 'duck' }));
  });

  it('plays the built-in quack and previews and saves a subsecond clip', () => {
    const command = vi.fn().mockResolvedValue(null);
    const soundboard = { sounds: [{ id: 'duck', name: 'Duck Quack', durationMs: 460, builtIn: true, binding: 'Controller X' }],
      bindings: ['Controller X'], enabled: false, destination: 'headphones',
      clip: { name: 'Chirp', durationMs: 480, waveform: [{ minimum: -.5, maximum: .5 }] } };
    render(<VoicePage state={fixture({ soundboard })} status={null} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Soundboard' }));
    expect(screen.getByRole('button', { name: 'Delete Duck Quack' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Play Duck Quack' }));
    return waitFor(() => expect(command).toHaveBeenCalledWith('soundPlay', { id: 'duck' })).then(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Preview' }));
      await waitFor(() => expect(command).toHaveBeenCalledWith('soundPreview', { startMs: 0, endMs: 480 }));
      fireEvent.click(screen.getByRole('button', { name: 'Save sound' }));
      await waitFor(() => expect(command).toHaveBeenCalledWith('soundSave', { startMs: 0, endMs: 480, name: 'Chirp' }));
    });
  });
  it('does not start microphone capture or output merely by opening the page', () => {
    const command = vi.fn().mockResolvedValue(null);
    render(<VoicePage state={fixture()} status={null} command={command} />);
    expect(command).not.toHaveBeenCalled();
    expect(screen.getByRole('button', { name: 'Try this voice' })).toBeTruthy();
  });

  it.each([false, true])('saves the native route before starting live preview (reference voice: %s)', async usesReference => {
    const command = vi.fn().mockResolvedValue(null);
    render(<VoicePage state={fixture({ models: [{ id: 'builtin', name: 'Selected voice model', usesReference }] })} status={null} command={command} />);
    fireEvent.click(screen.getByRole('button', { name: 'Try this voice' }));
    await waitFor(() => expect(command).toHaveBeenCalledTimes(2));
    expect(command.mock.calls[0]).toEqual(['routeSave', { microphoneId: 'mic-one', outputId: 'phones-one', destination: 'headphones' }]);
    expect(command.mock.calls[1]).toEqual(['start']);
  });

  it('records silently, then stops from the same button and offers the take again', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture();
    const { rerender } = render(<VoicePage state={state} status={state.status} command={command} />);
    expect(screen.queryByRole('button', { name: 'Play recording' })).toBeNull();
    const record = screen.getByRole('button', { name: 'Record' });
    fireEvent.click(record);
    await waitFor(() => expect(command.mock.calls).toEqual([
      ['routeSave', { microphoneId: 'mic-one', outputId: 'phones-one', destination: 'headphones' }], ['recordStart'],
    ]));

    command.mockClear();
    rerender(<VoicePage state={state} status={{ ...state.status, isRunning: true, isRecording: true, recordedMs: 65_000 }} command={command} />);
    expect(screen.getByRole('button', { name: 'Stop recording' })).toBe(record);
    expect(screen.queryByRole('button', { name: 'Stop voice' })).toBeNull();
    expect((screen.getByRole('button', { name: 'Try this voice' }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByText('Recorded 1:05.')).toBeTruthy();
    fireEvent.click(record);
    await waitFor(() => expect(command).toHaveBeenCalledExactlyOnceWith('recordStop', undefined));

    command.mockClear();
    rerender(<VoicePage state={state} status={{ ...state.status, hasRecording: true, recordingPlaying: true }} command={command} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Stop playback' }));
    await waitFor(() => expect(command).toHaveBeenCalledExactlyOnceWith('recordPause', undefined));
    rerender(<VoicePage state={state} status={{ ...state.status, hasRecording: true }} command={command} />);
    await waitFor(() => expect((screen.getByRole('button', { name: 'Play recording' }) as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(screen.getByRole('button', { name: 'Play recording' }));
    await waitFor(() => expect(command).toHaveBeenLastCalledWith('recordPlay'));
  });

  it('offers recording only where Studio plays the voice back', () => {
    const state = fixture({ destination: 'virtual' });
    render(<VoicePage state={state} status={{ ...state.status, hasRecording: true }} command={vi.fn()} />);
    expect(screen.queryByRole('button', { name: 'Record' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Play recording' })).toBeNull();
  });

  it('sends the voice to the Xbox player and says when the player is not connected', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture({ destination: undefined });
    const { rerender } = render(<VoicePage state={state} status={{ ...state.status, xboxPlayerConnected: false }} command={command} />);
    expect(screen.getByRole('radio', { name: /Xbox player/ }).getAttribute('aria-checked')).toBe('true');
    expect(screen.getByText(/Connect Studio’s Xbox player in Capture/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Send voice to Xbox' }));
    await waitFor(() => expect(command.mock.calls).toEqual([
      ['routeSave', { microphoneId: 'mic-one', outputId: 'phones-one', destination: 'xbox' }], ['start'],
    ]));
    const message = 'The Xbox did not accept your voice.';
    rerender(<VoicePage state={state} status={{ ...state.status, isRunning: true, xboxPlayerConnected: true, message }} command={command} />);
    expect(screen.queryByText(/Connect Studio’s Xbox player in Capture/)).toBeNull();
    expect(screen.getByText(message)).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Stop voice' })).toBeTruthy();
  });

  it('says that the virtual microphone does not feed the Xbox player', () => {
    render(<VoicePage state={fixture({ destination: 'virtual' })} status={null} command={vi.fn()} />);
    expect(screen.getByText(/Studio’s own Xbox player does not use it/)).toBeTruthy();
  });

  it('keeps a reference voice preview live when no settings are changed', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture({ models: [{ id: 'builtin', name: 'Reference model', usesReference: true }] });
    render(<VoicePage state={state} status={{ ...state.status, isRunning: true, message: 'Voice processing is live' }} command={command} />);
    expect(screen.getByText('Voice processing is live')).toBeTruthy();
    expect(screen.queryByText(/Reference preview records/)).toBeNull();
    expect(command).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: 'Stop voice' }));
    await waitFor(() => expect(command).toHaveBeenCalledExactlyOnceWith('stop'));
  });

  it('accepts one saved voice choice during preview and displays a rejected choice once', async () => {
    const message = 'That voice profile is no longer available.';
    const command = vi.fn().mockRejectedValue(new Error(message));
    const state = fixture({
      models: [{ id: 'reference-model', name: 'Reference model', usesReference: true }],
      profiles: [{ id: 'old', name: 'First', kind: 'reference' }, { id: 'new', name: 'Second', kind: 'reference' }],
      selectedModelId: 'reference-model', selectedProfileId: 'old',
    });
    render(<VoicePage state={state} status={{ ...state.status, isRunning: true, message }} command={command} />);
    selectValue(screen.getByRole('combobox', { name: 'Saved voice' }), 'new');
    await waitFor(() => expect(command).toHaveBeenCalledExactlyOnceWith('profileSelect', { id: 'new' }));
    await waitFor(() => expect(screen.getAllByText(message)).toHaveLength(1));
    expect(screen.getByRole('combobox', { name: 'Saved voice' }).textContent).toContain('First');
  });

  it('shows route errors and never starts output after a failed route save', async () => {
    const command = vi.fn().mockRejectedValue(new Error('The selected microphone is unavailable.'));
    render(<VoicePage state={fixture()} status={null} command={command} />);
    fireEvent.click(screen.getByRole('button', { name: 'Try this voice' }));
    await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('microphone is unavailable'));
    expect(command).toHaveBeenCalledTimes(1);
    expect(command.mock.calls[0][0]).toBe('routeSave');
  });

  it('preserves a live edit while its native acknowledgement is pending', async () => {
    let finish!: () => void;
    const command = vi.fn().mockImplementation(() => new Promise<void>(resolve => { finish = resolve; }));
    const state = fixture();
    const { rerender } = render(<VoicePage state={state} status={state.status} command={command} />);
    fireEvent.change(screen.getByRole('slider', { name: 'Pitch' }), { target: { value: '3.2' } });
    await waitFor(() => expect(command).toHaveBeenCalledTimes(1));
    rerender(<VoicePage state={{ ...state, settings: { ...state.settings } }} status={{ ...state.status, inputPeak: .4 }} command={command} />);
    expect((screen.getByRole('slider', { name: 'Pitch' }) as HTMLInputElement).value).toBe('3.2');
    finish();
  });

  it('applies tuning and mute together without an Apply button', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture();
    render(<VoicePage state={state} status={state.status} command={command} />);
    fireEvent.change(screen.getByRole('slider', { name: 'Pitch' }), { target: { value: '2.5' } });
    fireEvent.click(screen.getByRole('button', { name: 'Mute' }));
    expect((screen.getByRole('slider', { name: 'Pitch' }) as HTMLInputElement).value).toBe('2.5');
    expect(screen.queryByRole('button', { name: 'Apply adjustments' })).toBeNull();
    await waitFor(() => expect(command).toHaveBeenCalledWith('settingsSave', { settings: expect.objectContaining({ pitchSemitones: 2.5, muted: true }) }));
  });

  it('keeps cancellation available while the native model is loading', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture();
    render(<VoicePage state={state} status={{ ...state.status, isStarting: true, busy: true, operation: 'start', message: 'Loading the reference voice…' }} command={command} />);
    const cancel = screen.getByRole('button', { name: 'Cancel start' });
    expect((cancel as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(cancel);
    await waitFor(() => expect(command).toHaveBeenCalledWith('stop'));
  });

  it('opens the reference window without the file browser, and takes a browsed or dropped file', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture();
    render(<VoicePage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: /^Your Voices/ }));
    fireEvent.click(screen.getAllByRole('button', { name: 'Create reference voice' })[0]);
    const heading = await screen.findByText('Start with a speech clip');
    expect(command).not.toHaveBeenCalled();
    expect(screen.getByRole('checkbox', { name: 'Isolate dialogue' })).toHaveProperty('checked', true);
    const file = new File(['sound'], 'coach.wav');
    const dataTransfer = { types: ['Files'], files: [file], dropEffect: 'none' };
    fireEvent.dragOver(heading, { dataTransfer });
    expect(screen.getByText('Drop the clip to use it')).toBeTruthy();
    fireEvent.drop(heading, { dataTransfer });
    expect(screen.queryByText('Drop the clip to use it')).toBeNull();
    await waitFor(() => expect(command).toHaveBeenCalledExactlyOnceWith('datasetDrop', { isolateDialogue: true }, [file]));
    const browse = screen.getByRole('button', { name: 'Browse files' }) as HTMLButtonElement;
    await waitFor(() => expect(browse.disabled).toBe(false));
    fireEvent.click(browse);
    await waitFor(() => expect(command).toHaveBeenLastCalledWith('datasetAdd', { isolateDialogue: true }));
  });

  it.each([true, false])('analyzes a link before trimming one speaker and avoids repeating cleanup (installed: %s)', async available => {
    const command = vi.fn().mockResolvedValue({ added: true });
    const state = fixture({ musicRemovalAvailable: available, audioSources: [
      { id: 'youtube', form: { label: 'YouTube link', placeholder: 'Link', hint: '' } },
    ] });
    const { rerender } = render(<VoicePage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: /^Your Voices/ }));
    fireEvent.click(screen.getAllByRole('button', { name: 'Create reference voice' })[0]);
    const option = () => screen.getByRole('checkbox', { name: 'Isolate dialogue' });
    expect(option()).toHaveProperty('checked', available);
    expect(option()).toHaveProperty('disabled', !available);
    expect(!!screen.queryByText(/Repair or reinstall Studio/)).toBe(!available);
    fireEvent.change(screen.getByRole('textbox', { name: 'YouTube link' }), { target: { value: 'example' } });
    fireEvent.click(screen.getByRole('button', { name: 'Get audio' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('datasetFetch', { source: 'youtube', input: 'example', isolateDialogue: available }));
    const dataset = { ...state.dataset, analysisId: 'result',
      recordings: [{ id: 'one', name: 'Speech', durationMs: 11000, isolateDialogue: available }],
      pieces: [0, 1].map(id => ({ id, recording: 0, startMs: id * 6000, durationMs: 5000, speaker: id, clarity: 24 })),
    };
    rerender(<VoicePage state={{ ...state, dataset }} status={state.status} command={command} />);
    const trim = screen.getByRole('button', { name: 'Trim selected speech' }) as HTMLButtonElement;
    expect(trim.disabled).toBe(true);
    fireEvent.click(screen.getAllByRole('button', { name: /^Speaker/ })[0]);
    await waitFor(() => expect(trim.disabled).toBe(false));
    fireEvent.click(trim);
    await waitFor(() => expect(command).toHaveBeenCalledWith('datasetTrim', { analysisId: 'result', speaker: 0, pieces: [0] }));
    const clip = { id: 'clip', fromSpeaker: true, name: 'Speech', durationMs: 5000, startMs: 0, endMs: 5000, waveform: [{ minimum: -.5, maximum: .6 }] };
    rerender(<VoicePage state={{ ...state, dataset, clip }} status={state.status} command={command} />);
    expect(screen.queryByRole('checkbox', { name: 'Isolate dialogue' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Play selection' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('clipPlay', { isolateDialogue: false, positionMs: 0 }));
    fireEvent.click(screen.getByRole('button', { name: 'Save reference voice' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('clipSave', { name: 'Speech', isolateDialogue: false }));
  });

  it('commits the reviewed trim before saving the reference voice', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture({ clip: { id: 'local-clip', name: 'Reference speech', durationMs: 10_000, startMs: 0, endMs: 5000,
      waveform: [{ minimum: -.5, maximum: .6 }, { minimum: -.2, maximum: .3 }] } });
    render(<VoicePage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: /^Your Voices/ }));
    fireEvent.click(screen.getAllByRole('button', { name: 'Create reference voice' })[0]);
    await waitFor(() => expect((screen.getByRole('button', { name: 'Save reference voice' }) as HTMLButtonElement).disabled).toBe(false));
    fireEvent.change(screen.getByRole('spinbutton', { name: 'Start (seconds)' }), { target: { value: '1' } });
    fireEvent.change(screen.getByRole('spinbutton', { name: 'End (seconds)' }), { target: { value: '6' } });
    fireEvent.change(screen.getByRole('textbox', { name: 'Voice name' }), { target: { value: 'My studio voice' } });
    command.mockClear();
    fireEvent.click(screen.getByRole('button', { name: 'Save reference voice' }));
    await waitFor(() => expect(command).toHaveBeenCalledTimes(2));
    expect(command.mock.calls[0]).toEqual(['clipTrim', { startMs: 1000, endMs: 6000 }]);
    expect(command.mock.calls[1]).toEqual(['clipSave', { name: 'My studio voice', isolateDialogue: false }]);
  });

  it('does not treat live effects as unsaved dialog edits when changing tabs', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture();
    render(<VoicePage state={state} status={state.status} command={command} />);
    expect(hasUnsavedChanges()).toBe(false);
    fireEvent.change(screen.getByRole('slider', { name: 'Pitch' }), { target: { value: '4.1' } });
    await waitFor(() => expect(command).toHaveBeenCalledWith('settingsSave', expect.anything()));
    expect(hasUnsavedChanges()).toBe(false);
    fireEvent.click(screen.getByRole('tab', { name: /^Your Voices/ }));
    expect(screen.queryByRole('dialog', { name: 'Discard unsaved changes?' })).toBeNull();
    expect(screen.getByRole('tab', { name: /^Your Voices/ }).getAttribute('aria-selected')).toBe('true');
  });

  it('finishes the latest live edit before selecting another saved voice', async () => {
    let finish!: () => void;
    const command = vi.fn().mockImplementation((action: string) => action === 'settingsSave' ? new Promise<void>(resolve => { finish = resolve; }) : Promise.resolve(null));
    const state = fixture({ profiles: [{ id: 'saved-voice', name: 'Warm desk voice', kind: 'effects' }] });
    render(<VoicePage state={state} status={state.status} command={command} />);
    fireEvent.change(screen.getByRole('slider', { name: 'Output gain' }), { target: { value: '5' } });
    await waitFor(() => expect(command).toHaveBeenCalledTimes(1));
    selectValue(screen.getByRole('combobox', { name: 'Saved voice' }), 'saved-voice');
    expect(command).not.toHaveBeenCalledWith('profileSelect', expect.anything());
    finish();
    await waitFor(() => expect(command).toHaveBeenCalledWith('profileSelect', { id: 'saved-voice' }));
  });

  it('coalesces rapid slider changes while native audio is busy and sends the final value', async () => {
    let finish!: () => void;
    const command = vi.fn().mockImplementationOnce(() => new Promise<void>(resolve => { finish = resolve; })).mockResolvedValue(null);
    render(<VoicePage state={fixture()} status={null} command={command} />);
    const pitch = screen.getByRole('slider', { name: 'Pitch' });
    fireEvent.change(pitch, { target: { value: '1' } });
    await waitFor(() => expect(command).toHaveBeenCalledTimes(1));
    for (const value of ['2', '3', '4', '5']) fireEvent.change(pitch, { target: { value } });
    expect((pitch as HTMLInputElement).disabled).toBe(false);
    expect(command).toHaveBeenCalledTimes(1);
    finish();
    await waitFor(() => expect(command).toHaveBeenCalledTimes(2));
    expect(command.mock.calls[1][1].settings.pitchSemitones).toBe(5);
  });

  it('sends live edits from all four effect tabs together and compares each EQ without losing its curve', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture();
    render(<VoicePage state={state} status={{ ...state.status, isRunning: true }} command={command} />);
    const tab = (name: string) => fireEvent.click(screen.getByRole('tab', { name }));
    const press = (name: string) => fireEvent.click(screen.getByRole('button', { name }));
    press('Compressor');
    press('Noise reduction');
    tab('Character');
    press('Animal');
    tab('Space & Tone');
    press('Echo');
    tab('Equalizer');
    const [pre, post] = screen.getAllByRole<HTMLInputElement>('slider', { name: '1k Hz' });
    fireEvent.change(pre, { target: { value: '-12' } });
    fireEvent.change(post, { target: { value: '6' } });
    press('Bypass pre EQ');
    expect([pre.disabled, post.disabled]).toEqual([true, false]);
    const expected = {
      compressorThresholdDb: -32, noiseReduction: .5, animal: .7, echo: .3,
      preEqDb: [0, 0, 0, 0, 0, -12, 0, 0, 0, 0], postEqDb: [0, 0, 0, 0, 0, 6, 0, 0, 0, 0],
    };
    await waitFor(() => expect(command.mock.calls.at(-1)?.[1].settings.effects).toMatchObject({ ...expected, bypassPreEq: true, bypassPostEq: false }));
    press('Bypass pre EQ');
    press('Bypass post EQ');
    expect([pre.disabled, post.disabled]).toEqual([false, true]);
    await waitFor(() => expect(command.mock.calls.at(-1)?.[1].settings.effects).toMatchObject({ ...expected, bypassPreEq: false, bypassPostEq: true }));
    expect(command.mock.calls.every(([action]) => action === 'settingsSave')).toBe(true);
  });

  it('explains when playback or the global controls prevent hearing live edits', () => {
    const state = fixture();
    const command = vi.fn().mockResolvedValue(null);
    const { rerender } = render(<VoicePage state={state} status={{ ...state.status, recordingPlaying: true }} command={command} />);
    expect(screen.getByText(/Playback uses the effects captured/)).toBeTruthy();
    rerender(<VoicePage state={state} status={{ ...state.status, isRunning: true }} command={command} />);
    fireEvent.click(screen.getByRole('button', { name: 'Bypass effects' }));
    expect(screen.getByText(/Bypass effects is on/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Bypass effects' }));
    fireEvent.change(screen.getByRole('slider', { name: 'Effects mix' }), { target: { value: '0' } });
    expect(screen.getByText(/Effects mix is at 0%/)).toBeTruthy();
  });

  it('offers live timbre and effects for AI reference voices too', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture({ models: [{ id: 'builtin', name: 'AI model', usesReference: true }], profiles: [{ id: 'reference', name: 'My voice', kind: 'reference' }], selectedProfileId: 'reference' });
    render(<VoicePage state={state} status={{ ...state.status, isRunning: true }} command={command} />);
    fireEvent.change(screen.getByRole('slider', { name: 'Timbre' }), { target: { value: '3' } });
    await waitFor(() => expect(command).toHaveBeenCalledWith('settingsSave', { settings: expect.objectContaining({ effects: expect.objectContaining({ formantSemitones: 3 }) }) }));
    fireEvent.click(screen.getByRole('button', { name: 'Save voice settings' }));
    await waitFor(() => expect(command).toHaveBeenCalledWith('profileSaveProcessing', undefined));
    expect(command).not.toHaveBeenCalledWith('stop');
  });

  it('reports a failed live edit and retries on the next change without locking sliders', async () => {
    const command = vi.fn().mockRejectedValueOnce(new Error('Audio settings unavailable.')).mockResolvedValue(null);
    render(<VoicePage state={fixture()} status={null} command={command} />);
    const pitch = screen.getByRole('slider', { name: 'Pitch' });
    fireEvent.change(pitch, { target: { value: '1' } });
    await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('Audio settings unavailable'));
    fireEvent.change(pitch, { target: { value: '2' } });
    await waitFor(() => expect(command).toHaveBeenCalledTimes(2));
    expect(command.mock.calls[1][1].settings.pitchSemitones).toBe(2);
  });

  it('keeps a reference name and trim when clearing is cancelled', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture({ clip: { id: 'local-clip', name: 'Reference speech', durationMs: 10_000, startMs: 0, endMs: 5000,
      waveform: [{ minimum: -.5, maximum: .6 }] } });
    const { rerender } = render(<VoicePage state={state} status={state.status} command={command} />);
    fireEvent.click(screen.getByRole('tab', { name: /^Your Voices/ }));
    fireEvent.click(screen.getAllByRole('button', { name: 'Create reference voice' })[0]);
    fireEvent.change(screen.getByRole('textbox', { name: 'Voice name' }), { target: { value: 'Keep this draft' } });
    fireEvent.change(screen.getByRole('spinbutton', { name: 'Start (seconds)' }), { target: { value: '1.25' } });
    fireEvent.click(screen.getByRole('button', { name: 'Clear editor' }));
    fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }));
    rerender(<VoicePage state={{ ...state, clip: { ...state.clip } }} status={{ ...state.status, clipPositionMs: 2000 }} command={command} />);
    expect((screen.getByRole('textbox', { name: 'Voice name' }) as HTMLInputElement).value).toBe('Keep this draft');
    expect((screen.getByRole('spinbutton', { name: 'Start (seconds)' }) as HTMLInputElement).value).toBe('1.25');
    expect(command).not.toHaveBeenCalledWith('clipClear', undefined);
    expect(hasUnsavedChanges()).toBe(true);
  });

  it('registers name dialog edits but does not mark live mute as an unsaved draft', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture({ settings: { ...defaultEffects(), muted: true } });
    render(<VoicePage state={state} status={state.status} command={command} />);
    expect(hasUnsavedChanges()).toBe(false);
    fireEvent.click(screen.getByRole('button', { name: 'Save voice settings' }));
    expect(hasUnsavedChanges()).toBe(false);
    fireEvent.change(screen.getByRole('textbox', { name: 'Voice name' }), { target: { value: 'A name I typed' } });
    await waitFor(() => expect(hasUnsavedChanges()).toBe(true));
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }));
    expect((screen.getByRole('textbox', { name: 'Voice name' }) as HTMLInputElement).value).toBe('A name I typed');
  });
});

function defaultEffects() { return { preset: 'clean', pitchSemitones: 0, gainDb: 0 }; }

describe('text to speech', () => {
  const speech = {
    models: [{ id: 'small', name: 'Small speaker', ownVoice: true, savedVoices: true, needsWords: false }],
    modelId: 'small', profileId: null, destination: 'headphones', maxText: 1000, transcripts: [{ id: 'coach', text: 'Hello there.' }],
  };
  const profiles = [{ id: 'coach', name: 'Coach', kind: 'reference' }, { id: 'warm', name: 'Warm mix', kind: 'effects' }];
  const open = (state: any, command: any, openSpeechModels?: () => void) => {
    const view = render(<VoicePage state={state} status={state.status} command={command} openSpeechModels={openSpeechModels} />);
    fireEvent.click(screen.getByRole('tab', { name: 'Text to Speech' }));
    return view;
  };

  it('offers the Marketplace when no speech model is installed', () => {
    const openModels = vi.fn();
    open(fixture({ speech: { ...speech, models: [] } }), vi.fn().mockResolvedValue(null), openModels);
    expect(screen.queryByLabelText('Message')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Get text to speech models' }));
    expect(openModels).toHaveBeenCalledOnce();
  });

  it('warns when the saved clip does not suit the model, and lists the lengths while trimming a new one', async () => {
    const clip = { min: 3, max: 10, uses: null, text: '3 to 10 seconds recommended.' };
    const models = [{ ...speech.models[0], clip }, { ...speech.models[0], id: 'quiet', name: 'Quiet speaker', clip: { text: 'The maker doesn’t recommend a length.' } }];
    const state = fixture({ speech: { ...speech, models, profileId: 'coach' }, profiles: [{ ...profiles[0], durationMs: 14_000 }] });
    const view = open(state, vi.fn().mockResolvedValue(null));
    expect(screen.getByText('This voice’s clip is 14.0 seconds long. This model’s maker recommends up to 10.')).toBeTruthy();
    view.unmount();
    render(<VoiceClipModal {...{ open: true, onClose: vi.fn(), error: '', status: {}, blocked: false, clip: { name: 'Clip', waveform: [] }, clipDuration: 20_000, trim: { startMs: 0, endMs: 15_000 }, setTrim: vi.fn(),
      selectionMs: 15_000, wanted: [models[0]], clipCanSave: true, editorName: '', setEditorName: vi.fn(), playhead: 0, setPlayhead: vi.fn(), busy: '', musicRemovalAvailable: false,
      onClear: vi.fn(), onSave: vi.fn(), onPlayPause: vi.fn(), isolateDialogue: false, onIsolate: vi.fn() }} />);
    expect(screen.getByRole('list', { name: 'Best length for your models', hidden: true }).textContent).toBe('Small speaker: 3 to 10 seconds recommended.');
  });

  it('speaks the message on Enter, and Shift with Enter only adds a line', async () => {
    const command = vi.fn().mockResolvedValue(null);
    open(fixture({ speech, profiles }), command);
    const message = screen.getByRole('textbox', { name: /Message/ });
    fireEvent.keyDown(message, { key: 'Enter' });
    expect(command).not.toHaveBeenCalled();
    fireEvent.change(message, { target: { value: 'I am open on the wing' } });
    fireEvent.keyDown(message, { key: 'Enter', shiftKey: true });
    expect(command).not.toHaveBeenCalled();
    fireEvent.keyDown(message, { key: 'Enter' });
    await waitFor(() => expect(command).toHaveBeenCalledExactlyOnceWith('speechSay', { text: 'I am open on the wing', modelId: 'small', destination: 'headphones' }));
  });

  it('sends the saved voice, and keeps the message when switching tabs', async () => {
    const command = vi.fn().mockResolvedValue(null);
    open(fixture({ speech: { ...speech, profileId: 'coach' }, profiles }), command);
    expect(screen.queryByRole('textbox', { name: /Words/ })).toBeNull();
    fireEvent.change(screen.getByRole('textbox', { name: /Message/ }), { target: { value: 'Set a screen' } });
    fireEvent.click(screen.getByRole('radio', { name: /Xbox player/ }));
    fireEvent.click(screen.getByRole('tab', { name: 'Live Voice' }));
    fireEvent.click(screen.getByRole('tab', { name: 'Text to Speech' }));
    fireEvent.click(screen.getByRole('button', { name: 'Speak' }));
    await waitFor(() => expect(command).toHaveBeenCalledExactlyOnceWith('speechSay',
      { text: 'Set a screen', modelId: 'small', destination: 'xbox', profileId: 'coach' }));
  });

  it('asks for what each model needs before it speaks', () => {
    const model = { id: 'copy', name: 'Copy', ownVoice: false, savedVoices: true, needsWords: true };
    const state = fixture({ speech: { ...speech, models: [model], modelId: 'copy' } });
    const { rerender } = open(state, vi.fn());
    const speak = () => screen.getByRole('button', { name: 'Speak' }) as HTMLButtonElement;
    fireEvent.change(screen.getByRole('textbox', { name: /Message/ }), { target: { value: 'Hi' } });
    expect(screen.getByText(/Create one from a clip in Your voices first/)).toBeTruthy();
    expect(speak().disabled).toBe(true);
    rerender(<VoicePage state={{ ...state, profiles }} status={state.status} command={vi.fn()} />);
    expect(speak().disabled).toBe(false);
    const silent = { ...speech, models: [model], modelId: 'copy', transcripts: [] };
    rerender(<VoicePage state={{ ...state, profiles, speech: silent }} status={state.status} command={vi.fn()} />);
    expect(speak().disabled).toBe(true);
    expect(screen.getByText('This model needs the words in the clip')).toBeTruthy();
    rerender(<VoicePage state={{ ...state, profiles, speech: { ...silent, canTranscribe: true } }} status={state.status} command={vi.fn()} />);
    expect(speak().disabled).toBe(false);
    expect(screen.getByText(/Studio will write them down first/)).toBeTruthy();
    rerender(<VoicePage state={{ ...state, profiles, speech: { ...speech, models: [{ ...model, ownVoice: true, savedVoices: false }] } }} status={state.status} command={vi.fn()} />);
    expect(screen.queryByText(/write them down first/)).toBeNull();
    expect(speak().disabled).toBe(false);
  });

  it('stops from the same button, then offers the last message again and shows a failure', async () => {
    const command = vi.fn().mockResolvedValue(null);
    const state = fixture({ speech, profiles });
    const { rerender } = open(state, command);
    const speak = screen.getByRole('button', { name: 'Speak' });
    rerender(<VoicePage state={state} status={{ ...state.status, speech: { stage: 'loading' } }} command={command} />);
    expect(screen.getByRole('button', { name: 'Stop speaking' })).toBe(speak);
    fireEvent.click(speak);
    await waitFor(() => expect(command).toHaveBeenCalledExactlyOnceWith('speechStop', undefined));
    command.mockClear();
    rerender(<VoicePage state={state} status={{ ...state.status, speech: { stage: 'idle', hasAudio: true, error: 'This model has no voice of its own.' } }} command={command} />);
    expect(await screen.findByText('This model has no voice of its own.')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Say it again' }));
    await waitFor(() => expect(command).toHaveBeenCalledExactlyOnceWith('speechReplay', { destination: 'headphones' }));
  });
});

describe('words in a saved clip', () => {
  const profiles = [{ id: 'coach', name: 'Coach', kind: 'reference', durationMs: 9000 }, { id: 'warm', name: 'Warm mix', kind: 'effects' }];
  const speech = { models: [], transcripts: [{ id: 'coach', text: 'Hello there.' }], canTranscribe: true };
  const open = async (state: any, command: any, getModels?: () => void) => {
    render(<VoicePage state={state} status={state.status} command={command} openTranscriptionModels={getModels} />);
    fireEvent.click(screen.getByRole('tab', { name: /Your Voices/ }));
    fireEvent.pointerDown(screen.getByRole('button', { name: 'More actions for Coach' }), { button: 0, ctrlKey: false });
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Words in the clip' }));
    return await screen.findByRole('textbox', { name: /Words/ }) as HTMLTextAreaElement;
  };

  it('writes them down, and keeps them only after Save', async () => {
    const command = vi.fn(async (action: string) => action === 'profileTranscribe' ? { text: 'Hello there, team.' } : { id: 'coach' });
    const words = await open(fixture({ speech, profiles }), command);
    expect(words.value).toBe('Hello there.');
    fireEvent.click(screen.getByRole('button', { name: 'Write them down for me' }));
    await waitFor(() => expect(words.value).toBe('Hello there, team.'));
    expect(command).toHaveBeenCalledExactlyOnceWith('profileTranscribe', { id: 'coach' });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(command).toHaveBeenLastCalledWith('profileWords', { id: 'coach', text: 'Hello there, team.' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('asks before dropping typed words, and offers the models when none is installed', async () => {
    const getModels = vi.fn();
    const words = await open(fixture({ speech: { ...speech, transcripts: [], canTranscribe: false }, profiles }), vi.fn(), getModels);
    expect(screen.queryByRole('button', { name: 'Write them down for me' })).toBeNull();
    fireEvent.change(words, { target: { value: 'Typed words' } });
    fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Get speech to text models' }));
    expect(getModels).not.toHaveBeenCalled();
    fireEvent.click(await screen.findByRole('button', { name: 'Discard changes' }));
    expect(getModels).toHaveBeenCalledOnce();
  });
});
