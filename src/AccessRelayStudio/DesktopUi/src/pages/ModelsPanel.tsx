import { useEffect, useRef, useState } from 'react';
import {
  Badge, Button, Card, Checkbox, ConfirmDialog, EmptyState, Field, Icon, Input, Meter, Modal, Notice, Select, SelectOption, StatusText,
} from '../ui';

type Fit = { level: 'good' | 'tight' | 'no'; reason: string };
type SiteId = 'huggingface' | 'modelscope';
type Model = {
  id: string; site?: SiteId; name: string; summary?: string; purpose: string; license: string; repository: string; file: string; bytes: number;
  installed: boolean; removable: boolean; testable: boolean; fit: Fit;
  speed?: { typicalMs: number; slowMs: number; verdict: Fit['level'] } | null;
};
type Job = { id: string; name: string; stage: 'engine' | 'model' | 'test'; bytes: number; total: number; running: boolean; error?: string | null };
type State = {
  hardware: { gpuName?: string | null; gpuBytes: number; memoryBytes: number; freeDiskBytes: number };
  models: Model[]; job?: Job | null;
};
type HubModel = { id: string; downloads: number; license: string; gated: boolean; mayRun: boolean };
type HubFile = { id: string; name: string; file: string; bytes: number; runnable: boolean; installed?: boolean; fit?: Fit };
type HubFiles = { model: HubModel; files: HubFile[]; truncated: boolean };

const PAGE = 30;
const sites: Record<SiteId, string> = { huggingface: 'Hugging Face', modelscope: 'ModelScope' };
const siteName = (site: SiteId = 'huggingface') => sites[site] ?? 'its website';
const tones = { good: 'success', tight: 'warning', no: 'danger' } as const;
const stages = { engine: 'Downloading the voice engine for', model: 'Downloading', test: 'Testing the speed of' };
const licenses: Record<string, string> = { mit: 'MIT', 'MIT License': 'MIT', other: 'Custom license', unknown: 'License not stated' };
const license = (value: string) => !value ? 'License not stated' : licenses[value] ?? value;
const reason = (error: unknown) => error instanceof Error ? error.message : String(error);
export const size = (bytes: number) => bytes >= 2 ** 30 ? (bytes / 2 ** 30).toFixed(1).replace('.0', '') + ' GB' : Math.round(bytes / 2 ** 20) + ' MB';

function speedText({ typicalMs, slowMs, verdict }: NonNullable<Model['speed']>) {
  const measured = `Each 160 ms of speech took about ${Math.round(typicalMs)} ms, and ${Math.round(slowMs)} ms at its slowest.`;
  return (verdict === 'good' ? 'Keeps up on this PC. ' : verdict === 'tight' ? 'Only just keeps up on this PC. ' : 'Too slow for live voice on this PC. ') + measured;
}

