import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { StreamHistorySettings } from './StreamHistorySettings';

const host = vi.hoisted(() => ({ command: vi.fn(), subscribe: () => () => {} }));
vi.mock('../../api', () => ({desktop: host}));
afterEach(() => { cleanup(); host.command.mockReset(); });

const policy = {enabled: false, detailDays: 30, summaryDays: 365, eventDays: 90, budgetMiB: 128};
const utc = '2026-10-15T15:00:00.000Z';
function setup(permitted = true) {
  host.command.mockImplementation(async (action: string) => {
    switch (action) {
      case 'vision.streamHistory': return {
        state: 'ready', policy, permitted, bytes: 256,
        sessions: [{id: 'a', startedUtc: utc, scheduled: 121, seconds: 1200, endReason: 'userStopped'}],
        comparisons: [{id: 'a', retained: 120, stale: 1, missing: [{first: 4, last: 4}],
          rows: [{interval: 0, utc, quality: 'warmUp', stale: true, fps: 60}], events: [],
          shots: [{utc, join: 'matched', interval: 0, sequence: 50, evidence: 1}]}],
      };
      case 'vision.streamPreview': return {state: 'ready', expiry: {samples: 120, events: 1, summaries: 1, bytes: 256}};
      case 'vision.streamApply': return {state: 'ready'};
      case 'vision.streamOpen': return {opened: false};
    }
  });
  render(<StreamHistorySettings />);
}
describe('stream history', () => {
  it('refuses collection without diagnostics consent', async () => {
    setup(false);
    await screen.findByText(/Enable recent diagnostic reports/);
    expect((screen.getByRole('button', {name: 'Preview changes'}) as HTMLButtonElement).disabled).toBe(true);
    expect(host.command).toHaveBeenCalledTimes(1);
  });

  it('previews expiry, lets the user cancel and only clears after confirmation', async () => {
    setup();
    const button = await screen.findByRole('button', {name: 'Clear stream history'});
    fireEvent.click(button);
    await screen.findByText(/120 samples, 1 event, 1 summary/);
    expect(host.command).toHaveBeenLastCalledWith('vision.streamPreview', {policy, clear: true});
    fireEvent.click(screen.getByRole('button', {name: 'Cancel'}));
    expect(host.command).toHaveBeenCalledTimes(2);
    fireEvent.click(button);
    fireEvent.click(await screen.findByRole('button', {name: 'Clear history'}));
    await waitFor(() => expect(host.command).toHaveBeenCalledWith('vision.streamApply', {policy, clear: true}));
  });

  it('shows gaps, passes only opaque shot coordinates to the host and pages by interval', async () => {
    setup();
    await screen.findByText('Unavailable intervals include 4.');
    fireEvent.click(screen.getByText('Shots and evidence'));
    fireEvent.click(await screen.findByRole('button', {name: /Open evidence for/}));
    await screen.findByText('This evidence is no longer available.');
    expect(host.command).toHaveBeenCalledWith('vision.streamOpen', {connectionId: 'a', sequence: 50});
    fireEvent.click(screen.getByRole('button', {name: 'Later intervals'}));
    await waitFor(() => expect(host.command).toHaveBeenCalledWith('vision.streamHistory', expect.objectContaining({from: 60})));
  });
});
