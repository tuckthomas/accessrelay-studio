// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { ProfileMenu } from './ProfileMenu';

afterEach(cleanup);
const actions = () => ({ openProfile: vi.fn(), openLibrary: vi.fn(), openConnection: vi.fn(), signOut: vi.fn(async () => {}) });

it('shows the Xbox picture, falls back to an icon and opens each destination', async () => {
  const props = actions();
  const { container } = render(<ProfileMenu {...props}
    account={{ signedIn: true, gamertag: 'Example', gamerscore: '1200', imageUrl: 'https://images-eds-ssl.xboxlive.com/image?url=abc' }} />);
  const trigger = screen.getByRole('button', { name: 'Xbox account: Example' });
  fireEvent.error(container.querySelector('img')!);
  expect(container.querySelector('img')).toBeNull();
  expect(trigger.querySelector('svg')).toBeTruthy();
  fireEvent.click(trigger);
  fireEvent.click(await screen.findByRole('menuitem', { name: 'View Xbox profile' }));
  expect(props.openProfile).toHaveBeenCalledOnce();
  fireEvent.click(trigger);
  fireEvent.click(await screen.findByRole('menuitem', { name: 'Library' }));
  expect(props.openLibrary).toHaveBeenCalledOnce();
});

it('signs out only after confirmation', async () => {
  const props = actions();
  render(<ProfileMenu {...props} account={{ signedIn: true }} />);
  fireEvent.click(screen.getByRole('button', { name: 'Xbox account' }));
  fireEvent.click(await screen.findByRole('menuitem', { name: 'Sign out' }));
  await screen.findByText('Sign out of Xbox?');
  expect(props.signOut).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole('button', { name: 'Sign out' }));
  await waitFor(() => expect(props.signOut).toHaveBeenCalledOnce());
});

it('offers only sign-in when no account is connected', async () => {
  const props = actions();
  render(<ProfileMenu {...props} account={{ signedIn: false }} />);
  fireEvent.click(screen.getByRole('button', { name: 'Xbox account: signed out' }));
  // Without layout, the test menu counts as detached and hides after its first position update.
  const items = await screen.findAllByRole('menuitem');
  expect(items.map(item => item.textContent)).toEqual(['Sign in to Xbox']);
  fireEvent.click(items[0]);
  expect(props.openConnection).toHaveBeenCalledOnce();
});