export function ModelsPanel({ command, openVoice }: { command: (action: string, args?: any) => Promise<any>; openVoice?: () => void }) {
  const [state, setState] = useState<State | null>(null);
  const [error, setError] = useState('');
  const [suitable, setSuitable] = useState(false);
  const [removing, setRemoving] = useState<Model | null>(null);
  const [site, setSite] = useState<SiteId>('huggingface');
  const [category, setCategory] = useState('voice');
  const [query, setQuery] = useState('');
  const [results, setResults] = useState<{ results: HubModel[]; more: boolean } | null>(null);
  const [searching, setSearching] = useState(false);
  const [searchError, setSearchError] = useState('');
  const [runnableOnly, setRunnableOnly] = useState(false);
  const [open, setOpen] = useState<HubModel | null>(null);
  const [files, setFiles] = useState<HubFiles | null>(null);
  const [filesError, setFilesError] = useState('');
  const searched = useRef(0);
  const opened = useRef('');
  const job = state?.job;
  const busy = !!job?.running;

  async function run(action: string, args?: any) {
    setError('');
    try {
      const next = await command(action, args);
      if (next?.models) setState(next);
    } catch (failure) { setError(reason(failure)); }
  }

  async function search(limit = PAGE, kind = category, from = site) {
    const turn = ++searched.current;
    setSearching(true); setSearchError('');
    try {
      const next = await command('search', { site: from, category: kind, query: query.trim(), limit });
      if (turn === searched.current) setResults(next);
    } catch (failure) { if (turn === searched.current) { setResults(null); setSearchError(reason(failure)); } }
    finally { if (turn === searched.current) setSearching(false); }
  }

  useEffect(() => { void run('load'); void search(); }, []);

  useEffect(() => {
    if (!busy) return;
    const timer = window.setInterval(() => void run('load'), 1000);
    return () => window.clearInterval(timer);
  }, [busy]);

  async function openFiles(model: HubModel) {
    opened.current = model.id;
    setOpen(model); setFiles(null); setFilesError('');
    try {
      const next = await command('files', { site, repository: model.id });
      if (opened.current === model.id) setFiles(next);
    } catch (failure) { if (opened.current === model.id) setFilesError(reason(failure)); }
  }
  const closeFiles = () => { opened.current = ''; setOpen(null); };
  const source = (repository: string, from: SiteId = 'huggingface') => void run('sourceOpen', { site: from, repository });
  function chooseSite(value: SiteId) { setSite(value); setResults(null); void search(PAGE, category, value); }
  const pc = state?.hardware;
  const models = (state?.models ?? []).filter(model => !suitable || model.installed || model.fit.level === 'good');
  // Likely matches first. Both sites already sort by downloads.
  const found = (results?.results ?? []).filter(model => model.mayRun || !runnableOnly).sort((a, b) => Number(b.mayRun) - Number(a.mayRun));

  return <>
    {error && <Notice tone="danger">{error}</Notice>}
    {job && <Card className="model-job" title={job.running ? `${stages[job.stage]} ${job.name}` : `${job.name} didn’t finish`}
      actions={job.running && <Button onClick={() => void run('cancel')}><Icon name="x" size={17} />Cancel</Button>}>
      {!job.running ? <StatusText tone="danger" live>{job.error}</StatusText>
        : job.stage === 'test' ? <StatusText>This can take a minute while the model loads.</StatusText>
          : <Meter label={`${size(job.bytes)} of ${size(job.total)}`} value={job.bytes} max={job.total || 1} />}
    </Card>}

    <section className="page-stack" aria-label="Models for Studio">
      <div className="model-heading">
        <div>
          <h2>Models for Studio</h2>
          {pc && <p className="subtle">This PC: {[
            pc.gpuName ? `${pc.gpuName} with ${size(pc.gpuBytes)} of video memory` : 'No graphics card found',
            `${size(pc.memoryBytes)} of memory`, `${size(pc.freeDiskBytes)} of free disk space`,
          ].join(', ')}</p>}
        </div>
        <label className="check-row"><Checkbox checked={suitable} onChange={event => setSuitable(event.target.checked)} />Recommended for this PC</label>
      </div>
      {!state ? !error && <Card><p>Checking this PC…</p></Card> : <div className="marketplace-grid">
        {models.map(model => <Card key={model.id} className="marketplace-item">
          <div className="marketplace-item-head">
            <Icon name={model.purpose === 'Live voice' ? 'mic' : 'waves'} size={20} />
            <h3 className="marketplace-item-title">{model.name}</h3>
            {model.installed && <Badge tone="success">Installed</Badge>}
          </div>
          <p className="subtle">{model.summary}</p>
          <p className="subtle">{model.purpose} · {size(model.bytes)} · {license(model.license)}</p>
          {model.speed ? <StatusText tone={tones[model.speed.verdict]} live>{speedText(model.speed)}</StatusText>
            : <StatusText tone={tones[model.fit.level]}>{model.fit.reason}</StatusText>}
          <div className="marketplace-item-actions">
            {!model.installed && <Button variant="primary" disabled={busy || model.fit.level === 'no'} aria-label={'Install ' + model.name}
              onClick={() => void run('install', { id: model.id })}><Icon name="download" size={17} />Install</Button>}
            {model.testable && <Button disabled={busy} aria-label={'Test speed of ' + model.name} onClick={() => void run('test', { id: model.id })}>
              <Icon name="gauge" size={17} />Test speed</Button>}
            {model.removable && <Button disabled={busy} aria-label={'Remove ' + model.name} onClick={() => setRemoving(model)}>
              <Icon name="trash" size={17} />Remove</Button>}
            <Button variant="ghost" aria-label={`Source of ${model.name} on ${siteName(model.site)}`} onClick={() => source(model.repository, model.site)}>
              Source<Icon name="arrowUpRight" size={15} /></Button>
          </div>
        </Card>)}
      </div>}
      {state && !models.length && <p className="subtle">No listed model is a good match for this PC. Clear the filter to see them all.</p>}
      <p className="subtle">Your first voice model also downloads a 29 MB voice engine. Models run on this PC, and your voice stays here.</p>
      {openVoice && state?.models.some(model => model.testable) && <div className="row"><Button onClick={openVoice}><Icon name="audio" size={17} />Choose a model in Voice</Button></div>}
    </section>

    <section className="page-stack" aria-label="Find more models">
      <div className="model-heading">
        <div>
          <h2>Find more models</h2>
          <p className="subtle">Studio can run voice models in the MeanVC2 and MioCodec families. Others are listed so you can look at them.</p>
        </div>
        <label className="check-row"><Checkbox checked={runnableOnly} onChange={event => setRunnableOnly(event.target.checked)} />Only models that may work</label>
      </div>
      <form className="model-search" onSubmit={event => { event.preventDefault(); void search(); }}>
        <Field label="Website">
          <Select value={site} onValueChange={value => chooseSite(value as SiteId)}>
            <SelectOption value="huggingface">Hugging Face</SelectOption>
            <SelectOption value="modelscope">ModelScope</SelectOption>
          </Select>
        </Field>
        <Field label={'Search ' + siteName(site)}><Input type="search" value={query} maxLength={100} placeholder="Model or creator" onChange={event => setQuery(event.target.value)} /></Field>
        <Field label="Model type">
          <Select value={category} onValueChange={value => { setCategory(value); void search(PAGE, value); }}>
            <SelectOption value="voice">Voice changing</SelectOption>
            <SelectOption value="speech">Text to speech</SelectOption>
            <SelectOption value="cleanup">Audio cleanup</SelectOption>
          </Select>
        </Field>
        <Button type="submit" busy={searching}><Icon name="search" size={17} />Search</Button>
      </form>
      {searchError && <Notice tone="danger">{searchError}</Notice>}
      {found.length > 0 && <ul className="model-results">
        {found.map(model => <li key={model.id}>
          <div>
            <h3>{model.id}</h3>
            <p className="subtle">{model.downloads.toLocaleString()} downloads · {license(model.license)}</p>
            <StatusText tone={model.mayRun ? 'success' : 'muted'}>{model.gated ? `Needs a ${siteName(site)} account`
              : model.mayRun ? 'May work with Studio' : 'Studio can’t run this yet'}</StatusText>
          </div>
          <div className="row">
            {model.mayRun && <Button aria-label={'Check files in ' + model.id} onClick={() => void openFiles(model)}><Icon name="list" size={17} />Check files</Button>}
            <Button variant="ghost" aria-label={`Source of ${model.id} on ${siteName(site)}`} onClick={() => source(model.id, site)}>Source<Icon name="arrowUpRight" size={15} /></Button>
          </div>
        </li>)}
      </ul>}
      {!found.length && !searchError && (searching ? <p className="subtle">Searching {siteName(site)}…</p> : results &&
        <EmptyState icon="search" title="No matching models" description={runnableOnly ? 'Include models that Studio can’t run yet, or change the search.' : 'Change the search or model type.'} />)}
      {results?.more && <div className="row"><Button busy={searching} onClick={() => void search(Math.min(96, results.results.length + PAGE))}>Show more</Button></div>}
    </section>

    <Modal open={!!open} onClose={closeFiles} title={open?.id ?? ''} wide
      description={open ? `Uploaded to ${siteName(site)} by ${open.id.split('/')[0]}. AccessRelay hasn’t checked this upload. ${license(open.license)}.` : undefined}
      footer={<Button onClick={closeFiles}>Close</Button>}>
      {filesError ? <Notice tone="danger">{filesError}</Notice> : !files ? <p>Checking which files Studio can run…</p>
        : !files.files.length ? <p>This upload has no files that Studio can run.</p>
          : <ul className="model-results">
            {files.files.map(file => {
              const installed = file.installed || state?.models.some(model => model.id === file.id && model.installed);
              return <li key={file.file}>
                <div>
                  <h3>{file.name}</h3>
                  <p className="subtle">{file.file} · {size(file.bytes)}</p>
                  <StatusText tone={file.fit ? tones[file.fit.level] : 'muted'}>{file.fit?.reason ?? 'Studio can’t run this file.'}</StatusText>
                </div>
                {file.runnable && (installed ? <Badge tone="success">Installed</Badge>
                  : <Button variant="primary" disabled={busy || file.fit?.level === 'no'} aria-label={'Install ' + file.name}
                    onClick={() => { closeFiles(); void run('install', { site, id: file.id }); }}><Icon name="download" size={17} />Install</Button>)}
              </li>;
            })}
          </ul>}
      {files?.truncated && <p className="subtle">This upload has more files than Studio checks at once.</p>}
    </Modal>
    <ConfirmDialog open={!!removing} title={`Remove ${removing?.name}?`} confirmLabel="Remove" onClose={() => setRemoving(null)}
      description={`This frees ${size(removing?.bytes ?? 0)}. Your saved voices stay, and you can download the model again.`}
      onConfirm={() => { const id = removing!.id; setRemoving(null); void run('remove', { id }); }} />
  </>;
}
