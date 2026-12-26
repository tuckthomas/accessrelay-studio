import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { installButtonSounds, useAppSounds } from './buttonSounds';
import { Button } from './ui';

function Controls() {
  const { muted, toggleSounds } = useAppSounds();
  return <><Button onClick={toggleSounds}>{muted ? 'Unmute' : 'Mute'}</Button>
    <Button><span>Press</span></Button><Button disabled>Disabled</Button></>;
}

afterEach(() => { cleanup(); localStorage.removeItem('accessrelay.soundsMuted'); });

it('pairs press and release across targets and ignores cancelled releases and disabled buttons', () => {
  render(<Controls />);
  const sound = vi.fn();
  const stop = installButtonSounds(sound);
  try {
    const target = screen.getByText('Press');
    fireEvent.pointerDown(screen.getByText('Disabled'), { button: 0 });
    fireEvent.pointerDown(target, { button: 0 });
    fireEvent.pointerUp(document.body);
    fireEvent.click(target, { detail: 1 });
    fireEvent.pointerDown(target, { button: 0 });
    fireEvent.pointerCancel(target);
    fireEvent.pointerUp(target);
    expect(sound.mock.calls).toEqual([[false], [true], [false]]);
  } finally { stop(); }
});

it('persists mute and plays one pair for a keyboard press including its click', () => {
  const view = render(<Controls />);
  fireEvent.click(screen.getByText('Mute'));
  view.unmount();
  render(<Controls />);
  const sound = vi.fn();
  const stop = installButtonSounds(sound);
  try {
    fireEvent.click(screen.getByText('Press'));
    fireEvent.click(screen.getByText('Unmute'));
    expect(sound).not.toHaveBeenCalled();
    const target = screen.getByText('Press');
    fireEvent.keyDown(target, { key: 'Enter' });
    fireEvent.keyDown(target, { key: 'Enter', repeat: true });
    fireEvent.click(target);
    fireEvent.keyUp(target, { key: 'Enter' });
    expect(sound.mock.calls).toEqual([[false], [true]]);
  } finally { stop(); }
});
