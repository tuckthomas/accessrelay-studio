// @vitest-environment jsdom
import { useState } from 'react';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import type { RecordingFoldersState, RecordingMove } from '../hooks/useRecordingFolders';
import { SettingsPage, type SettingsTab } from './SettingsPage';

const host = vi.hoisted(() => ({ command: vi.fn(), listeners: new Set<(event: any) => void>() }));
vi.mock('../api', () => ({ isDesignPreview: false, previewState: {}, desktop: { command: host.command,
  subscribe: (listener: (event: any) => void) => { host.listeners.add(listener); return () => host.listeners.delete(listener); } } }));

let folders: RecordingFoldersState;
const move = (value: Partial<RecordingMove>): RecordingMove => ({ id: 'diagnostic-1', kind: 'diagnostics', startedUtc: '2026-12-23T02:00:00Z', title: 'Game', source: 'XBOX',
  seconds: 0, state: 'waiting', message: '', target: '', onThisPc: true, bytes: 2e9, copied: 0, ...value });
const diagnostics = { folder: 'C:\\Diagnostics', freeBytes: 5e10, totalBytes: 2e9, recordings: [{ id: 'diagnostic-1', startedUtc: '2026-12-23T02:00:00Z', shots: 6, bytes: 2e9, recording: false }] };
const changed = async (next: Partial<RecordingFoldersState>) => { folders = { ...folders, ...next }; await act(async () => { host.listeners.forEach(listener => listener({ type: 'recordingsChanged' })); }); };

beforeEach(() => {
  folders = { hold: null, folders: { recordings: null, diagnostics: null }, moves: [] };
  host.command.mockReset();
  host.command.mockImplementation(async (method: string, args: any) => {
    if (method === 'app.recordings.folder') folders = { ...folders, folders: { ...folders.folders, [args.kind]: `R:\\${args.kind}` } };
    if (method === 'app.recordings.folderClear') folders = { ...folders, folders: { ...folders.folders, [args.kind]: null } };
    if (method.startsWith('app.recordings.')) return structuredClone(folders);
    if (method === 'vision.gameRecordList') return { folder: 'D:\\Games', freeBytes: 1.05e11, reservedBytes: 5e9, totalBytes: 0, recordings: [] };
    if (method === 'vision.diagnosticFolder') return { ...diagnostics, folder: 'E:\\Clips', recordings: [] };
    return method === 'vision.diagnosticList' ? diagnostics : null;
  });
});
afterEach(cleanup);

function Page({ command = vi.fn(async () => null) }: { command?: any }) {
  const [tab, setTab] = useState<SettingsTab>('general');
  return <SettingsPage state={{ version: 'test', studioUpdate: { phase: 'current', message: 'Studio is up to date.' } }} command={command} tab={tab} onTab={setTab} />;
}
const open = async (name: string) => { await act(async () => { fireEvent.click(screen.getByRole('tab', { name })); }); };

test('keeps every earlier setting, grouped into tabs', async () => {
  await act(async () => { render(<Page />); });
  for (const [tab, headings] of [
    ['General', ['Switch and controller navigation', 'Your saved work']],
    ['Devices', ['Virtual devices', 'Direct Xbox Remote Play']],
    ['Recording', ['Record to', 'Move finished recordings']],
    ['Diagnostics', ['Record to', 'Move finished diagnostics', 'Diagnostic recordings', 'Diagnostic reports']],
    ['Assistant', ['Assistant access']],
    ['Updates and about', ['Studio updates', 'About this Studio']],
  ] as const) {
    await open(tab);
    for (const name of headings) expect(await screen.findByRole('heading', { name }), `${tab}: ${name}`).toBeTruthy();
  }
});

test('recordings and diagnostics each have their own folder', async () => {
  await act(async () => { render(<Page />); });
  await open('Recording');
  expect(screen.getByText('Nowhere. They stay on this PC.')).toBeTruthy();
  await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Choose folder…' })); });
  expect(screen.getByText('R:\\recordings')).toBeTruthy();
  await open('Diagnostics');
  expect(await screen.findByText('Nowhere. They stay on this PC.')).toBeTruthy();
  await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Choose folder…' })); });
  expect(screen.getByText('R:\\diagnostics')).toBeTruthy();
  await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Stop moving diagnostics' })); });
  await open('Recording');
  expect(await screen.findByText('R:\\recordings')).toBeTruthy();
});

test('the folder on this PC can be changed for recordings and for diagnostics', async () => {
  await act(async () => { render(<Page />); });
  await open('Recording');
  await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Change folder…' })); });
  expect(host.command).toHaveBeenCalledWith('vision.gameRecordFolder');
  await open('Diagnostics');
  expect(await screen.findByText('C:\\Diagnostics')).toBeTruthy();
  await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Change folder…' })); });
  expect(host.command).toHaveBeenCalledWith('vision.diagnosticFolder', undefined);
  expect(screen.getByText('E:\\Clips')).toBeTruthy();
});

