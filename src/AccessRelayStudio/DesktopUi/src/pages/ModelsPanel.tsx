import { useEffect, useRef, useState } from 'react';
import {
  Badge, Button, Card, Checkbox, ConfirmDialog, EmptyState, Field, Icon, Input, MarketplaceCard, Meter, Modal, Notice, Select, SelectOption, StatusText,
} from '../ui';
import { audioPageName } from '../pageNames';

type Fit = { level: 'good' | 'tight' | 'no'; reason: string };
type SiteId = 'huggingface' | 'modelscope';
type Model = {
  id: string; site?: SiteId; name: string; summary?: string; purpose: string; license: string; repository?: string; file?: string; bytes: number;
  packaged?: boolean; installedBytes?: number;
  installed: boolean; removable: boolean; testable: boolean; fit: Fit;
  published?: string | null; original?: boolean;
  /** The length of voice clip to copy, for a model that can. */
  clip?: string | null;
  speed?: { typicalMs: number; slowMs: number; verdict: Fit['level'] } | null;
};
type Job = { id: string; name: string; stage: 'engine' | 'llmEngine' | 'model' | 'setup' | 'test'; bytes: number; total: number; running: boolean; error?: string | null };
type State = {
  hardware: { gpuName?: string | null; gpuBytes: number; memoryBytes: number; freeDiskBytes: number };
  families: { name: string; purpose: string }[]; models: Model[]; job?: Job | null;
};
type Support = { state: 'yes' | 'no' | 'unknown' | 'checking'; reason: string };
type HubModel = { id: string; downloads: number; license: string; gated: boolean; support: Support; created?: string | null; updated?: string | null };
type HubFile = { id: string; name: string; file: string; bytes: number; installed: boolean; fit: Fit; clip?: string | null };
type Issue = { path: string; level: 'unsafe' | 'suspicious' | 'caution' };
type Details = { id: string; description?: string | null; created?: string | null; scan: { state: 'done' | 'unfinished' | 'none' | 'failed'; issues: Issue[] } };
type HubFiles = { model: HubModel; files: HubFile[]; truncated: boolean };

/** The Marketplace categories that hold models. */
export type ModelGroup = 'voice' | 'speech' | 'transcription' | 'llm';
const groupOf = (model: { purpose: string }): ModelGroup =>
  model.purpose === 'Language model' ? 'llm' : model.purpose === 'Text to speech' ? 'speech' : model.purpose === 'Speech to text' ? 'transcription' : 'voice';
const searchWords: Record<ModelGroup, string> = {
  voice: 'voice model',
  speech: 'text to speech tts',
  transcription: 'speech to text stt asr transcription',
  llm: 'language model llm gguf coder dolphin chat assistant',
};
const wording = {
  voice: { title: 'Voice models', many: 'voice models', icon: 'mic', privacy: 'Models run on this PC, and your voice stays here.' },
  speech: { title: 'Text to speech models', many: 'text to speech models', icon: 'audio', privacy: 'Models run on this PC, and what you type stays here.' },
  transcription: { title: 'Speech to text models', many: 'speech to text models', icon: 'list', privacy: 'Models run on this PC, and your clips stay here.' },
  llm: { title: 'Language models', many: 'language models', icon: 'code', privacy: 'Models run locally via llama.cpp, and your prompts stay on this PC.' },
};
/** A calendar day from the host, the same in every time zone. */
const day = (value: string) => new Date(value + 'T00:00:00Z').toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric', timeZone: 'UTC' });

const PAGE = 30;
const sites: Record<SiteId, string> = { huggingface: 'Hugging Face', modelscope: 'ModelScope' };
const siteName = (site: SiteId = 'huggingface') => sites[site] ?? 'its website';
const tones = { good: 'success', tight: 'warning', no: 'danger' } as const;
const scanWords = { unsafe: 'unsafe', suspicious: 'suspicious', caution: 'needing caution' };
const fileName = (path: string) => path.split('/').pop()!;

