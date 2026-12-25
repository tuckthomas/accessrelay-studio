// @vitest-environment jsdom
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { VoiceRecordingsModal, speechTime, type VoiceDataset } from './VoiceRecordingsModal';

afterEach(cleanup);
beforeAll(() => {
  HTMLDialogElement.prototype.showModal ??= function (this: HTMLDialogElement) { this.open = true; };
  HTMLDialogElement.prototype.close ??= function (this: HTMLDialogElement) { this.open = false; };
});

const recordings = [{ id: 'a', name: 'party.mp4', durationMs: 600_000, isolateDialogue: true }, { id: 'b', name: 'stream.wav', durationMs: 300_000, isolateDialogue: true }];
const pieces = [
  { id: 0, recording: 0, startMs: 0, durationMs: 4000, speaker: 3, clarity: 20 },
  { id: 1, recording: 0, startMs: 5000, durationMs: 9000, speaker: 7, clarity: 18 },
  { id: 2, recording: 1, startMs: 2000, durationMs: 8000, speaker: 7, clarity: 34 },
];
const base: VoiceDataset = { detectionInstalled: true, maxMinutes: 60, referenceMs: 30_000,
  trainingMs: 600_000, maxTrainingMs: 1_800_000, recordings, pieces: null };

function show(dataset: Partial<VoiceDataset> = {}, run = vi.fn().mockResolvedValue({ id: 'new' }), status: any = {}) {
  const onSaved = vi.fn(), onCancel = vi.fn(), openModels = vi.fn();
  render(<VoiceRecordingsModal open musicRemovalAvailable
    audioSources={[{ id: 'youtube', form: { label: 'YouTube link', placeholder: 'Link', hint: '' } }]} onClose={() => {}} onSaved={onSaved} dataset={{ ...base, ...dataset }} status={status}
    error="" busy="" blocked={!!status.busy} run={run} onCancel={onCancel} openModels={openModels} />);
  return { run, onSaved, onCancel, openModels };
}
const button = (name: string | RegExp) => screen.getByRole('button', { name }) as HTMLButtonElement;

describe('building a voice from recordings', () => {
  it('starts by adding recordings', () => {
    const { run } = show({ recordings: [] });
    expect(button('Find speakers').disabled).toBe(true);
    fireEvent.click(button('Add recordings'));
    expect(run).toHaveBeenCalledExactlyOnceWith('datasetAdd', { isolateDialogue: true });
  });

  it('adds dropped files, but not while it is busy', () => {
    const file = new File(['sound'], 'party.mp4'), dataTransfer = { types: ['Files'], files: [file] };
    const { run } = show({ recordings: [] });
    fireEvent.drop(screen.getByText('Add one or more recordings'), { dataTransfer });
    expect(run).toHaveBeenCalledExactlyOnceWith('datasetDrop', { isolateDialogue: true }, [file]);
    cleanup();
    const busy = show({ recordings: [] }, undefined, { busy: true });
    fireEvent.drop(screen.getByText('Add one or more recordings'), { dataTransfer });
    expect(busy.run).not.toHaveBeenCalled();
  });

  it('applies the import checkbox to links and lets each recording opt out', async () => {
    const { run } = show({ recordings: [] });
    const isolation = screen.getByRole('checkbox', { name: 'Isolate dialogue' });
    expect(isolation).toHaveProperty('checked', true);
    fireEvent.click(isolation);
    fireEvent.change(screen.getByRole('textbox', { name: 'YouTube link' }), { target: { value: 'example' } });
    fireEvent.click(button('Get audio'));
    await waitFor(() => expect(run).toHaveBeenCalledWith('datasetFetch', { source: 'youtube', input: 'example', isolateDialogue: false }));
    cleanup();
    const loaded = show();
    fireEvent.click(screen.getByRole('checkbox', { name: 'Isolate dialogue in party.mp4' }));
    expect(loaded.run).toHaveBeenCalledWith('datasetIsolation', { id: 'a', enabled: false });
    expect(screen.getByRole('checkbox', { name: 'Isolate dialogue in stream.wav' })).toHaveProperty('checked', true);
  });

  it('sends people to Marketplace for the detector, and works without it for one person', () => {
    const { run, openModels } = show({ detectionInstalled: false });
    expect(button('Find speakers').disabled).toBe(true);
    fireEvent.click(button('Get speaker detection in Marketplace'));
    expect(openModels).toHaveBeenCalledOnce();
    expect(run).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('checkbox', { name: 'Only one person talks in these recordings' }));
    expect(screen.queryByRole('button', { name: /Marketplace/ })).toBeNull();
    fireEvent.click(button('Find clean speech'));
    expect(run).toHaveBeenLastCalledWith('datasetAnalyze', { singleSpeaker: true });
  });

  it('lists the main speaker first, plays their clearest speech and saves only the chosen pieces', async () => {
    const { run, onSaved } = show({ pieces });
    const people = screen.getAllByRole('button', { name: /^Speaker/ });
    expect(people.map(item => item.textContent)).toEqual(['Speaker 117 s of clean speech · 2 of 2 recordings', 'Speaker 24.0 s of clean speech · 1 of 2 recordings']);
    expect(button('Save voice').disabled).toBe(true);
    fireEvent.click(button('Play Speaker 1'));
    expect(run).toHaveBeenLastCalledWith('datasetPlay', { piece: 2 });

    fireEvent.click(people[0]);
    fireEvent.click(screen.getByRole('checkbox', { name: 'Use party.mp4 at 5.0 s' }));
    fireEvent.change(screen.getByRole('textbox', { name: 'Voice name' }), { target: { value: 'Mine' } });
    fireEvent.click(button('Save voice'));
    await waitFor(() => expect(onSaved).toHaveBeenCalledOnce());
    expect(run).toHaveBeenLastCalledWith('datasetSave', { name: 'Mine', pieces: [2], keepTraining: true });
  });

  it('can join one person who was heard as two', () => {
    show({ pieces });
    screen.getAllByRole('button', { name: /^Speaker/ }).forEach(item => fireEvent.click(item));
    expect(screen.getByText('3 of 3 used')).toBeTruthy();
    expect(screen.getByRole('meter', { name: 'Voice cloning: 21 s of 30 s' })).toBeTruthy();
  });

  it('selects a single speaker automatically and keeps the dialog open after a failed save', async () => {
    const { run, onSaved } = show({ pieces: pieces.slice(1) }, vi.fn().mockResolvedValue(undefined));
    fireEvent.change(screen.getByRole('textbox', { name: 'Voice name' }), { target: { value: 'Mine' } });
    fireEvent.click(button('Save voice'));
    await waitFor(() => expect(run).toHaveBeenCalledOnce());
    expect(onSaved).not.toHaveBeenCalled();
    expect((screen.getByRole('textbox', { name: 'Voice name' }) as HTMLInputElement).value).toBe('Mine');
  });

  it('shows progress and can be cancelled', () => {
    const { onCancel } = show({}, vi.fn(), { busy: true, message: 'Finding the speakers… 40%' });
    expect(screen.getByText('Finding the speakers… 40%')).toBeTruthy();
    fireEvent.click(button('Cancel'));
    expect(onCancel).toHaveBeenCalledOnce();
  });

  it('formats short and long speech', () => {
    expect([4000, 59_400, 60_000, 605_000].map(speechTime)).toEqual(['4.0 s', '59 s', '1:00 min', '10:05 min']);
  });
});
