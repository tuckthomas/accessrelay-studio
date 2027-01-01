import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { MarketplacePage } from './MarketplacePage';
import { ModelsPanel } from './ModelsPanel';

const good = { level: 'good', reason: 'Fits this GPU.' };
const model = { id: 'small', name: 'Small voice', summary: 'A voice model.', purpose: 'Live voice', license: 'MIT', repository: 'maker/small', file: 'small.gguf',
  bytes: 342_368_032, installed: false, removable: false, testable: false, fit: good, speed: null };
const loaded = { hardware: { gpuName: 'Test GPU', gpuBytes: 8 * 2 ** 30, memoryBytes: 16 * 2 ** 30, freeDiskBytes: 100 * 2 ** 30 }, families: [{ name: 'MeanVC2', purpose: 'Live voice' }, { name: 'New family', purpose: 'Live voice' }, { name: 'Talker', purpose: 'Text to speech' }], job: null, models: [
  model, { ...model, id: 'large', name: 'Large voice', fit: { level: 'no', reason: 'Needs about 12 GB of video memory.' } },
  { ...model, id: 'ready', name: 'Ready voice', installed: true, removable: true, testable: true }] };
const results = { more: false, results: [
  { id: 'other/tts', downloads: 9000, license: '', gated: false, support: { state: 'no', reason: 'Its files are in Safetensors format.' } },
  { id: 'maker/meanvc2', downloads: 12, license: 'apache-2.0', gated: false, support: { state: 'yes', reason: '' } }] };
const files = { model: results.results[1], truncated: false, files: [
  { id: 'shared-1', name: 'shared', file: 'a/shared.gguf', bytes: 1e8, installed: false, fit: good },
  { id: 'shared-2', name: 'x', file: 'a/x.gguf', bytes: 1e8, installed: false, fit: good }] };
const host = (answers: Record<string, any> = {}) => vi.fn(async (action: string, _args?: any) => {
  const answer = action in answers ? answers[action] : action === 'search' ? results : action === 'files' ? files
    : action === 'details' ? { details: _args.repositories.map((id: string) => ({ id, description: 'About ' + id, scan: { state: 'done', issues: [] } })) } : loaded;
  if (answer instanceof Error) throw answer;
  return typeof answer === 'function' ? answer(_args) : answer;
});
afterEach(() => { cleanup(); vi.useRealTimers(); });

it('shows this PC, explains why a model does not fit, and only installs after a choice', async () => {
  const command = host();
  render(<ModelsPanel command={command} />);
  await screen.findByText(/Test GPU with 8 GB of video memory/);
  expect(screen.getByRole('button', { name: 'Install Large voice' })).toHaveProperty('disabled', true);
  expect(screen.getByText('Needs about 12 GB of video memory.')).toBeTruthy();
  expect(new Set(command.mock.calls.map(call => call[0]))).toEqual(new Set(['load', 'search', 'details']));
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

it('says which models Studio can run, and why not, without opening them', async () => {
  const command = host();
  render(<ModelsPanel command={command} />);
  await screen.findByRole('heading', { name: 'maker/meanvc2' });
  const found = within(screen.getByRole('region', { name: 'Find more voice models' }));
  expect(found.getAllByRole('heading', { level: 3 }).map(item => item.textContent)).toEqual(['maker/meanvc2', 'other/tts']);
  expect(screen.getByText('Studio can run this.')).toBeTruthy();
  expect(screen.getByText('Studio can’t run this. Its files are in Safetensors format.')).toBeTruthy();
  expect(screen.getByText(/families: MeanVC2, New family\./)).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'See files in other/tts' })).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'See files in maker/meanvc2' }));
  const dialog = within(await screen.findByRole('dialog', { hidden: true }));
  expect(await dialog.findByText(/AccessRelay hasn’t checked this upload/)).toBeTruthy();
  fireEvent.click(await dialog.findByRole('button', { name: 'Install shared', hidden: true }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', { site: 'huggingface', id: 'shared-1' }));
});