/** A website's scan result. Only a finished scan that found nothing counts as a clean one. */
function ScanStatus({ details, file, site }: { details?: Details; file?: string; site?: SiteId }) {
  const name = siteName(site);
  if (!details) return <StatusText>{`Checking for a scan result from ${name}…`}</StatusText>;
  const { state, issues: all } = details.scan;
  const issues = file ? all.filter(issue => issue.path === file) : all;
  if (issues.length) {
    const level = (['unsafe', 'suspicious', 'caution'] as const).find(item => issues.some(issue => issue.level === item))!;
    const worst = issues.filter(issue => issue.level === level);
    const names = worst.slice(0, 2).map(issue => fileName(issue.path)).join(', ') + (worst.length > 2 ? ` and ${worst.length - 2} more` : '');
    return <StatusText tone={level === 'caution' ? 'warning' : 'danger'}>{'Warning: ' + (file ? `${name}’s scan marked this file as ${scanWords[level]}.`
      : `${name}’s scan marked ${worst.length === 1 ? '1 file' : worst.length + ' files'} as ${scanWords[level]}: ${names}`)}</StatusText>;
  }
  return <StatusText>{state === 'done' ? `${name}’s scan found no problems` + (file ? ' in this file.' : '.')
    : state === 'unfinished' ? `Not fully scanned by ${name} yet.`
      : state === 'failed' ? 'Studio couldn’t get a scan result.' : `Not scanned. ${name} doesn’t share scan results.`}</StatusText>;
}
const stages = { engine: 'Downloading the voice engine for', llmEngine: 'Downloading the llama.cpp runtime for', model: 'Downloading', setup: 'Setting up', test: 'Testing the speed of' };
const licenses: Record<string, string> = { mit: 'MIT', 'MIT License': 'MIT', other: 'Custom license', unknown: 'License not stated' };
const license = (value: string) => !value ? 'License not stated' : licenses[value] ?? value;
const icons: Record<string, string> = { 'Live voice': 'mic', 'Voice training': 'book', 'Text to speech': 'audio', 'Speech to text': 'list', 'Speaker recognition': 'audio', 'Language model': 'code' };
const reason = (error: unknown) => error instanceof Error ? error.message : String(error);
export const size = (bytes: number) => bytes >= 2 ** 30 ? (bytes / 2 ** 30).toFixed(1).replace('.0', '') + ' GB' : Math.round(bytes / 2 ** 20) + ' MB';

function speedText({ typicalMs, slowMs, verdict }: NonNullable<Model['speed']>) {
  const measured = `Each 160 ms of speech took about ${Math.round(typicalMs)} ms, and ${Math.round(slowMs)} ms at its slowest.`;
  return (verdict === 'good' ? 'Keeps up on this PC. ' : verdict === 'tight' ? 'Only just keeps up on this PC. ' : 'Too slow for live voice on this PC. ') + measured;
}

