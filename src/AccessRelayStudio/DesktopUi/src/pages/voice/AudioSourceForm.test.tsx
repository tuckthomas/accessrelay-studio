// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { AudioSourceForms, type AudioSource } from './AudioSourceForm';

afterEach(cleanup);
const example: AudioSource = { id: 'example-audio', form: { label: 'Or enter an example', placeholder: 'example', hint: 'Use your own.' }, setup: null };
const input = () => screen.getByRole('textbox', { name: 'Or enter an example' }) as HTMLInputElement;
const button = (name: string) => screen.getByRole('button', { name }) as HTMLButtonElement;
function show(sources: AudioSource[] | undefined = [example], run = vi.fn().mockResolvedValue({ added: true }), blocked = false) {
  const { container } = render(<AudioSourceForms action="datasetFetch" sources={sources} busy="" blocked={blocked} run={run} />);
  return { run, container };
}

describe('getting audio from an installed add-on', () => {
  it('shows nothing when no add-on supplies audio', () => {
    expect(show([]).container.innerHTML).toBe('');
  });

  it('sends the input to its add-on and clears it once the audio is added', async () => {
    const { run } = show();
    expect(button('Get audio').disabled).toBe(true);
    fireEvent.change(input(), { target: { value: 'one' } });
    fireEvent.click(button('Get audio'));
    expect(run).toHaveBeenCalledExactlyOnceWith('datasetFetch', { source: 'example-audio', input: 'one' });
    await waitFor(() => expect(input().value).toBe(''));
  });

  it('keeps the input after a failure or a cancel, and accepts Enter', async () => {
    const { run } = show([example], vi.fn().mockResolvedValue(undefined));
    fireEvent.change(input(), { target: { value: 'one' } });
    fireEvent.keyDown(input(), { key: 'Enter' });
    await waitFor(() => expect(run).toHaveBeenCalledOnce());
    expect(input().value).toBe('one');
  });

  it('asks before setting the add-on up, and does nothing until it is ready', async () => {
    const { run } = show([{ ...example, setup: { title: 'Needs a download', details: '10 MB' } }]);
    fireEvent.change(input(), { target: { value: 'one' } });
    fireEvent.keyDown(input(), { key: 'Enter' });
    expect(button('Get audio').disabled).toBe(true);
    fireEvent.click(button('Set up'));
    await waitFor(() => expect(run).toHaveBeenCalledExactlyOnceWith('sourceSetUp', { source: 'example-audio' }));
  });

  it('keeps each add-on separate, and waits while another voice operation runs', () => {
    show([example, { ...example, id: 'other', form: { ...example.form, label: 'Other' } }], undefined, true);
    expect(screen.getAllByRole('textbox')).toHaveLength(2);
    expect(input().disabled).toBe(true);
  });
});
