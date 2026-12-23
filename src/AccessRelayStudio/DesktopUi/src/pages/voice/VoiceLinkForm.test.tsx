// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { VoiceLinkForm } from './VoiceLinkForm';

afterEach(cleanup);
const link = 'https://youtu.be/dQw4w9WgXcQ';
const input = () => screen.getByRole('textbox', { name: 'Or paste a YouTube link' }) as HTMLInputElement;
const button = (name: string) => screen.getByRole('button', { name }) as HTMLButtonElement;
function show(run = vi.fn().mockResolvedValue({ added: true }), installed = true, blocked = false) {
  render(<VoiceLinkForm action="datasetLink" links={{ installed, downloadMegabytes: 68 }} busy="" blocked={blocked} run={run} />);
  return run;
}

describe('getting audio from a YouTube link', () => {
  it('sends the link and clears it once the audio is added', async () => {
    const run = show();
    expect(button('Get audio').disabled).toBe(true);
    fireEvent.change(input(), { target: { value: link } });
    fireEvent.click(button('Get audio'));
    expect(run).toHaveBeenCalledExactlyOnceWith('datasetLink', { url: link });
    await waitFor(() => expect(input().value).toBe(''));
  });

  it('keeps the link after a failure or a cancel, and accepts Enter', async () => {
    const run = show(vi.fn().mockResolvedValue(undefined));
    fireEvent.change(input(), { target: { value: link } });
    fireEvent.keyDown(input(), { key: 'Enter' });
    await waitFor(() => expect(run).toHaveBeenCalledOnce());
    expect(input().value).toBe(link);
  });

  it('asks before downloading the tools, and does nothing until they are there', () => {
    const run = show(undefined, false);
    fireEvent.change(input(), { target: { value: link } });
    fireEvent.keyDown(input(), { key: 'Enter' });
    expect(button('Get audio').disabled).toBe(true);
    fireEvent.click(button('Download tools'));
    expect(run).toHaveBeenCalledExactlyOnceWith('linkInstall');
  });

  it('waits while another voice operation runs', () => {
    show(undefined, true, true);
    expect(input().disabled).toBe(true);
    expect(button('Get audio').disabled).toBe(true);
  });
});