/** The models in Marketplace. A single category also searches model websites. */
export function ModelsPanel({ command, openVoice, query: filter = '', group = 'voice', onMatches, openAll }: {
  command: (action: string, args?: any) => Promise<any>; openVoice?: () => void;
  query?: string; group?: ModelGroup | null; onMatches?: (count: number) => void; openAll?: (group: ModelGroup) => void;
}) {
  const [state, setState] = useState<State | null>(null);
  const [error, setError] = useState('');
  const [suitable, setSuitable] = useState(false);
  const [removing, setRemoving] = useState<Model | null>(null);
  const [site, setSite] = useState<SiteId>('huggingface');
  const [order, setOrder] = useState('suggested');
  const [sort, setSort] = useState('downloads');
  const [category, setCategory] = useState<string>(group ?? 'voice');
  const [query, setQuery] = useState('');
  const [results, setResults] = useState<{ results: HubModel[]; more: boolean } | null>(null);
  const [searching, setSearching] = useState(false);
  const [searchError, setSearchError] = useState('');
  const [runnableOnly, setRunnableOnly] = useState(false);
  const [open, setOpen] = useState<HubModel | null>(null);
  const [files, setFiles] = useState<HubFiles | null>(null);
  const [filesError, setFilesError] = useState('');
  const [details, setDetails] = useState<Record<string, Details>>({});
  const [flagged, setFlagged] = useState<{ file: HubFile; site: SiteId; level: Issue['level'] } | null>(null);
  const asked = useRef(new Set<string>());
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

  async function search(limit = PAGE, kind = category, from = site, by = sort) {
    const turn = ++searched.current;
    setSearching(true); setSearchError('');
    try {
      const next = await command('search', { site: from, category: kind, query: query.trim(), limit, sort: by });
      if (turn !== searched.current) return;
      const waiting: string[] = next.results.filter((model: HubModel) => model.support.state === 'unknown').map((model: HubModel) => model.id);
      setResults({ ...next, results: next.results.map((model: HubModel) => waiting.includes(model.id) ? { ...model, support: { state: 'checking', reason: '' } } : model) });
      void checkRest(from, waiting, turn);
    } catch (failure) { if (turn === searched.current) { setResults(null); setSearchError(reason(failure)); } }
    finally { if (turn === searched.current) setSearching(false); }
  }

  /** Finishes the results that a slow website left unchecked, a few at a time. */
  async function checkRest(from: SiteId, waiting: string[], turn: number) {
    for (let start = 0; start < waiting.length && turn === searched.current; start += 6) {
      const ids = waiting.slice(start, start + 6);
      let answers: (Support & { id: string })[] = [];
      try { answers = (await command('support', { site: from, repositories: ids, category: category === 'llm' ? 'llm' : undefined }))?.support ?? []; } catch { /* Shown as unchecked. */ }
      if (turn !== searched.current) return;
      setResults(current => current && { ...current, results: current.results.map(model => !ids.includes(model.id) ? model
        : { ...model, support: answers.find(item => item.id === model.id) ?? { state: 'unknown', reason: 'Studio couldn’t check this model’s files.' } }) });
    }
  }

  useEffect(() => { void run('load'); }, []);
  useEffect(() => {
    if (!group || results && (category === 'cleanup' ? 'voice' : category) === group) return;
    setCategory(group); setResults(null); void search(PAGE, group);
  }, [group]);

  const about = (from: SiteId | undefined, repository = '') => details[`${from ?? 'huggingface'}:${repository}`];
  async function describe(from: SiteId, repositories: string[]) {
    const wanted = [...new Set(repositories)].filter(id => !asked.current.has(`${from}:${id}`));
    if (!wanted.length) return;
    for (const id of wanted) asked.current.add(`${from}:${id}`);
    let found: Details[] = [];
    try { found = (await command('details', { site: from, repositories: wanted }))?.details ?? []; } catch { /* Shown as a missing result. */ }
    const answers = wanted.map(id => found.find(item => item.id === id) ?? { id, scan: { state: 'failed' as const, issues: [] } });
    setDetails(current => ({ ...current, ...Object.fromEntries(answers.map(item => [`${from}:${item.id}`, item])) }));
  }
  const listed = (state?.models ?? []).filter(model => model.repository && !model.packaged);
  const sources = listed.map(model => `${model.site ?? 'huggingface'}:${model.repository}`).join();
  useEffect(() => {
    for (const from of ['huggingface', 'modelscope'] as const) void describe(from, listed.filter(model => (model.site ?? 'huggingface') === from).map(model => model.repository!));
  }, [sources]);
  // In small groups, so the first cards fill in without waiting for the last.
  useEffect(() => {
    const ids = (results?.results ?? []).map(model => model.id);
    for (let start = 0; start < ids.length; start += 6) void describe(site, ids.slice(start, start + 6));
  }, [results?.results.map(model => model.id).join()]);

  function installFile(file: HubFile) {
    const level = about(site, open?.id)?.scan.issues.find(issue => issue.path === file.file)?.level;
    closeFiles();
    if (level === 'unsafe' || level === 'suspicious') setFlagged({ file, site, level });
    else void run('install', { site, id: file.id });
  }

  useEffect(() => {
    if (!busy) return;
    const timer = window.setInterval(() => void run('load'), 1000);
    return () => window.clearInterval(timer);
  }, [busy]);

  async function openFiles(model: HubModel) {
    opened.current = model.id;
    setOpen(model); setFiles(null); setFilesError('');
    try {
      const next = await command('files', { site, repository: model.id, ...(category === 'llm' ? { category: 'llm' } : {}) });
      if (opened.current === model.id) setFiles(next);
    } catch (failure) { if (opened.current === model.id) setFilesError(reason(failure)); }
  }
  const closeFiles = () => { opened.current = ''; setOpen(null); };
  const source = (repository: string, from: SiteId = 'huggingface') => void run('sourceOpen', { site: from, repository });
  function chooseSite(value: SiteId) {
    // ModelScope can't sort by the day of the upload.
    const by = value === 'modelscope' && sort === 'newest' ? 'updated' : sort;
    setSite(value); setSort(by); setResults(null); void search(PAGE, category, value, by);
  }
  const pc = state?.hardware;
  /** The maker's own date for Studio's picks. Other uploads only have the day they were added to the website. */
  const added = (model: Model) => model.published ?? (model.packaged ? null : about(model.site, model.repository)?.created) ?? '';
  const dated = (model: Model) => added(model) && `${model.original ? 'Published' : 'Uploaded'} ${day(added(model))}`;
  const models = (state?.models ?? []).filter(model => (!group || groupOf(model) === group) && (!group || !suitable || model.installed || model.fit.level === 'good')
    && [searchWords[groupOf(model)], model.name, model.summary ?? '', model.purpose].join(' ').toLowerCase().includes(filter.trim().toLowerCase()));
  useEffect(() => { onMatches?.(models.length); }, [models.length]);
  if (group && order !== 'suggested') models.sort((a, b) => !added(a) || !added(b) ? Number(!added(a)) - Number(!added(b))
    : added(a).localeCompare(added(b)) * (order === 'newest' ? -1 : 1));
  const groups = (group ? [group] : Object.keys(wording) as ModelGroup[]).map(id => ({ id, words: wording[id], models: models.filter(model => groupOf(model) === id) }));
  const words = wording[group ?? 'voice'];
  const families = (state?.families ?? []).filter(family => !group || groupOf(family) === group).map(family => family.name);
  // What Studio can run comes first, unless the person chose an order by date. The website sorts the rest.
  const found = (results?.results ?? []).filter(model => model.support.state === 'yes' || !runnableOnly)
    .sort((a, b) => sort === 'downloads' ? Number(b.support.state === 'yes') - Number(a.support.state === 'yes') : 0);

  return <>
    {error && <Notice tone="danger">{error}</Notice>}
    {job && <Card className="model-job" title={job.running ? `${stages[job.stage]} ${job.name}` : `${job.name} didn’t finish`}
      actions={job.running && <Button onClick={() => void run('cancel')}><Icon name="x" size={17} />Cancel</Button>}>
      {!job.running ? <StatusText tone="danger" live>{job.error}</StatusText>
        : job.stage === 'test' ? <StatusText>This can take a minute while the model loads.</StatusText>
          : !job.total ? <StatusText>This can take a few minutes.</StatusText>
          : <Meter label={`${size(job.bytes)} of ${size(job.total)}`} value={job.bytes} max={job.total || 1} />}
    </Card>}

    {error || state ? null : <Card><p>Checking this PC…</p></Card>}
    {state && groups.map(({ id, words, models }) => (group || models.length > 0) && <section key={id} className="page-stack" aria-label={words.title}>
      <div className="model-heading">
        <div>
          <h2>{words.title}</h2>
          {pc && id === (group ?? 'voice') && <p className="subtle">This PC: {[
            pc.gpuName ? `${pc.gpuName} with ${size(pc.gpuBytes)} of video memory` : 'No graphics card found',
            `${size(pc.memoryBytes)} of memory`, `${size(pc.freeDiskBytes)} of free disk space`,
          ].join(', ')}</p>}
        </div>
        {group ? <div className="model-order">
          <label className="check-row"><Checkbox checked={suitable} onChange={event => setSuitable(event.target.checked)} />Recommended for this PC</label>
          <Field label="Sort by"><Select value={order} onValueChange={setOrder}>
            <SelectOption value="suggested">Suggested order</SelectOption>
            <SelectOption value="newest">Newest first</SelectOption>
            <SelectOption value="oldest">Oldest first</SelectOption>
          </Select></Field>
        </div>
          : openAll && <Button onClick={() => openAll(id)}><Icon name="search" size={17} />Find more {words.many}</Button>}
      </div>
      <div className="marketplace-grid">
        {models.map(model => <MarketplaceCard key={model.id} title={model.name} icon={icons[model.purpose] ?? 'mic'}
          badge={model.installed ? <Badge tone="success">Installed</Badge> : undefined} description={model.summary}
          meta={[model.purpose, size(model.bytes) + (model.installedBytes && model.installedBytes > model.bytes ? ` (${size(model.installedBytes)} installed)` : ''),
            license(model.license), dated(model)].filter(Boolean).join(' · ')}
          source={!model.repository && !model.packaged ? undefined : { label: `Source of ${model.name}` + (model.packaged ? '' : ` on ${siteName(model.site)}`),
            open: () => model.packaged ? void run('sourceOpen', { id: model.id }) : source(model.repository!, model.site) }}
          status={<>
            {model.clip && <StatusText>{`Voice clip: ${model.clip}`}</StatusText>}
            {model.speed ? <StatusText tone={tones[model.speed.verdict]} live>{speedText(model.speed)}</StatusText>
              : <StatusText tone={tones[model.fit.level]}>{model.fit.reason}</StatusText>}
            {model.repository && !model.packaged && <ScanStatus details={about(model.site, model.repository)} file={model.file} site={model.site} />}
          </>}
          actions={<>
            {!model.installed && <Button variant="primary" disabled={busy || model.fit.level === 'no'} aria-label={'Install ' + model.name}
              onClick={() => void run('install', { id: model.id })}><Icon name="download" size={17} />Install</Button>}
            {model.testable && <Button disabled={busy} aria-label={'Test speed of ' + model.name} onClick={() => void run('test', { id: model.id })}>
              <Icon name="gauge" size={17} />Test speed</Button>}
            {model.removable && <Button variant="danger" disabled={busy} aria-label={'Remove ' + model.name} onClick={() => setRemoving(model)}>
              <Icon name="trash" size={17} />Remove</Button>}
          </>} />)}
      </div>
      {!models.length && <EmptyState icon={words.icon} title={`No matching ${words.many}`} description={suitable ? 'Clear the search or the filter for this PC to see them all.' : 'Change the search, or look on a model website below.'} />}
      <p className="subtle">{id === 'llm' ? 'Your first language model also downloads the llama.cpp runtime (~30 MB). '
        : id === 'voice' ? 'Your first voice conversion model also downloads a 29 MB voice engine. Speaker recognition uses the built-in engine. Choose a speaker model in Live Captions. '
        : 'Your first model also downloads a 29 MB voice engine. '}{words.privacy}</p>
      {id !== 'llm' && openVoice && state.models.some(model => model.installed && groupOf(model) === id && (id !== 'voice' || model.testable))
        && <div className="row"><Button onClick={openVoice}><Icon name="audio" size={17} />{id === 'transcription' ? `Open ${audioPageName}` : `Choose a model in ${audioPageName}`}</Button></div>}
    </section>)}

    {group && <section className="page-stack" aria-label={`Find more ${words.many}`}>
      <div className="model-heading">
        <div>
          <h2>Find more {words.many}</h2>
          <p className="subtle">Studio reads each model’s files to see if it can run them.{families.length ? ` It supports these families: ${families.join(', ')}.` : ''}</p>
        </div>
        <label className="check-row"><Checkbox checked={runnableOnly} onChange={event => setRunnableOnly(event.target.checked)} />Only models Studio can run</label>
      </div>
      <form className={'model-search' + (group !== 'voice' ? ' without-type' : '')} onSubmit={event => { event.preventDefault(); void search(); }}>
        <Field label="Website">
          <Select value={site} onValueChange={value => chooseSite(value as SiteId)}>
            <SelectOption value="huggingface">Hugging Face</SelectOption>
            <SelectOption value="modelscope">ModelScope</SelectOption>
          </Select>
        </Field>
        <Field label={'Search ' + siteName(site)}><Input type="search" value={query} maxLength={100} placeholder="Model or creator" onChange={event => setQuery(event.target.value)} /></Field>
        {group === 'voice' && <Field label="Model type">
          <Select value={category} onValueChange={value => { setCategory(value); void search(PAGE, value); }}>
            <SelectOption value="voice">Voice changing</SelectOption>
            <SelectOption value="cleanup">Audio cleanup</SelectOption>
          </Select>
        </Field>}
        <Field label="Sort results by">
          <Select value={sort} onValueChange={value => { setSort(value); void search(PAGE, category, site, value); }}>
            <SelectOption value="downloads">Most downloads</SelectOption>
            {site === 'huggingface' && <SelectOption value="newest">Newest uploads</SelectOption>}
            <SelectOption value="updated">Recently updated</SelectOption>
          </Select>
        </Field>
        <Button type="submit" busy={searching}><Icon name="search" size={17} />Search</Button>
      </form>
      {searchError && <Notice tone="danger">{searchError}</Notice>}
      {found.length > 0 && <div className="marketplace-grid">
        {found.map(model => <MarketplaceCard key={model.id} title={model.id} icon={words.icon}
          description={about(site, model.id) ? about(site, model.id).description || 'The publisher hasn’t described this model.' : 'Reading the description…'}
          meta={[`${model.downloads.toLocaleString()} downloads`, license(model.license), model.created && `Uploaded ${day(model.created)}`,
            model.updated && model.updated !== model.created && `Updated ${day(model.updated)}`].filter(Boolean).join(' · ')}
          source={{ label: `Source of ${model.id} on ${siteName(site)}`, open: () => source(model.id, site) }}
          status={<>
            <StatusText tone={model.support.state === 'yes' ? 'success' : 'muted'}>{model.support.state === 'yes' ? 'Studio can run this.'
              : model.support.state === 'no' ? `Studio can’t run this. ${model.support.reason}` : model.support.state === 'checking' ? 'Checking this model’s files…' : model.support.reason}</StatusText>
            <ScanStatus details={about(site, model.id)} site={site} />
          </>}
          actions={(model.support.state === 'yes' || model.support.state === 'unknown') && <Button aria-label={'See files in ' + model.id} onClick={() => void openFiles(model)}>
            <Icon name="list" size={17} />See files</Button>} />)}
      </div>}
      {!found.length && !searchError && (searching ? <p className="subtle">Searching {siteName(site)}…</p> : results &&
        <EmptyState icon="search" title="No matching models" description={runnableOnly ? 'Include models that Studio can’t run, or change the search.' : 'Change the search or model type.'} />)}
      {results?.more && <div className="row"><Button busy={searching} onClick={() => void search(Math.min(96, results.results.length + PAGE))}>Show more</Button></div>}
    </section>}

    <Modal open={!!open} onClose={closeFiles} title={open?.id ?? ''} wide
      description={open ? `Uploaded to ${siteName(site)} by ${open.id.split('/')[0]}. AccessRelay hasn’t checked this upload. ${license(open.license)}.` : undefined}
      footer={<Button onClick={closeFiles}>Close</Button>}>
      {filesError ? <Notice tone="danger">{filesError}</Notice> : !files ? <p>Finding the files that Studio can run…</p>
        : !files.files.length ? <p>This upload has no files that Studio can run.</p>
          : <ul className="model-results">
            {files.files.map(file => {
              const installed = file.installed || state?.models.some(model => model.id === file.id && model.installed);
              return <li key={file.file}>
                <div>
                  <h3>{file.name}</h3>
                  <p className="subtle">{file.file} · {size(file.bytes)}</p>
                  {file.clip && <StatusText>{`Voice clip: ${file.clip}`}</StatusText>}
                  <StatusText tone={tones[file.fit.level]}>{file.fit.reason}</StatusText>
                  <ScanStatus details={about(site, open?.id)} file={file.file} site={site} />
                </div>
                {installed ? <Badge tone="success">Installed</Badge>
                  : <Button variant="primary" disabled={busy || file.fit.level === 'no'} aria-label={'Install ' + file.name}
                    onClick={() => installFile(file)}><Icon name="download" size={17} />Install</Button>}
              </li>;
            })}
          </ul>}
      {!!files?.files.length && <p className="subtle">Studio downloads only the file you choose, not the rest of the upload.</p>}
      {files?.truncated && <p className="subtle">This upload has more files than Studio checks at once.</p>}
    </Modal>
    <ConfirmDialog open={!!flagged} title={`Install ${flagged?.file.name}?`} confirmLabel="Install anyway" onClose={() => setFlagged(null)}
      description={`${siteName(flagged?.site)}’s scan marked this file as ${flagged?.level}. Install it only if you trust the publisher.`}
      onConfirm={() => { const { file, site: from } = flagged!; setFlagged(null); void run('install', { site: from, id: file.id }); }} />
    <ConfirmDialog open={!!removing} title={`Remove ${removing?.name}?`} confirmLabel="Remove" onClose={() => setRemoving(null)}
      description={`This frees up to ${size(removing?.installedBytes ?? removing?.bytes ?? 0)}. Your saved voices stay, and you can download it again.`}
      onConfirm={() => { const id = removing!.id; setRemoving(null); void run('remove', { id }); }} />
  </>;
}
