import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, it } from 'vitest';
import { GamePluginProvider, useGamePluginError, useGamePluginRetry } from './registry';

afterEach(cleanup);

function Reader() {
  const error = useGamePluginError('demo');
  const retry = useGamePluginRetry('demo');
  return error ? <button onClick={retry}>{error}</button> : <span>Idle</span>;
}

const descriptor = { id: 'demo', packageId: 'demo-pack', version: '1.0.0', uiModule: 'https://invalid.test/plugins/entry.js' };

it('loads only the selected descriptor and drops stale failures after leaving the game', async () => {
  const view = (requested?: string, version = '1.0.0') =>
    <GamePluginProvider descriptors={[{ ...descriptor, version }]} requested={requested}><Reader /></GamePluginProvider>;
  const { rerender } = render(view());
  expect(screen.getByText('Idle')).toBeTruthy();
  rerender(view('demo'));
  const error = /checked, installed Studio resource/;
  fireEvent.click(await screen.findByRole('button', { name: error }));
  await screen.findByRole('button', { name: error });
  rerender(view('demo', '2.0.0'));
  expect(screen.getByText('Idle')).toBeTruthy();
  rerender(view('different'));
  await Promise.resolve();
  expect(screen.queryByRole('button')).toBeNull();
});
