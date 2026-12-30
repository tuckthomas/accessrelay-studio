// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { SpeechTab } from './SpeechTab';

afterEach(cleanup);

const baseProfiles = [{ id: 'p1', name: 'Saved voice', kind: 'reference', durationMs: 8000 }];
const baseModels = [{ id: 'remote:tts', name: 'Remote TTS', ownVoice: true, savedVoices: true, needsWords: false, clip: null }];

describe('SpeechTab with active AI provider', () => {
  it('shows active remote provider notice and dispatches speechSay when ready', async () => {
    const run = vi.fn().mockResolvedValue(null);
    render(
      <SpeechTab
        speech={{
          models: baseModels,
          provider: { id: 'remote-gpu', name: 'Remote GPU', ready: true, statusMessage: 'Ready.' },
          destination: 'headphones',
        }}
        status={{ stage: 'idle', hasAudio: false }}
        profiles={baseProfiles}
        outputName="Headphones"
        xboxConnected={false}
        draft={{ text: 'Hello from provider', modelId: 'remote:tts', profileId: 'p1', destination: 'headphones' }}
        setDraft={vi.fn()}
        blocked={false}
        run={run}
        openLibrary={vi.fn()}
      />,
    );
    expect(screen.getByText('Active AI provider: Remote GPU')).toBeTruthy();
    const speak = screen.getByRole('button', { name: 'Speak' }) as HTMLButtonElement;
    expect(speak.disabled).toBe(false);
    fireEvent.click(speak);
    await waitFor(() => expect(run).toHaveBeenCalledWith('speechSay', {
      text: 'Hello from provider',
      modelId: 'remote:tts',
      profileId: 'p1',
      destination: 'headphones',
    }));
  });

  it('disables Speak and shows provider status message when not ready', () => {
    render(
      <SpeechTab
        speech={{
          models: baseModels,
          provider: { id: 'remote-gpu', name: 'Remote GPU', ready: false, statusMessage: 'Start a session in Development first.' },
          destination: 'headphones',
        }}
        status={{ stage: 'idle', hasAudio: false }}
        profiles={baseProfiles}
        outputName="Headphones"
        xboxConnected={false}
        draft={{ text: 'Hello', modelId: 'remote:tts', destination: 'headphones' }}
        setDraft={vi.fn()}
        blocked={false}
        run={vi.fn()}
        openLibrary={vi.fn()}
      />,
    );
    expect(screen.getByText('Start a session in Development first.')).toBeTruthy();
    const speak = screen.getByRole('button', { name: 'Speak' }) as HTMLButtonElement;
    expect(speak.disabled).toBe(true);
  });
});
