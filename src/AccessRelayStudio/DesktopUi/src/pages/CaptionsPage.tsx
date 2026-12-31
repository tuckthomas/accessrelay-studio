import { useCallback, useEffect, useRef, useState } from 'react';
import { desktop } from '../api';
import { Button, Card, Disclosure, Field, Input, OnOffButton, SectionHeader, Select, SelectOption, Slider, StatusText, Tabs } from '../ui';
import './captions.css';

type Settings = {
  loopback: boolean; speechModel: string; language: string; recognition: boolean; speakerModel: string;
  visual: string; region: { left: number; top: number; width: number; height: number }; self: string;
  lead: number; lag: number; hold: number; threshold: number; margin: number; announce: boolean; requireIndicator: boolean;
  font: string; size: number; bold: boolean; outline: boolean; accents: boolean; ink: string; background: string;
  textOpacity: number; opacity: number; lines: number; fade: number; position: string; x: number; y: number;
};
type Line = { id: number; final: boolean; at: string; speaker: string; text: string; formatted: string };
type Speaker = { id: number; name: string; hidden: boolean; pinned: boolean; canPin: boolean };
type State = { game?: string; version: number; enabled: boolean; settings: Settings; lines: Line[]; speakers: Speaker[]; status: string };
type Model = { id: string; name: string; license: string };
type Props = { command: (method: string, args?: any) => Promise<any>; openModels: () => void; openSpeakers: () => void };
type Choices = [string, string][];
const languages: Choices = [['auto', 'Model default'], ...'en es fr de it pt nl da sv fi pl cs ru uk el hu ro bg sk sl hr et lv lt ja ko zh ar hi tr'.split(' ')
  .map(code => [code, new Intl.DisplayNames(['en'], { type: 'language' }).of(code) || code] as [string, string])];
const choices = (items: string[]): Choices => items.map(v => [v, v]);

function SpeakerRow({ speaker, all, run }: { speaker: Speaker; all: Speaker[]; run: (method: string, data: any) => void }) {
  const [name, setName] = useState(speaker.name);
  const [target, setTarget] = useState('');
  const id = speaker.id;
  return <div className="stack caption-speaker">
    <div className="row">
      <Field label="Display name"><Input value={name} maxLength={48} onChange={e => setName(e.target.value)} /></Field>
      <Button disabled={!name.trim() || name === speaker.name} onClick={() => run('rename', { id, name })}>Rename</Button>
      <Button onClick={() => run('hide', { id })}>{speaker.hidden ? 'Show captions' : 'Hide captions'}</Button>
      <Button variant={speaker.pinned ? 'danger' : 'secondary'} disabled={!speaker.canPin}
        onClick={() => run('pin', { id })}>{speaker.pinned ? 'Delete saved voiceprint' : 'Save voiceprint'}</Button>
    </div>
    {all.length > 1 && <div className="row">
      <Field label="Merge into"><Select value={target} onValueChange={setTarget}>
        <SelectOption value="">Choose a speaker</SelectOption>
        {all.filter(s => s.id !== id).map(s => <SelectOption key={s.id} value={s.id}>{s.name}</SelectOption>)}
      </Select></Field>
      <Button disabled={!all.some(s => s.id === Number(target))} onClick={() => run('merge', { id, target: Number(target) })}>Merge speakers</Button>
    </div>}
  </div>;
}

