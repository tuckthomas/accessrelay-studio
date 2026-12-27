// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { LibraryPage } from './LibraryPage';

afterEach(cleanup);
const games = [
  { id: '1', name: 'Example Racer', installed: true, canStart: true },
  { id: '2', name: 'Old Disc', installed: true, canStart: false },
  { id: '3', name: 'Played Once', installed: false, canStart: false }
];
const host = (result: any, library: any = { signedIn: true, installedKnown: true, games }) =>
  vi.fn(async (action: string, _args?: any) => action === 'libraryLoad' ? library : result);
const racing = { id: 'pc-1', name: 'Space Trip', store: null, program: 'SpaceTrip.exe' };
const pc = (library: any = { folders: [], games: [] }) => vi.fn(async (action: string, _args?: any): Promise<any> => action === 'load' ? library : null);

it('renders both preloaded lists immediately, keeps them across snapshots and refreshes on demand', async () => {
  const command = host(null, { signedIn: true, installedKnown: true, games: [games[1]] });
  const pcCommand = pc();
  const props = { command, pcCommand, openCapture: vi.fn() };
  const initial = { xbox: { signedIn: true, installedKnown: true, games: [games[0]] }, pc: { folders: [], games: [racing] } };
  const view = render(<LibraryPage {...props} initial={initial} />);
  screen.getByRole('heading', { name: 'Example Racer' });
  screen.getByRole('heading', { name: 'Space Trip' });
  expect(screen.queryByText(/Loading your Xbox games|Looking for PC games/)).toBeNull();
  view.rerender(<LibraryPage {...props} initial={null} />);
  expect(command).not.toHaveBeenCalled();
  expect(pcCommand).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole('button', { name: 'Refresh' }));
  await screen.findByRole('heading', { name: 'Old Disc' });
  expect(command).toHaveBeenCalledWith('libraryLoad', { refresh: true });
  expect(pcCommand).toHaveBeenCalledWith('load', { refresh: true });
  expect(screen.queryByRole('heading', { name: 'Space Trip' })).toBeNull();
  expect(screen.queryByRole('heading', { name: 'Example Racer' })).toBeNull();
});

it('keeps PC games available while waiting for the Xbox startup request', async () => {
  let finish!: (result: unknown) => void;
  const command = vi.fn(() => new Promise(resolve => { finish = resolve; }));
  const pcCommand = pc();
  render(<LibraryPage command={command} pcCommand={pcCommand} openCapture={vi.fn()}
    initial={{ xbox: null, pc: { folders: [], games: [racing] } }} />);
  screen.getByRole('heading', { name: 'Space Trip' });
  expect(screen.getByRole('status').textContent).toContain('Loading your Xbox games');
  expect(pcCommand).not.toHaveBeenCalled();
  expect(command).toHaveBeenCalledWith('libraryLoad', { refresh: false });
  finish({ signedIn: true, installedKnown: true, games });
  await screen.findByRole('heading', { name: 'Example Racer' });
  expect(command).toHaveBeenCalledTimes(1);
});

it('shows installed games first and lists the rest without a start button', async () => {
  const command = host(null);
  render(<LibraryPage pcCommand={pc()} command={command} openCapture={vi.fn()} />);
  await screen.findByRole('heading', { name: 'Example Racer' });
  expect(command).toHaveBeenCalledWith('libraryLoad', { refresh: false });
  expect(screen.queryByRole('heading', { name: 'Played Once' })).toBeNull();
  fireEvent.click(screen.getByRole('checkbox', { name: /Hide Xbox games/ }));
  screen.getByRole('heading', { name: 'Played Once' });
  screen.getByText('Not installed');
  expect(screen.queryByRole('button', { name: /Played Once/ })).toBeNull();
  screen.getByRole('button', { name: 'Open player for Old Disc' });
  fireEvent.change(screen.getByLabelText('Search'), { target: { value: 'racer' } });
  expect(screen.queryByRole('heading', { name: 'Old Disc' })).toBeNull();
  expect(command.mock.calls.some(([action]) => action === 'libraryPlay')).toBe(false);
});

