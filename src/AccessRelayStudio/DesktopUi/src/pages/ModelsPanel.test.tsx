import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { MarketplaceWorkspace } from './MarketplacePage';
import { ModelsPanel } from './ModelsPanel';

const good = { level: 'good', reason: 'Fits this GPU.' };
const model = { id: 'small', name: 'Small voice', summary: 'A voice model.', purpose: 'Live voice', license: 'MIT', repository: 'maker/small', file: 'small.gguf',
  bytes: 342_368_032, installed: false, removable: false, testable: false, fit: good, speed: null };
const loaded = { hardware: { gpuName: 'Test GPU', gpuBytes: 8 * 2 ** 30, memoryBytes: 16 * 2 ** 30, freeDiskBytes: 100 * 2 ** 30 }, job: null, models: [
  model, { ...model, id: 'large', name: 'Large voice', fit: { level: 'no', reason: 'Needs about 12 GB of video memory.' } },
  { ...model, id: 'ready', name: 'Ready voice', installed: true, removable: true, testable: true }] };
const results = { more: false, results: [
  { id: 'other/tts', downloads: 9000, license: '', gated: false, mayRun: false },
  { id: 'maker/meanvc2', downloads: 12, license: 'apache-2.0', gated: false, mayRun: true }] };
const files = { model: results.results[1], truncated: false, files: [
  { id: 'shared-1', name: 'shared', file: 'a/shared.gguf', bytes: 1e8, runnable: true, installed: false, fit: good },
  { id: 'a/x.gguf', name: 'x.gguf', file: 'a/x.gguf', bytes: 1e8, runnable: false }] };
const host = (answers: Record<string, any> = {}) => vi.fn(async (action: string, _args?: any) => {
  const answer = action in answers ? answers[action] : action === 'search' ? results : action === 'files' ? files : loaded;
  if (answer instanceof Error) throw answer;
  return typeof answer === 'function' ? answer() : answer;
});
afterEach(() => { cleanup(); vi.useRealTimers(); });

it('shows this PC, explains why a model does not fit, and only installs after a choice', async () => {
  const command = host();
  render(<ModelsPanel command={command} />);
  await screen.findByText(/Test GPU with 8 GB of video memory/);
  expect(screen.getByRole('button', { name: 'Install Large voice' })).toHaveProperty('disabled', true);
  expect(screen.getByText('Needs about 12 GB of video memory.')).toBeTruthy();
  expect(command.mock.calls.map(call => call[0]).sort()).toEqual(['load', 'search']);
  fireEvent.click(screen.getByRole('checkbox', { name: 'Recommended for this PC' }));
  expect(screen.queryByText('Large voice')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Install Small voice' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', { id: 'small' }));
});

it('follows a download, allows cancelling and stops asking when it ends', async () => {
  vi.useFakeTimers({ shouldAdvanceTime: true });
  const job = { id: 'small', name: 'Small voice', stage: 'model', bytes: 171_184_016, total: 342_368_032, running: true };
  let current: any = { ...loaded, job };
  const command = host({ load: () => current });
  render(<ModelsPanel command={command} />);
  expect((await screen.findByRole('meter')).getAttribute('aria-valuenow')).toBe('171184016');
  expect(screen.getByRole('button', { name: 'Install Small voice' })).toHaveProperty('disabled', true);
  fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
  expect(command).toHaveBeenCalledWith('cancel', undefined);
  current = { ...loaded, job: { ...job, running: false, error: 'The download stopped.' } };
  await vi.advanceTimersByTimeAsync(1100);
  await screen.findByText('The download stopped.');
  const count = command.mock.calls.length;
  await vi.advanceTimersByTimeAsync(5000);
  expect(command.mock.calls.length).toBe(count);
});

it('separates models Studio may run and installs only a checked file', async () => {
  const command = host();
  render(<ModelsPanel command={command} />);
  const list = within(await screen.findByRole('list'));
  expect(list.getAllByRole('heading').map(item => item.textContent)).toEqual(['maker/meanvc2', 'other/tts']);
  expect(screen.getByText('Studio can’t run this yet')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Check files in other/tts' })).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Check files in maker/meanvc2' }));
  const dialog = within(await screen.findByRole('dialog', { hidden: true }));
  await dialog.findByText('Studio can’t run this file.');
  expect(dialog.getByText(/AccessRelay hasn’t checked this upload/)).toBeTruthy();
  fireEvent.click(dialog.getByRole('button', { name: 'Install shared', hidden: true }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', { site: 'huggingface', id: 'shared-1' }));
});

it('keeps installed models usable when Hugging Face is unreachable, and confirms removal', async () => {
  const command = host({ search: new Error('Studio couldn’t reach Hugging Face.') });
  render(<ModelsPanel command={command} openVoice={() => {}} />);
  await screen.findByText('Studio couldn’t reach Hugging Face.');
  fireEvent.click(await screen.findByRole('button', { name: 'Test speed of Ready voice' }));
  expect(command).toHaveBeenCalledWith('test', { id: 'ready' });
  fireEvent.click(screen.getByRole('button', { name: 'Remove Ready voice' }));
  expect(command).not.toHaveBeenCalledWith('remove', expect.anything());
  fireEvent.click(within(screen.getByRole('dialog', { hidden: true })).getByRole('button', { name: 'Remove', hidden: true }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('remove', { id: 'ready' }));
});

it('opens Marketplace on games and add-ons, with models one tab away', async () => {
  const command = host();
  render(<MarketplaceWorkspace state={{ loaded: true, entries: [] }} command={vi.fn()} modelCommand={command} />);
  expect(screen.getByRole('tab', { name: 'Games & add-ons' }).getAttribute('aria-selected')).toBe('true');
  expect(command).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole('tab', { name: 'AI models' }));
  await screen.findByRole('button', { name: 'Install Small voice' });
});

it('searches, checks and installs from ModelScope once it is chosen', async () => {
  const command = host({ load: { ...loaded, models: [{ ...model, site: 'modelscope' }] } });
  render(<ModelsPanel command={command} />);
  await screen.findByRole('button', { name: 'Source of Small voice on ModelScope' });
  fireEvent.click(screen.getByRole('combobox', { name: 'Website' }));
  fireEvent.click(await screen.findByRole('option', { name: 'ModelScope' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('search', { site: 'modelscope', category: 'voice', query: '', limit: 30 }));
  expect(screen.getByRole('searchbox', { name: 'Search ModelScope' })).toBeTruthy();
  fireEvent.click(await screen.findByRole('button', { name: 'Source of other/tts on ModelScope' }));
  expect(command).toHaveBeenCalledWith('sourceOpen', { site: 'modelscope', repository: 'other/tts' });
  fireEvent.click(screen.getByRole('button', { name: 'Check files in maker/meanvc2' }));
  expect(command).toHaveBeenCalledWith('files', { site: 'modelscope', repository: 'maker/meanvc2' });
  const dialog = within(await screen.findByRole('dialog', { hidden: true }));
  fireEvent.click(await dialog.findByRole('button', { name: 'Install shared', hidden: true }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', { site: 'modelscope', id: 'shared-1' }));
});