it('says how long a voice clip each model wants', async () => {
  const wanted = '5 to 20 seconds recommended. The model uses up to 10 seconds of it.';
  const command = host({ load: { ...loaded, models: [{ ...model, clip: wanted }, { ...model, id: 'own', name: 'Own voice', clip: null }] },
    files: { ...files, files: [{ ...files.files[0], clip: '3 to 10 seconds recommended.' }] } });
  render(<ModelsPanel command={command} />);
  expect(await screen.findAllByText(/^Voice clip: /)).toHaveLength(1);
  expect(screen.getByText('Voice clip: ' + wanted)).toBeTruthy();
  fireEvent.click(await screen.findByRole('button', { name: 'See files in maker/meanvc2' }));
  expect(await screen.findByText('Voice clip: 3 to 10 seconds recommended.')).toBeTruthy();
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

it('lists voice models as a Marketplace category and searches websites only there', async () => {
  const command = host(), entry = { id: 'pulse', name: 'Pulse script', description: 'A script', author: 'Maker', version: '1.0.0', kind: 'script', license: '', tags: [], installed: false };
  render(<MarketplacePage state={{ loaded: true, entries: [entry] }} command={vi.fn()} modelCommand={command} />);
  await screen.findByRole('button', { name: 'Install Small voice' });
  expect(screen.getByRole('heading', { name: 'Pulse script' })).toBeTruthy();
  expect(command.mock.calls.some(call => call[0] === 'search')).toBe(false);
  const search = screen.getByRole('searchbox', { name: 'Search' });
  fireEvent.change(search, { target: { value: 'large' } });
  expect(screen.queryByRole('heading', { name: 'Small voice' })).toBeNull();
  expect(screen.getByRole('heading', { name: 'Large voice' })).toBeTruthy();
  expect(screen.queryByText('No matching add-ons')).toBeNull();
  fireEvent.click(screen.getByRole('button', { name: 'Find more voice models' }));
  await screen.findByRole('heading', { name: 'maker/meanvc2' });
  expect(screen.queryByRole('heading', { name: 'Pulse script' })).toBeNull();
  expect(screen.queryByRole('combobox', { name: 'Game' })).toBeNull();
  expect(screen.getByRole('button', { name: 'Install Small voice' })).toBeTruthy();
});

it('shows other voice downloads beside the models, with their own source and setup progress', async () => {
  const extra = { id: 'extra', name: 'Extra', purpose: 'Voice training', license: 'MIT', bytes: 2 ** 30, installedBytes: 3 * 2 ** 30, packaged: true, installed: false, removable: true, testable: false, fit: good };
  const command = host({ load: { ...loaded, models: [extra], job: { id: 'extra', name: 'Extra', stage: 'setup', bytes: 0, total: 0, running: true } } });
  render(<ModelsPanel command={command} />);
  await screen.findByText('Voice training · 1 GB (3 GB installed) · MIT');
  expect(screen.getByRole('heading', { name: 'Setting up Extra' })).toBeTruthy();
  expect(screen.queryByRole('meter')).toBeNull();
  expect(screen.getByRole('button', { name: 'Remove Extra' })).toBeTruthy();
  fireEvent.click(screen.getByRole('button', { name: 'Source of Extra' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('sourceOpen', { id: 'extra' }));
});

it('searches, checks and installs from ModelScope once it is chosen', async () => {
  const command = host({ load: { ...loaded, models: [{ ...model, site: 'modelscope' }] } });
  render(<ModelsPanel command={command} />);
  await screen.findByRole('button', { name: 'Source of Small voice on ModelScope' });
  fireEvent.click(screen.getByRole('combobox', { name: 'Website' }));
  fireEvent.click(await screen.findByRole('option', { name: 'ModelScope' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('search', { site: 'modelscope', category: 'voice', query: '', limit: 30, sort: 'downloads' }));
  expect(screen.getByRole('searchbox', { name: 'Search ModelScope' })).toBeTruthy();
  fireEvent.click(await screen.findByRole('button', { name: 'Source of other/tts on ModelScope' }));
  expect(command).toHaveBeenCalledWith('sourceOpen', { site: 'modelscope', repository: 'other/tts' });
  fireEvent.click(screen.getByRole('button', { name: 'See files in maker/meanvc2' }));
  expect(command).toHaveBeenCalledWith('files', { site: 'modelscope', repository: 'maker/meanvc2' });
  const dialog = within(await screen.findByRole('dialog', { hidden: true }));
  fireEvent.click(await dialog.findByRole('button', { name: 'Install shared', hidden: true }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', { site: 'modelscope', id: 'shared-1' }));
});

it('describes uploads and never shows a missing scan as a clean one', async () => {
  const scans: Record<string, any> = {
    'maker/small': { state: 'unfinished', issues: [] },
    'maker/meanvc2': { state: 'done', issues: [{ path: 'a/shared.gguf', level: 'unsafe' }, { path: 'b.pkl', level: 'unsafe' }, { path: 'c.pkl', level: 'unsafe' }, { path: 'd.py', level: 'caution' }] },
  };
  const command = host({ details: (args: any) => ({ details: args.repositories.filter((id: string) => scans[id]).map((id: string) => ({ id, description: '<b>About</b> ' + id, scan: scans[id] })) }) });
  render(<ModelsPanel command={command} />);
  await screen.findByText('<b>About</b> maker/meanvc2');
  expect(screen.getByText('Warning: Hugging Face’s scan marked 3 files as unsafe: shared.gguf, b.pkl and 1 more')).toBeTruthy();
  expect(screen.getAllByText('Not fully scanned by Hugging Face yet.')).toHaveLength(3);
  expect(screen.getByText('Studio couldn’t get a scan result.')).toBeTruthy();
  expect(screen.queryByText(/found no problems/)).toBeNull();

  fireEvent.click(screen.getByRole('button', { name: 'See files in maker/meanvc2' }));
  const dialog = within(await screen.findByRole('dialog', { name: 'maker/meanvc2', hidden: true }));
  await dialog.findByText('Warning: Hugging Face’s scan marked this file as unsafe.');
  expect(dialog.getByText('Hugging Face’s scan found no problems in this file.')).toBeTruthy();
  fireEvent.click(await dialog.findByRole('button', { name: 'Install shared', hidden: true }));
  expect(command).not.toHaveBeenCalledWith('install', expect.anything());
  fireEvent.click(await screen.findByRole('button', { name: 'Install anyway', hidden: true }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('install', { site: 'huggingface', id: 'shared-1' }));
});

it('says that ModelScope shares no scan results', async () => {
  const command = host({ load: { ...loaded, models: [{ ...model, site: 'modelscope' }] }, details: (args: any) => ({ details: args.repositories.map((id: string) => ({ id, scan: { state: 'none', issues: [] } })) }) });
  render(<ModelsPanel command={command} full={false} />);
  await screen.findByText('Not scanned. ModelScope doesn’t share scan results.');
});

it('finishes checking the results that a slow website left open', async () => {
  const waiting = { state: 'unknown', reason: 'Studio couldn’t check this model’s files.' };
  let answer: (value: any) => void = () => {};
  const command = host({ search: { more: false, results: [{ ...results.results[0], support: waiting }, { ...results.results[1], support: waiting }] },
    support: () => new Promise(resolve => { answer = resolve; }) });
  render(<ModelsPanel command={command} />);
  expect(await screen.findAllByText('Checking this model’s files…')).toHaveLength(2);
  expect(screen.queryByRole('button', { name: 'See files in maker/meanvc2' })).toBeNull();
  expect(command).toHaveBeenCalledWith('support', { site: 'huggingface', repositories: ['other/tts', 'maker/meanvc2'] });
  answer({ support: [{ id: 'maker/meanvc2', state: 'yes', reason: '' }] });
  await screen.findByRole('button', { name: 'See files in maker/meanvc2' });
  expect(screen.getByText('Studio couldn’t check this model’s files.')).toBeTruthy();
  expect(within(screen.getByRole('region', { name: 'Find more voice models' })).getAllByRole('heading', { level: 3 }).map(item => item.textContent)).toEqual(['maker/meanvc2', 'other/tts']);
});

const speech = { ...model, id: 'talk', name: 'Talker', purpose: 'Text to speech', published: '2026-04-02', original: true };
const headings = (region: string) => within(screen.getByRole('region', { name: region })).getAllByRole('heading', { level: 3 }).map(item => item.textContent);

it('gives text to speech models their own category and search', async () => {
  const command = host({ load: { ...loaded, models: [model, speech] } });
  render(<MarketplacePage state={{ loaded: true, entries: [] }} command={vi.fn()} modelCommand={command} />);
  await screen.findByRole('heading', { name: 'Talker' });
  expect(headings('Voice models')).toEqual(['Small voice']);
  expect(headings('Text to speech models')).toEqual(['Talker']);
  fireEvent.click(screen.getByRole('button', { name: 'Find more text to speech models' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('search', { site: 'huggingface', category: 'speech', query: '', limit: 30, sort: 'downloads' }));
  expect(screen.queryByRole('heading', { name: 'Small voice' })).toBeNull();
  expect(screen.queryByRole('combobox', { name: 'Model type' })).toBeNull();
  expect(screen.getByText(/families: Talker\./)).toBeTruthy();
  fireEvent.click(screen.getByRole('combobox', { name: 'Category' }));
  fireEvent.click(await screen.findByRole('option', { name: 'Voice models' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('search', { site: 'huggingface', category: 'voice', query: '', limit: 30, sort: 'downloads' }));
  expect(screen.queryByRole('heading', { name: 'Talker' })).toBeNull();
});

it('shows whose date it is, sorts by it, and keeps the order of a website sorted by date', async () => {
  const models = [{ ...speech, id: 'none', name: 'Undated', published: null, packaged: true }, speech, { ...speech, id: 'new', name: 'Newer', published: '2026-10-19' },
    { ...speech, id: 'shared', name: 'Shared', published: null, original: false }];
  const command = host({ load: { ...loaded, models }, search: { more: false, results: [{ ...results.results[0], created: '2026-12-24', updated: '2026-12-25' }, results.results[1]] },
    details: (args: any) => ({ details: args.repositories.map((id: string) => ({ id, created: '2026-05-01', scan: { state: 'none', issues: [] } })) }) });
  render(<ModelsPanel command={command} group="speech" />);
  expect(await screen.findByText(/Published Apr 2, 2026/)).toBeTruthy();
  expect(await screen.findByText(/Uploaded May 1, 2026/)).toBeTruthy();
  expect(await screen.findByText(/Uploaded Dec 24, 2026 · Updated Dec 25, 2026/)).toBeTruthy();
  fireEvent.click(screen.getByRole('combobox', { name: 'Sort by' }));
  fireEvent.click(await screen.findByRole('option', { name: 'Newest first' }));
  expect(headings('Text to speech models')).toEqual(['Newer', 'Shared', 'Talker', 'Undated']);
  expect(headings('Find more text to speech models')).toEqual(['maker/meanvc2', 'other/tts']);
  fireEvent.click(screen.getByRole('combobox', { name: 'Sort results by' }));
  fireEvent.click(await screen.findByRole('option', { name: 'Newest uploads' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('search', { site: 'huggingface', category: 'speech', query: '', limit: 30, sort: 'newest' }));
  expect(headings('Find more text to speech models')).toEqual(['other/tts', 'maker/meanvc2']);
  fireEvent.click(screen.getByRole('combobox', { name: 'Website' }));
  fireEvent.click(await screen.findByRole('option', { name: 'ModelScope' }));
  await waitFor(() => expect(command).toHaveBeenCalledWith('search', { site: 'modelscope', category: 'speech', query: '', limit: 30, sort: 'updated' }));
});

it('shows speaker recognition downloads and local files with voice models, with no remote link for a local file', async () => {
  const custom = { ...model, id: 'custom', name: 'Custom extractor', purpose: 'Speaker recognition', repository: undefined, installed: true };
  const download = { ...custom, id: 'speaker-titanet', name: 'TitaNet', packaged: true, installed: false };
  const command = host({ load: { ...loaded, models: [custom, download] } });
  render(<ModelsPanel command={command} group="voice" />);
  await waitFor(() => expect(headings('Voice models')).toEqual(expect.arrayContaining(['Custom extractor', 'TitaNet'])));
  expect(screen.queryByRole('button', { name: /Source of Custom extractor/ })).toBeNull();
  expect(screen.getByRole('button', { name: 'Source of TitaNet' })).toBeTruthy();
});

it('gives speech to text models their own category, and searches again when it changes', async () => {
  const writer = { ...speech, id: 'writer', name: 'Writer', purpose: 'Speech to text', installed: true };
  const command = host({ load: { ...loaded, models: [model, speech, writer] } });
  const { rerender } = render(<ModelsPanel command={command} group="speech" />);
  await waitFor(() => expect(headings('Text to speech models')).toEqual(['Talker']));
  rerender(<ModelsPanel command={command} group="transcription" openVoice={() => {}} />);
  await waitFor(() => expect(command).toHaveBeenLastCalledWith('search', expect.objectContaining({ category: 'transcription' })));
  expect(headings('Speech to text models')).toEqual(['Writer']);
  expect(screen.getByRole('button', { name: 'Open Audio & Captions' })).toBeTruthy();
});

it('gives language models their own Marketplace category with llama.cpp search', async () => {
  const llm = { ...model, id: 'dolphin3', name: 'Dolphin 3.0 Llama 3.1 8B (4-bit, Uncensored)', purpose: 'Language model' };
  const command = host({ load: { ...loaded, families: [...loaded.families, { name: 'GGUF (llama.cpp)', purpose: 'Language model' }], models: [model, llm] } });
  render(<MarketplacePage state={{ loaded: true, entries: [] }} command={vi.fn()} modelCommand={command} initialCategory="llm-models" />);
  await waitFor(() => expect(headings('Language models')).toEqual(['Dolphin 3.0 Llama 3.1 8B (4-bit, Uncensored)']));
  await waitFor(() => expect(command).toHaveBeenCalledWith('search', expect.objectContaining({ category: 'llm' })));
  expect(screen.queryByRole('heading', { name: 'Small voice' })).toBeNull();
  expect(screen.getByText(/Your first language model also downloads the llama\.cpp runtime/)).toBeTruthy();
});