export function CaptionsPage({ command, openModels, openSpeakers }: Props) {
  const [state, setState] = useState<State>();
  const [models, setModels] = useState<{ speech: Model[]; speakers: Model[] }>({ speech: [], speakers: [] });
  const [tab, setTab] = useState('transcript');
  const [query, setQuery] = useState('');
  const [sha256, setSha] = useState('');
  const [license, setLicense] = useState('');
  const [announcement, announce] = useState('');
  const [copyStatus, setCopyStatus] = useState('');
  const [draft, setDraft] = useState<Settings>();
  const latest = useRef<Settings | undefined>(undefined);
  const stream = useRef<HTMLDivElement>(null);
  const previous = useRef<Set<number> | undefined>(undefined);
  const queue = useRef(Promise.resolve());
  const refresh = useCallback(() => {
    void command('captions.state').then((next: State) => {
      if (next) setState(current => !current || current.version <= next.version ? next : current);
    }).catch(() => {});
  }, [command]);
  const listModels = useCallback(() => {
    void command('captions.models').then(data => { if (data) setModels(data); }).catch(() => {});
  }, [command]);
  useEffect(() => {
    refresh(); listModels();
    const off = desktop.subscribe(event => { if (event.type === 'captionsChanged') refresh(); });
    document.addEventListener('visibilitychange', refresh);
    return () => { off(); document.removeEventListener('visibilitychange', refresh); };
  }, [refresh, listModels]);
  useEffect(() => {
    if (!state) return;
    const finals = state.lines.filter(l => l.final);
    const fresh = previous.current ? finals.filter(l => !previous.current!.has(l.id)) : [];
    previous.current = new Set(finals.map(l => l.id));
    if (fresh.length && state.settings.announce) announce(fresh.map(l => l.formatted).join(' '));
    if (!finals.length || !state.settings.announce) announce('');
    if (stream.current && !query) stream.current.scrollTop = stream.current.scrollHeight;
  }, [state, query, tab]);

  if (!state) return <StatusText>Opening caption controls…</StatusText>;
  const s = draft || state.settings;
  function run(action: string, args: any = {}) {
    queue.current = queue.current.then(async () => {
      if (action === 'configure' && args !== latest.current) return;
      try {
        const next: State = await command('captions.' + action, args);
        if (next) setState(current => !current || current.version <= next.version ? next : current);
      } catch { refresh(); }
      finally {
        if (action === 'configure' && latest.current === args) { latest.current = undefined; setDraft(undefined); }
      }
    });
  }
  const update = (patch: Partial<Settings>) => {
    const value = { ...s, ...patch };
    latest.current = value;
    setDraft(value);
    run('configure', value);
  };
  const toggle = (key: keyof Settings, label: string) =>
    <OnOffButton label={label} checked={!!s[key]} onChange={value => update({ [key]: value })} />;
  const select = (key: keyof Settings, label: string, options: Choices) => <Field label={label}>
    <Select value={String(s[key])} onValueChange={value => update({ [key]: value,
      ...(key === 'visual' && value === 'off' && { requireIndicator: false }),
      ...(key === 'background' && { ink: value === 'White' ? 'Black' : 'White' }) })}>
      {options.map(([id, name]) => <SelectOption key={id} value={id}>{name}</SelectOption>)}
    </Select></Field>;
  const range = (key: keyof Settings, label: string, min: number, max: number, unit = '', step = 1) =>
    <Field label={label} valueText={String(s[key]) + unit}><Slider min={min} max={max} step={step} value={Number(s[key])}
      onChange={e => update({ [key]: Number(e.target.value) })} /></Field>;
  const region = (key: keyof Settings['region'], label: string, opposite: keyof Settings['region']) => {
    const value = Math.round(s.region[key] * 100);
    return <Field label={label} valueText={value + '%'}><Slider min={key === 'width' || key === 'height' ? 1 : 0}
      max={100 - Math.round(s.region[opposite] * 100)} value={value}
      onChange={e => update({ region: { ...s.region, [key]: Number(e.target.value) / 100 } })} /></Field>;
  };
  const lines = state.lines.filter(l => l.formatted.toLowerCase().includes(query.trim().toLowerCase()));
  const time = (line: Line) => new Date(line.at).toLocaleTimeString();
  const available = models.speech.some(m => !s.speechModel || s.speechModel === m.id);
  return <div className="page-stack">
    <SectionHeader title="Live captions" eyebrow="Beta testing" description="Transcribe locally. Xbox audio stays available to captions when the player is muted."
      actions={<OnOffButton label="Captions" checked={state.enabled} disabled={!available && !state.enabled}
        onChange={enabled => run('enable', { enabled })} />} />
      {!available ? <div className="row"><StatusText>Select an installed speech-to-text model to start.</StatusText>
        <Button onClick={openModels}>Browse speech-to-text models</Button></div> :
        <StatusText tone={state.enabled ? 'ink' : 'muted'}>{state.status}</StatusText>}
    <Tabs ariaLabel="Caption controls" value={tab} onChange={setTab} items={[
      { id: 'transcript', label: 'Transcript' }, { id: 'speakers', label: 'Speakers', count: state.speakers.length },
      { id: 'source', label: 'Audio and Models' }, { id: 'indicator', label: 'Speaker Indicator' }, { id: 'appearance', label: 'Appearance' }
    ]} />
    <div className="sr-only" data-status-announcer="" aria-live="polite" aria-atomic="true">{announcement}</div>
    {tab === 'transcript' && <Card title="Session transcript" description="The last 500 lines stay in memory. Export saves all finalized lines.">
      <div className="stack">
        <Field label="Search transcript"><Input type="search" value={query} onChange={e => setQuery(e.target.value)} /></Field>
        <div ref={stream} className="caption-log" role="region" aria-label="Live transcript" tabIndex={0}>
          {!lines.length && <StatusText>{query ? 'No matching lines.' : 'Speech will appear here.'}</StatusText>}
          {lines.map(l => <div key={l.id} className="caption-line"><time dateTime={l.at}>{time(l)}</time>
            <span><strong>[{l.speaker}]: </strong>{l.final ? l.text : <em>{l.text} …</em>}</span></div>)}
        </div>
        <div className="row">
          <Button disabled={!lines.length} onClick={() => void navigator.clipboard.writeText(lines.map(l => time(l) + ' ' + l.formatted).join('\n'))
            .then(() => setCopyStatus('Copied visible lines.')).catch(() => setCopyStatus('Clipboard unavailable.'))}>Copy visible lines</Button>
          <Button disabled={!state.lines.some(l => l.final)} onClick={() => run('export')}>Export transcript</Button>
          <Button variant="danger" onClick={() => { setQuery(''); setCopyStatus(''); run('clear'); }}>Clear session</Button>
          <StatusText>{copyStatus}</StatusText>
        </div>
        {toggle('announce', 'Announce finalized lines to screen readers')}
      </div>
    </Card>}
    {tab === 'speakers' && <Card title="Session speakers" description="Voiceprints stay in memory until cleared or closed. Save a voiceprint to recognize a friend on this Windows account with the same model."
      actions={<Button variant="danger" onClick={() => run('clear')}>Clear session</Button>}>
      {!state.speakers.length && <StatusText>Identified speakers will appear here.</StatusText>}
      {state.speakers.map(person => <SpeakerRow key={person.id + person.name} speaker={person} all={state.speakers} run={run} />)}
    </Card>}
    {tab === 'source' && <div className="split-grid">
      <Card title="Speech to text"><div className="stack">
        <Field label="Audio source"><Select value={s.loopback ? 'pc' : 'xbox'} onValueChange={value => update({ loopback: value === 'pc' })}>
          <SelectOption value="xbox">Xbox Remote Play</SelectOption><SelectOption value="pc">PC playback (all apps)</SelectOption>
        </Select></Field>
        {select('speechModel', 'Speech model', [['', 'Automatic · smallest installed'], ...models.speech.map(m => [m.id, m.name] as [string, string])])}
        {select('language', 'Language', languages)}
        <StatusText>Qwen3 uses the language hint. Parakeet detects the language. Moonshine uses English. Game commentary can also appear in captions.</StatusText>
        {select('self', 'Own speech', [['suppress', 'Suppress'], ['you', 'Label as [You]'], ['ignore', 'Ignore outbound speech']])}
        <Button onClick={openModels}>Browse speech-to-text models</Button>
      </div></Card>
      <Card title="Voice matching"><div className="stack">
        {toggle('recognition', 'Speaker recognition')}
        {s.recognition && <>
          {select('speakerModel', 'Speaker model', [['', 'Built-in 3D-Speaker CAM++'], ...models.speakers.filter(m => m.id !== 'campplus')
            .map(m => [m.id, m.name + ' · ' + m.license] as [string, string])])}
          <StatusText>Changing speaker models starts a new transcript and speaker session.</StatusText>
          {range('threshold', 'Minimum similarity', 30, 95, '%')}
          {range('margin', 'Minimum lead over next match', 0, 40, '%')}
          <Button onClick={openSpeakers}>Browse voice models</Button>
          <Disclosure title="Import a speaker model"><div className="stack">
            <Field label="Expected SHA-256"><Input value={sha256} maxLength={64} onChange={e => setSha(e.target.value)} /></Field>
            <Field label="License"><Input value={license} maxLength={120} onChange={e => setLicense(e.target.value)} /></Field>
            <Button disabled={!/^[a-f0-9]{64}$/i.test(sha256) || !license.trim()} onClick={() =>
              void command('captions.import', { sha256, license }).then(id => { if (id) { listModels(); update({ speakerModel: id }); } }).catch(() => {})}>Choose ONNX file</Button>
          </div></Disclosure>
        </>}
      </div></Card>
    </div>}
    {tab === 'indicator' && <div className="split-grid">
      <Card title="On-screen names"><div className="stack">
        {select('visual', 'Indicator location', [['game', (state.game || 'Game chat') + ' · bottom left'], ['party', 'Xbox Party Overlay'], ['custom', 'Custom region'], ['off', 'Off · audio only']])}
        {s.visual !== 'off' && <>
          {s.visual === 'custom' && <div className="form-grid">{region('left', 'Left', 'width')}{region('top', 'Top', 'height')}
            {region('width', 'Width', 'left')}{region('height', 'Height', 'top')}</div>}
          <div className="row"><Button onClick={() => run('preview', { show: true })}>Preview region for 30 seconds</Button>
            <Button onClick={() => run('preview', { show: false })}>Hide preview</Button></div>
          <StatusText>The box appears over the player or captured window. Include the speaking icon and the full name.</StatusText>
          {toggle('requireIndicator', 'Only caption voices with a visible indicator')}
        </>}
      </div></Card>
      {s.visual !== 'off' && <Card title="Indicator timing"><div className="stack">
        {range('lead', 'Look before speech', 0, 1000, ' ms', 50)}
        {range('lag', 'Look after speech', 0, 1000, ' ms', 50)}
        {range('hold', 'Hold a fading name', 0, 2000, ' ms', 50)}
      </div></Card>}
    </div>}
    {tab === 'appearance' && <div className="split-grid">
      <Card title="Caption text"><div className="stack">
        {select('font', 'Font', choices(['Segoe UI', 'Arial', 'Verdana', 'Consolas']))}
        {range('size', 'Font size', 14, 56, ' px')}{toggle('bold', 'Bold')}{toggle('outline', 'Outline')}
        {select('background', 'Background', choices(['Black', 'Navy', 'White']))}
        {select('ink', 'Text color', choices(s.background === 'White' ? ['Black'] : ['White', 'Yellow', 'Cyan']))}
        {range('textOpacity', 'Text opacity', 30, 100, '%')}
        {range('opacity', 'Background opacity', 0, 100, '%')}{toggle('accents', 'Color speaker names')}
      </div></Card>
      <Card title="Player placement"><div className="stack">
        {select('position', 'Position', [['bottom', 'Bottom center'], ['top', 'Top center'], ['custom', 'Custom safe zone']])}
        {s.position === 'custom' && <>{range('x', 'Horizontal position', 0, 100, '%')}{range('y', 'Vertical position', 0, 100, '%')}</>}
        {range('lines', 'Maximum lines', 2, 4)}{range('fade', 'Hide after', 2, 30, ' s')}
      </div></Card>
    </div>}
  </div>;
}
