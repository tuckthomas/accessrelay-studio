// @vitest-environment jsdom
import { useState } from 'react';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { previewState } from '../../api';
import { StreamOverlaySettings } from './StreamOverlaySettings';

afterEach(cleanup);

function setup() {
  const save = vi.fn(async (_action: string, next: any) => next);
  function Page() {
    const [value, setValue] = useState(previewState.settings.streamOverlay);
    return <StreamOverlaySettings value={value} command={async (action, args) => setValue(await save(action, args))} />;
  }
  render(<Page />);
  return save;
}

const box = (name: string) => screen.getByRole('checkbox', { name }) as HTMLInputElement;
async function toggle(name: string) {
  fireEvent.click(box(name));
  await waitFor(() => expect(box(name).closest('[aria-busy="true"]')).toBeNull());
}

it('keeps keyboard focus and carries rapid selections through a pending save', async () => {
  const save = setup();
  const first = box('Round-trip time');
  first.focus();
  fireEvent.click(first);
  expect(first.disabled).toBe(false);
  expect(document.activeElement).toBe(first);
  await toggle('Decoder');
  expect(save).toHaveBeenLastCalledWith('streamOverlaySet', expect.objectContaining({ roundTrip: false, decoder: true }));
  expect(first.checked).toBe(false);
  expect(box('Decoder').checked).toBe(true);
});

it('lets each statistic be selected independently and hides the empty panel', async () => {
  const save = setup();
  const choices = screen.getAllByRole('group').flatMap(group => within(group).getAllByRole('checkbox')) as HTMLInputElement[];
  expect(choices).toHaveLength(12);
  for (const choice of choices.filter(item => item.checked))
    await toggle(choice.labels![0].textContent!);
  expect(screen.queryByText('Preview with sample readings')).toBeNull();
  expect(screen.getByText('Select a statistic to display the overlay.')).toBeTruthy();
  await toggle('Frame rate');
  expect(screen.getByText('60.0').parentElement?.textContent).toBe('60.0 FPS');
  expect(screen.getByText('60.0').closest('.stream-stat-strip')?.childElementCount).toBe(1);
  await toggle('Decode latency');
  expect(screen.getByText('60.0').closest('.stream-stat-strip')?.childElementCount).toBe(2);
  expect(save).toHaveBeenLastCalledWith('streamOverlaySet', expect.objectContaining({ fps: true, decode: true, roundTrip: false }));
});

it('preserves selections while hidden and keeps the saved selection on failure', async () => {
  const save = setup();
  const label = 'Show network and stream statistics';
  await toggle(label);
  expect(screen.queryByText('60.0')).toBeNull();
  await toggle('Decoder');
  await toggle(label);
  expect(screen.getByText('D3D12 hardware')).toBeTruthy();
  save.mockRejectedValueOnce(new Error('Save failed'));
  await toggle('Frame rate');
  expect(box('Frame rate').checked).toBe(true);
  expect(screen.getByText('60.0')).toBeTruthy();
});
