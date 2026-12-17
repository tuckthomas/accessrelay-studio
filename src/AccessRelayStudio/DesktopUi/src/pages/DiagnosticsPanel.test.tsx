import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { DiagnosticsPanel } from './DiagnosticsPanel';

afterEach(cleanup);
const contact = 'reports@example.invalid';
const sample = { id: 'reviewed', json: JSON.stringify({ schema: 1, kind: 'manual', firstFrameMs: 3680,
  resources: { scope: 'studioAndWebView', processes: 7, intervalMs: 1500, cpuPercent: .2, privateCommitMiB: 450 } }), recipient: contact };
function setup(options: { recipient?: string | null; saved?: boolean; fail?: boolean; json?: string } = {}) {
  const command = vi.fn(async (action: string, args?: any) => {
    switch (action) {
      case 'diagnostics.state': return { enabled: !!options.saved, failure: !!options.saved, performance: !!options.saved };
      case 'diagnostics.preview': return { ...sample, json: options.json ?? sample.json, ...('recipient' in options ? { recipient: options.recipient } : {}) };
      case 'diagnostics.retention': return { enabled: args.enabled };
      case 'diagnostics.save': return 'Report saved.';
      case 'diagnostics.email':
        if (options.fail) throw new Error('Could not open your email app.');
        return 'Check the draft in your email app and press Send there.';
    }
  });
  render(<DiagnosticsPanel command={command} />);
  return command;
}

const draft = () => screen.getByRole('button', { name: 'Open email draft' }) as HTMLButtonElement;
const optIn = () => screen.getByRole('checkbox', { name: 'Include this report in an email' }) as HTMLInputElement;
const click = (name: string) => fireEvent.click(screen.getByRole('button', { name }));
async function open() {
  click('Review current report');
  await screen.findByRole('dialog', { name: 'Review diagnostic report' });
}

describe('diagnostic reporting', () => {
  it('separates a playback interruption from interface failures and requires a fresh email opt-in', async () => {
    const json = JSON.stringify({ schema: 2, kind: 'failure', interfaceFailures: 0,
      playback: { interruptions: 2, lastInterruption: 'channelSend' } });
    setup({ saved: true, json });
    fireEvent.click(await screen.findByRole('button', { name: 'Review last failure' }));
    await screen.findByRole('dialog', { name: 'Review diagnostic report' });
    expect(screen.getByText('Interface failures').parentElement?.textContent).toBe('Interface failures0');
    expect(screen.getByText('Remote Play interruptions').parentElement?.textContent).toBe('Remote Play interruptions2');
    expect(screen.getByText('The Xbox data channel could not send data')).toBeTruthy();
    expect(screen.getByLabelText('Report contents').textContent).toBe(json);
    expect(draft().disabled).toBe(true);
  });

  it('requires a separate decision for each reviewed report, even when retention is enabled', async () => {
    const command = setup({ saved: true });
    await screen.findByRole('button', { name: 'Review saved performance' });
    expect(command.mock.calls.map(([name]) => name)).toEqual(['diagnostics.state']);
    await open();
    expect(screen.getByLabelText('Report contents').textContent).toBe(sample.json);
    expect(screen.getByText(contact)).toBeTruthy();
    expect(screen.getByText('3.68 s')).toBeTruthy();
    expect(screen.getByText('1.50 s')).toBeTruthy();
    expect(screen.getByText(/timer starts inside Studio/)).toBeTruthy();
    expect(draft().disabled).toBe(true);
    fireEvent.click(optIn());
    click('Cancel');
    expect(command).toHaveBeenCalledWith('diagnostics.dismiss', { id: sample.id });
    expect(command.mock.calls.some(([name]) => name === 'diagnostics.email')).toBe(false);
    await open();
    expect(optIn().checked).toBe(false);
    fireEvent.click(optIn());
    fireEvent.click(draft());
    await screen.findByText(/Check the draft/);
    expect(command).toHaveBeenCalledWith('diagnostics.email', { id: sample.id, consent: true });
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('allows local export without consent to email, even when a contact is missing', async () => {
    const command = setup({ recipient: null });
    const keep = await screen.findByRole('checkbox', { name: 'Keep recent reports on this PC' }) as HTMLInputElement;
    expect(keep.checked).toBe(false);
    await open();
    expect(screen.queryByRole('button', { name: 'Open email draft' })).toBeNull();
    click('Save JSON');
    await screen.findByText('Report saved.');
    expect(command).toHaveBeenLastCalledWith('diagnostics.save', { id: sample.id });
  });

  it('removes both saved preview actions on opt-out', async () => {
    const command = setup({ saved: true });
    fireEvent.click(await screen.findByRole('button', { name: 'Review last failure' }));
    await screen.findByRole('dialog');
    expect(command).toHaveBeenCalledWith('diagnostics.preview', { kind: 'failure' });
    click('Cancel');
    fireEvent.click(screen.getByRole('checkbox', { name: 'Keep recent reports on this PC' }));
    await waitFor(() => expect(screen.queryByText('Review saved performance')).toBeNull());
    expect(screen.queryByText('Review last failure')).toBeNull();
    expect(command).toHaveBeenCalledWith('diagnostics.retention', { enabled: false });
  });

  it('keeps export available when the email app fails', async () => {
    setup({ fail: true });
    await open();
    fireEvent.click(optIn());
    fireEvent.click(draft());
    await screen.findByText('Could not open your email app.');
    click('Save JSON');
    await screen.findByText('Report saved.');
  });
});
