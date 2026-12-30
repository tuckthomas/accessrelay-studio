// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { RecordingSearch } from './RecordingSearch';

const command = vi.hoisted(() => vi.fn());
vi.mock('../api', () => ({ desktop: { command }, isDesignPreview: false }));
afterEach(() => { cleanup(); command.mockReset(); });

test('searches by keyboard, distinguishes offline evidence and opens only by the saved ID', async () => {
  const item = { id: 'abc', kind: 'diagnostics', title: 'Frost', startedUtc: '2026-12-29T14:00:00Z', bytes: 1000, clips: 3, availability: 'archived' };
  command.mockResolvedValueOnce({ state: 'ready', items: [item, { ...item, id: 'missing', availability: 'offline' }] })
    .mockResolvedValueOnce({ state: 'ready', items: [{ evidenceId: 'diag/abc', availability: 'archived' }] })
    .mockResolvedValueOnce({ state: 'ready', opened: true });
  render(<RecordingSearch />);
  const input = screen.getByLabelText('Game, recording ID or UTC date');
  fireEvent.change(input, { target: { value: 'frost' } });
  fireEvent.keyDown(input, { key: 'Enter' });
  await screen.findByRole('table', { name: 'Recording search results' });
  expect(command).toHaveBeenCalledWith('vision.historyRecordings', { search: 'frost', availability: '', limit: 100 });
  expect((screen.getByRole('button', { name: 'Open folder for missing' }) as HTMLButtonElement).disabled).toBe(true);
  fireEvent.click(screen.getByRole('button', { name: 'Open folder for abc' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('vision.historyEvidenceOpen', { evidenceId: 'diag/abc', as: 'folder' }));
});

test('reports a deferred archive scan while a game is active', async () => {
  command.mockResolvedValueOnce({ state: 'unavailable', reason: 'locked' });
  render(<RecordingSearch />);
  fireEvent.click(screen.getByRole('button', { name: 'Refresh index' }));
  expect(await screen.findByText('The recording scan waits until gameplay stops.')).toBeTruthy();
});
