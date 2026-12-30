// @vitest-environment jsdom
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { TrainingNotice, VoiceTrainModal, type VoiceTraining } from './VoiceTrainModal';

afterEach(cleanup);
beforeAll(() => {
  HTMLDialogElement.prototype.showModal ??= function (this: HTMLDialogElement) { this.open = true; };
  HTMLDialogElement.prototype.close ??= function (this: HTMLDialogElement) { this.open = false; };
});

const base: VoiceTraining = { installed: true, minimumMs: 60_000, goalMs: 600_000, gpu: { supported: true, name: 'Card', reason: null } };
function show(training: Partial<VoiceTraining> = {}, trainingMs = 120_000, run = vi.fn().mockResolvedValue(null), props: any = {}) {
  const onClose = vi.fn();
  render(<VoiceTrainModal profile={{ id: 'v', name: 'Mine', trainingMs }} onClose={onClose} training={{ ...base, ...training }}
    error="" blocked={false} running={false} busy="" run={run} {...props} />);
  return { run, onClose };
}
const button = (name: string) => screen.getByRole('button', { name }) as HTMLButtonElement;

describe('training a voice', () => {
  it('sends people to Marketplace when training is not installed', () => {
    const openModels = vi.fn();
    const { run } = show({ installed: false }, 120_000, undefined, { openModels });
    expect(screen.queryByRole('button', { name: 'Start training' })).toBeNull();
    fireEvent.click(button('Get RVC training in Marketplace'));
    expect(openModels).toHaveBeenCalledOnce();
    expect(run).not.toHaveBeenCalled();
  });

  it('trains and closes', async () => {
    const { run, onClose } = show();
    fireEvent.click(button('Start training'));
    await waitFor(() => expect(onClose).toHaveBeenCalledOnce());
    expect(run).toHaveBeenCalledExactlyOnceWith('trainStart', { id: 'v', longer: false });
  });

  it('stays open when the start is refused', async () => {
    const { run, onClose } = show({}, 120_000, vi.fn().mockResolvedValue(undefined));
    fireEvent.click(screen.getByRole('checkbox', { name: 'Train for longer' }));
    fireEvent.click(button('Start training'));
    await waitFor(() => expect(run).toHaveBeenCalledExactlyOnceWith('trainStart', { id: 'v', longer: true }));
    expect(onClose).not.toHaveBeenCalled();
  });

  it.each([
    ['too little speech', {}, 30_000, /at least one minute/],
    ['an unsupported card', { gpu: { supported: false, reason: 'Needs 6 GB.' } }, 120_000, /Needs 6 GB/],
    ['a card that is still being read', { gpu: null }, 120_000, /Checking your graphics card/],
  ])('cannot start with %s', (_, training, trainingMs, message) => {
    show(training as any, trainingMs as number);
    expect(screen.getByText(message as RegExp)).toBeTruthy();
    expect(button('Start training').disabled).toBe(true);
  });

  it('shows progress with a stop button, then the result', () => {
    const job = { profileId: 'v', name: 'Mine', stage: 'train', percent: 40, running: true, stopping: false, error: null };
    const onCancel = vi.fn(), onDismiss = vi.fn();
    const { rerender } = render(<TrainingNotice job={job} onCancel={onCancel} onDismiss={onDismiss} />);
    expect(screen.getByText('Training')).toBeTruthy();
    fireEvent.click(button('Stop training'));
    expect(onCancel).toHaveBeenCalledOnce();
    rerender(<TrainingNotice job={{ ...job, running: false, error: 'Out of memory.' }} onCancel={onCancel} onDismiss={onDismiss} />);
    expect(screen.getByText(/Out of memory/)).toBeTruthy();
    fireEvent.click(button('Dismiss'));
    expect(onDismiss).toHaveBeenCalledOnce();
  });

  it('allows starting via an active ready remote AI provider without local RVC or GPU', async () => {
    const { run, onClose } = show({
      installed: false,
      gpu: { supported: false, reason: 'No local GPU.' },
      remoteProvider: { id: 'remote-gpu', name: 'Remote GPU', ready: true, statusMessage: 'Ready.' },
    });
    expect(screen.getByText('Active AI provider: Remote GPU')).toBeTruthy();
    expect(screen.queryByText(/No local GPU/)).toBeNull();
    fireEvent.click(button('Start training'));
    await waitFor(() => expect(onClose).toHaveBeenCalledOnce());
    expect(run).toHaveBeenCalledExactlyOnceWith('trainStart', { id: 'v', longer: false });
  });

  it('disables start and shows status when active remote AI provider is not ready', () => {
    show({
      installed: false,
      gpu: null,
      remoteProvider: { id: 'remote-gpu', name: 'Remote GPU', ready: false, statusMessage: 'Start a session first.' },
    });
    expect(screen.getByText('Start a session first.')).toBeTruthy();
    expect(button('Start training').disabled).toBe(true);
  });
});