it('asks before replacing a running game and starts only after confirmation', async () => {
  const command = vi.fn(async (action: string, args?: any) => action === 'libraryLoad' ? { signedIn: true, installedKnown: true, games }
    : args.replace ? { result: 'started' } : { result: 'confirm', running: 'Other Game' });
  render(<LibraryPage pcCommand={pc()} command={command} openCapture={vi.fn()} />);
  fireEvent.click(await screen.findByRole('button', { name: 'Play Example Racer' }));
  await screen.findByText(/Other Game is running/);
  expect(command).not.toHaveBeenCalledWith('libraryPlay', { id: '1', replace: true });
  fireEvent.click(screen.getByRole('button', { name: 'Start game' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('libraryPlay', { id: '1', replace: true }));
  await screen.findByText('Example Racer is running.');
});

it('explains a refused start and leaves manual start available', async () => {
  render(<LibraryPage pcCommand={pc()} command={host({ result: 'refused' })} openCapture={vi.fn()} />);
  fireEvent.click(await screen.findByRole('button', { name: 'Play Example Racer' }));
  await screen.findByText(/did not start the game.*Start Example Racer on your Xbox/);
});

it('says when installed games are unknown and offers the player for every game', async () => {
  const unknown = games.map(game => ({ ...game, installed: null, canStart: false }));
  render(<LibraryPage pcCommand={pc()} command={host(null, { signedIn: true, installedKnown: false, games: unknown })} openCapture={vi.fn()} />);
  await screen.findByText(/could not check which Xbox games are installed/);
  expect(screen.getAllByRole('button', { name: /^Open player for/ })).toHaveLength(3);
  expect(screen.queryByRole('checkbox')).toBeNull();
});

it('sends a signed-out person to Capture and recovers from a failed load', async () => {
  const openCapture = vi.fn();
  const { unmount } = render(<LibraryPage pcCommand={pc()} command={host(null, { signedIn: false })} openCapture={openCapture} />);
  fireEvent.click(await screen.findByRole('button', { name: 'Sign in to Xbox' }));
  expect(openCapture).toHaveBeenCalled();
  unmount();
  let fail = true;
  const command = vi.fn(async () => { if (fail) throw new Error('Xbox did not return your games.'); return { signedIn: true, installedKnown: true, games }; });
  render(<LibraryPage pcCommand={pc()} command={command} openCapture={openCapture} />);
  await screen.findByText('Xbox did not return your games.');
  fail = false;
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }));
  await screen.findByRole('heading', { name: 'Example Racer' });
});

it('switches between platforms and starts a PC game by its ID only', async () => {
  const pcCommand = pc({ folders: [{ path: 'D:\\Games', available: true, games: 1 }], games: [racing] });
  const command = host(null);
  render(<LibraryPage command={command} pcCommand={pcCommand} openCapture={vi.fn()} />);
  await screen.findByRole('heading', { name: 'Space Trip' });
  await screen.findByRole('heading', { name: 'Example Racer' });
  fireEvent.click(screen.getByRole('tab', { name: /^Xbox/ }));
  expect(screen.queryByRole('heading', { name: 'Space Trip' })).toBeNull();
  fireEvent.click(screen.getByRole('tab', { name: /^PC/ }));
  expect(screen.queryByRole('heading', { name: 'Example Racer' })).toBeNull();
  screen.getByTitle('Starts SpaceTrip.exe');
  screen.getByRole('img', { name: 'PC' });
  fireEvent.click(screen.getByRole('button', { name: 'Play Space Trip on this PC' }));
  await waitFor(() => expect(pcCommand).toHaveBeenCalledWith('play', { id: 'pc-1' }));
  await screen.findByText(/choose its window in Capture/);
  expect(command.mock.calls.some(([action]) => action === 'libraryPlay')).toBe(false);
  fireEvent.click(screen.getByRole('tab', { name: /^All/ }));
  screen.getByRole('heading', { name: 'Example Racer' });
  screen.getByRole('heading', { name: 'Space Trip' });
});

it('shows PC games while signed out and manages folders', async () => {
  let library: any = { folders: [], games: [] };
  const pcCommand = vi.fn(async (action: string, args?: any) => {
    if (action === 'folderAdd') library = { folders: [{ path: 'D:\\Games', available: true, games: 1 }], games: [racing] };
    if (action === 'folderRemove' && args.path === 'D:\\Games') library = { folders: [], games: [] };
    return library;
  });
  render(<LibraryPage command={host(null, { signedIn: false })} pcCommand={pcCommand} openCapture={vi.fn()} />);
  await screen.findByRole('heading', { name: 'Add games to your library' });
  fireEvent.click(screen.getAllByRole('button', { name: 'Game folders' })[0]);
  fireEvent.click(screen.getByRole('button', { name: 'Add folder' }));
  await screen.findByText('1 game');
  expect(document.querySelector('.library-grid')?.textContent).toContain('Space Trip');
  fireEvent.click(screen.getByRole('button', { name: 'Remove D:\\Games' }));
  await screen.findByText('No folders added yet.');
  expect(document.querySelector('.library-grid')).toBeNull();
});
