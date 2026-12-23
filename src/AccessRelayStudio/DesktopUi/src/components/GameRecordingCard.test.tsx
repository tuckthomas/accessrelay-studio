// @vitest-environment jsdom
import { act } from 'react';
import { createRoot, type Root } from 'react-dom/client';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { GameRecordingCard } from './GameRecordingCard';
import { duration, timeLeft } from './recordingFormat';

const saved = { id: 'game-20261222-190000-abc123', startedUtc: '2026-12-23T00:00:00Z', source: 'Xbox', seconds: 3725, bytes: 11.9e9, width: 2560, height: 1440, recording: false, interrupted: false };
const library = { folder: 'D:\\Games', freeBytes: 49e9, reservedBytes: 5e9, totalBytes: 11.9e9, recordings: [saved] };
let host: HTMLElement, root: Root;
beforeEach(() => { (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true; host = document.body.appendChild(document.createElement('div')); root = createRoot(host); });
afterEach(() => { act(() => root.unmount()); host.remove(); });
const button = (text: string, within: ParentNode = document) => [...within.querySelectorAll('button')].find(item => item.textContent?.trim() === text)!;
async function show(status: any, command: any) { await act(async () => { root.render(<GameRecordingCard status={status} command={command} />); }); }

test('describes length and remaining time', () => {
  expect(duration(3725.9)).toBe('1:02:05');
  expect(timeLeft(49e9, 5e9)).toBe('about 3 hours');
  expect(timeLeft(10e9, 5e9, { seconds: 100, bytes: 1e9 })).toBe('about 8 minutes');
});

test('starts, stops and shows where the space goes', async () => {
  const command = vi.fn(async (action: string) => action === 'gameRecordList' ? library : null);
  await show({ available: true }, command);
  expect(host.textContent).toContain('D:\\Games');
  expect(host.textContent).toContain('11.9 GB');
  await act(async () => { button('Record game').click(); });
  expect(command).toHaveBeenCalledWith('gameRecordStart', undefined);
  await show({ available: true, current: { id: 'x', isRecording: true, isFinished: false, message: 'Recording.', seconds: 61, bytes: 2e8, width: 2560, height: 1440, freeBytes: 40e9, missedFrames: 0 } }, command);
  expect(host.textContent).toContain('1:01');
  await act(async () => { button('Stop recording').click(); });
  expect(command).toHaveBeenCalledWith('gameRecordStop', undefined);
});

test('deletes only after the person confirms', async () => {
  const command = vi.fn(async (action: string) => action === 'gameRecordDelete' ? { ...library, recordings: [], totalBytes: 0 } : library);
  await show({ available: false }, command);
  expect(button('Record game').disabled).toBe(true);
  await act(async () => { button('Delete').click(); });
  expect(command).not.toHaveBeenCalledWith('gameRecordDelete', expect.anything());
  await act(async () => { button('Delete recording').click(); });
  expect(command).toHaveBeenCalledWith('gameRecordDelete', { id: saved.id });
  expect(host.textContent).toContain('No recordings yet');
});