test('shows each move, and keeps a recording that is only in the chosen folder', async () => {
  folders = { hold: 'Waiting until you stop playing.', folders: { recordings: null, diagnostics: 'R:\\diagnostics' }, moves: [move({ state: 'copying', copied: 1e9 }),
    move({ id: 'diagnostic-0', startedUtc: '2026-12-21T02:00:00Z', state: 'moved', onThisPc: false, target: 'R:\\old' })] };
  await act(async () => { render(<Page />); });
  await open('Diagnostics');
  const table = await screen.findByRole('table', { name: 'Diagnostic recordings' });
  expect(within(table).getByText('Paused at 50%. Waiting until you stop playing.')).toBeTruthy();
  expect(within(table).getByText('Moved')).toBeTruthy();
  fireEvent.click(within(table).getByRole('button', { name: /Stop moving/ }));
  await waitFor(() => expect(host.command).toHaveBeenCalledWith('app.recordings.moveStop', { id: 'diagnostic-1' }));
  fireEvent.click(within(table).getByRole('button', { name: /Open the moved recording/ }));
  await waitFor(() => expect(host.command).toHaveBeenCalledWith('app.recordings.open', { id: 'diagnostic-0' }));
  await changed({ hold: null, moves: [move({ state: 'failed', message: 'The drive is full.' })] });
  expect(within(table).getByText('The drive is full.')).toBeTruthy();
  fireEvent.click(within(table).getByRole('button', { name: /^Move the recording/ }));
  await waitFor(() => expect(host.command).toHaveBeenCalledWith('app.recordings.move', { id: 'diagnostic-1', kind: 'diagnostics' }));
});

test('the Change Log shows each release, and marks the installed one', async () => {
  const log = { version: '1.9.0-beta.63', local: false, build: null, unreleased: [] as { date: string; text: string }[], releases: [
    { version: '1.9.0-beta.63', date: '2026-12-23', notes: 'Intro with **bold** text\nand a [guide](https://example.com).\n\n## Changes\n\n- One `code`\n  continued\n- Two' },
    { version: '1.9.0-beta.62', date: '2026-12-22', notes: 'Older.' }] };
  const fetcher = vi.fn().mockRejectedValueOnce(new Error('offline')).mockResolvedValue({ ok: true, json: async () => log });
  vi.stubGlobal('fetch', fetcher);
  try {
    await act(async () => { render(<Page />); });
    await open('Updates and about');
    const button = screen.getByRole('button', { name: 'Change Log' });
    expect(fetcher).not.toHaveBeenCalled();
    fireEvent.click(button);
    expect(await screen.findByText(/Could not open the Change Log/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Close' }));
    fireEvent.click(button);
    const dialog = await screen.findByRole('dialog', { name: 'Change Log' });
    expect(await within(dialog).findByText('1.9.0-beta.63')).toBeTruthy();
    expect(within(dialog).queryByText(/GitHub/)).toBeNull();
    expect([...dialog.querySelectorAll('.ui-disclosure-title')].map(item => item.textContent)).toEqual(['1.9.0-beta.63', '1.9.0-beta.62']);
    expect(within(dialog).getAllByText(/Installed/)).toHaveLength(1);
    expect(within(dialog).getByText('bold').tagName).toBe('STRONG');
    expect(within(dialog).getByText(/and a guide\./).textContent).toBe('Intro with bold text and a guide.');
    expect(within(dialog).getByText('Changes').tagName).toBe('H3');
    expect(within(dialog).getByText('code').closest('li')!.textContent).toBe('One code continued');
    expect(dialog.querySelector('a')).toBeNull();
  } finally { vi.unstubAllGlobals(); }
});

test('a local build says what it was built from, what GitHub has beyond it, and when it cannot tell', async () => {
  const log = { version: '1.9.0-beta.63', local: true, build: { commit: '7b65c75aa' + 'c'.repeat(31), date: '2026-12-23T22:52:42Z', edited: true },
    unreleased: [{ date: '2026-12-23', text: 'Add a thing' }], releases: [{ version: '1.9.0-beta.63', date: '2026-12-23', notes: 'Notes.' }] };
  vi.stubGlobal('fetch', vi.fn(async () => ({ ok: true, json: async () => log })));
  const command = vi.fn().mockRejectedValueOnce(new Error('offline')).mockResolvedValueOnce({ state: 'unknown', missing: [] })
    .mockResolvedValueOnce({ state: 'behind', missing: ['Add a bell', 'Color a button'] }).mockResolvedValue({ state: 'current', missing: [] });
  try {
    await act(async () => { render(<Page command={command} />); });
    await open('Updates and about');
    expect(command).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: 'Change Log' }));
    const dialog = await screen.findByRole('dialog', { name: 'Change Log' });
    for (let i = 0; i < 2; i++) {
      expect(await within(dialog).findByText('Could not check GitHub')).toBeTruthy();
      expect(within(dialog).queryByText(/every app change/)).toBeNull();
      await act(async () => { fireEvent.click(within(dialog).getByRole('button', { name: 'Check again' })); });
    }
    expect(within(dialog).getByText('7b65c75aa')).toBeTruthy();
    expect(within(dialog).getByText(/edits that were not committed/)).toBeTruthy();
    expect(within(dialog).getByText('This build is out of date')).toBeTruthy();
    expect(within(dialog).getByText(/GitHub has 2 newer changes/)).toBeTruthy();
    expect([...dialog.querySelectorAll('.ui-disclosure-title')].map(item => item.textContent)).toEqual(['Missing from this build', 'In this build, not released yet', '1.9.0-beta.63']);
    expect(within(dialog).getByText('Color a button')).toBeTruthy();
    expect(within(dialog).queryByText(/Installed/)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Close' }));
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Change Log' })); });
    expect(await screen.findByText(/every app change/)).toBeTruthy();
    expect(command).toHaveBeenCalledTimes(4);
  } finally { vi.unstubAllGlobals(); }
});
