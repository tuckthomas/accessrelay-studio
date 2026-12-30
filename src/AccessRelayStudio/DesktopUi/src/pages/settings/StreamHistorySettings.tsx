import { useEffect, useRef, useState } from 'react';
import { desktop } from '../../api';
import {
  Button, Card, ConfirmDialog, DataTable, Disclosure, Field, Input, KeyValueList, Select, SelectOption, StatusText, Toggle,
} from '../../ui';

interface Policy { enabled: boolean; detailDays: number; summaryDays: number; eventDays: number; budgetMiB: number }
interface Expiry { samples: number; events: number; summaries: number; bytes: number }
type Metric = number | null;
interface Connection {
  id: string; startedUtc: string; endedUtc: string | null; endReason: string | null; previous: string | null;
  settings: Record<string, string | number>; scheduled: number; samples: number; seconds: number;
  lost: Metric; repaired: Metric; dropped: Metric; overruns: Metric; fps: Metric; rtt: Metric;
}
interface Reading {
  interval: number; utc: string; fps: Metric; rtt: Metric; jitter: Metric; decode: Metric; gap: Metric; lost: Metric;
  quality: string; stale: boolean; age: Metric;
}
interface Comparison {
  id: string; retained: number; stale: number; rttCount: number; rttP50: Metric; rttP95: Metric; rttP99: Metric;
  jitterP95: Metric; decodeP95: Metric; longestGap: Metric; handoffWorstP95: Metric; handoffWorstP99: Metric;
  missing: Array<{first: number; last: number}>; rows: Reading[];
  events: Array<{utc: string; kind: string; reason: string | null; outcome: string | null; retries: Metric; duration: Metric}>;
  shots: Array<{utc: string; join: string; interval: Metric; evidence: number; sequence: number; provider: string | null}>;
}
interface Result {
  state: string; policy: Policy; bytes: number; permitted: boolean; sessions: Connection[]; comparisons: Comparison[];
}
const number = (n: Metric, unit = '') => n == null ? '—' : n.toLocaleString(undefined,
  {maximumFractionDigits: unit === ' ms' && Math.abs(n) < 1 ? 4 : 2}) + unit;
const date = (utc: string) => new Date(utc).toLocaleString();
const words = (value?: string | null) => value ? value.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase() : '—';
const bytes = (n: number) => number(n / (1024 * 1024), ' MiB');
const removed = (e: Expiry) => [e.samples + (e.samples === 1 ? ' sample' : ' samples'),
  e.events + (e.events === 1 ? ' event' : ' events'), e.summaries + (e.summaries === 1 ? ' summary' : ' summaries')].join(', ');
const selection = (connection: Connection) => date(connection.startedUtc) + (connection.previous ? ' · reconnect' : '');

function SessionTable({ selected }: { selected: {connection: Connection; data: Comparison}[] }) {
  const measures: Array<[string, (c: Connection, d: Comparison) => string]> = [
    ['Connection end', c => c.endReason ? words(c.endReason) : 'Live'],
    ['Video', c => [c.settings?.resolution, c.settings?.frameRate, c.settings?.decoder].filter(Boolean).join(' · ') || '—'],
    ['Stream buffer', c => number(Number(c.settings?.streamBufferMs) || null, ' ms')],
    ['Playback measured', c => number(c.seconds / 60, ' min')],
    ['Intervals kept / scheduled', (c, d) => d.retained + ' / ' + c.scheduled],
    ['Mean FPS', c => number(c.fps)],
    ['Mean round trip', c => number(c.rtt, ' ms')],
    ['Round trip p50 / p95 / p99 (ms)', (_, d) => [d.rttP50, d.rttP95, d.rttP99].map(n => number(n)).join(' / ')],
    ['Jitter p95', (_, d) => number(d.jitterP95, ' ms')],
    ['Decode p95', (_, d) => number(d.decodeP95, ' ms')],
    ['Longest decode gap', (_, d) => number(d.longestGap, ' ms')],
    ['Worst controller handoff p95', (_, d) => number(d.handoffWorstP95, ' ms')],
    ['Worst controller handoff p99', (_, d) => number(d.handoffWorstP99, ' ms')],
    ['Packets lost / repaired', c => number(c.lost) + ' / ' + number(c.repaired)],
    ['Frames dropped / display overruns', c => number(c.dropped) + ' / ' + number(c.overruns)],
    ['Stale measurements', (_, d) => number(d.stale)],
  ];
  return <DataTable caption="Compare streaming sessions" headers={['Measurement', ...selected.map(s => selection(s.connection))]}
    rows={measures.map(([name, read]) => ({key: name, cells: [name, ...selected.map(s => read(s.connection, s.data))]}))} />;
}

function StreamDetail({ data, onOpen }: { data: Comparison; onOpen: (id: string, sequence: number) => void }) {
  return <>
    {data.missing.length > 0 && <StatusText tone="warning">Unavailable intervals include {data.missing.map(m => m.first === m.last ? m.first : m.first + '–' + m.last).join(', ')}.</StatusText>}
    <Disclosure title="Interval details" meta={data.rows.length + ' on this page'}>
      {!data.rows.length ? <StatusText>No readings in this time range.</StatusText> :
        <DataTable caption="Ten-second readings" headers={['Interval', 'Time', 'Quality', 'FPS', 'RTT (ms)', 'Jitter (ms)', 'Decode (ms)', 'Gap (ms)', 'Lost', 'Age (ms)']}
          rows={data.rows.map(r => ({key: String(r.interval), cells: [r.interval, date(r.utc), words(r.quality) + (r.stale ? ' · stale' : ''),
            number(r.fps), number(r.rtt), number(r.jitter), number(r.decode), number(r.gap), number(r.lost), number(r.age)]}))} />}
    </Disclosure>
    <Disclosure title="Connection events" meta="Latest 50 changes and retries">
      {!data.events.length ? <StatusText>No connection events retained.</StatusText> :
        <DataTable caption="Connection history" headers={['Time', 'Event', 'Outcome', 'Reason', 'Retries', 'Duration']}
          rows={data.events.map((e, i) => ({key: String(i), cells: [date(e.utc), words(e.kind), words(e.outcome), words(e.reason), number(e.retries), number(e.duration, ' ms')]}))} />}
    </Disclosure>
    <Disclosure title="Shots and evidence" meta="This range and unmatched attempts">
      {!data.shots.length ? <StatusText>No matching attempts in this range.</StatusText> :
        <DataTable caption="Captured attempts" headers={['Recorded', 'Stream interval', 'Vision provider', 'Evidence']}
          rows={data.shots.map(s => ({key: String(s.sequence), cells: [date(s.utc), s.join === 'matched' ? number(s.interval) : 'Gap', s.provider ?? '—',
            s.evidence > 0 ? <Button aria-label={'Open evidence for ' + date(s.utc)} onClick={() => onOpen(data.id, s.sequence)}>Open</Button> : 'Unavailable']}))} />}
    </Disclosure>
  </>;
}

export function StreamHistorySettings() {
  const [result, setResult] = useState<Result>();
  const [draft, setDraft] = useState<Policy>();
  const [pending, setPending] = useState<{ clear: boolean; expiry: Expiry }>();
  const [left, setLeft] = useState<string>(), [right, setRight] = useState<string>();
  const [from, setFrom] = useState(0), [revision, refresh] = useState(0);
  const [error, setError] = useState(''), [busy, setBusy] = useState(false);
  const rev = useRef(0);
  useEffect(() => desktop.subscribe(event => {
    if (event.type === 'diagnosticsChanged') refresh(n => n + 1);
  }), []);
  useEffect(() => {
    const id = ++rev.current;
    void desktop.command('vision.streamHistory', { left, right, from }).then((value: Result | null) => {
      if (id !== rev.current) return;
      if (value?.state !== 'ready') { setResult(undefined); return; }
      setResult(value);
      setDraft(d => d && value.permitted ? d : value.policy);
    }).catch(() => { if (id === rev.current) setError('Could not load stream history.'); });
    return () => { rev.current++; };
  }, [left, right, from, revision]);
  const first = left ?? result?.sessions[0]?.id;
  const second = right ?? result?.sessions.find(s => s.id !== first)?.id;
  const selected = [first, second]
    .filter((id, i, all) => id && all.indexOf(id) === i).flatMap(id => {
      const connection = result?.sessions.find(s => s.id === id), data = result?.comparisons.find(d => d.id === id);
      return connection && data ? [{connection, data}] : [];
    });

  async function update(clear: boolean, apply: boolean) {
    setBusy(true); setError('');
    try {
      const next = await desktop.command(apply ? 'vision.streamApply' : 'vision.streamPreview', { policy: clear ? result?.policy : draft, clear });
      if (next?.state !== 'ready') throw new Error('Check the retention periods and storage limit.');
      if (apply) {
        setPending(undefined); setDraft(undefined); refresh(n => n + 1);
        if (clear) { setLeft(undefined); setRight(undefined); setFrom(0); }
      } else setPending({clear, expiry: next.expiry});
    } catch (reason) { setError(reason instanceof Error ? reason.message : 'Could not update stream history.'); }
    finally { setBusy(false); }
  }
  async function open(id: string, sequence: number) {
    setError('');
    try {
      const response = await desktop.command('vision.streamOpen', { connectionId: id, sequence });
      if (!response?.opened) setError('This evidence is no longer available.');
    } catch { setError('Could not open this evidence.'); }
  }
  const max = Math.max(0, ...selected.map(s => s.connection.scheduled));
  const fields: Array<[Exclude<keyof Policy, 'enabled'>, string]> = [
    ['detailDays', 'Detailed samples (days)'], ['eventDays', 'Connection events (days)'],
    ['summaryDays', 'Connection summaries (days)'], ['budgetMiB', 'Sample and event budget (MiB)'],
  ];
  return <>
    <Card title="Stream history" description="Save playback and capture measurements locally. No video, audio, sign-in details or controller inputs are copied.">
      <div className="stack">
        {error && <StatusText tone="danger" live>{error}</StatusText>}
        {!result && <StatusText>Stream history is unavailable.</StatusText>}
        {result && draft && <>
          {!result.permitted && <StatusText>Enable recent diagnostic reports above to use stream history.</StatusText>}
          <Toggle label="Collect stream and vision history" checked={draft.enabled} disabled={!result.permitted || busy}
            description="Starts with the next connection. Turning this off stops collection and keeps existing measurements until they expire."
            onChange={enabled => setDraft({...draft, enabled})} />
          <KeyValueList items={[{label: 'Stored sample and event data', value: bytes(result.bytes)}]} />
          <Disclosure title="Retention limits">
            <div className="stack">
              {fields.map(([field, label]) => <Field key={field} label={label}><Input type="number" min={1} max={field === 'budgetMiB' ? 4096 : 3650}
                value={draft[field] || ''} onChange={e => setDraft({...draft, [field]: Number(e.currentTarget.value)})} /></Field>)}
              <StatusText>Keep summaries at least as long as samples and events. The budget counts stored payloads and their searchable fields. Oldest details expire first.</StatusText>
            </div>
          </Disclosure>
          <div className="button-group">
            <Button disabled={busy || !result.permitted} onClick={() => void update(false, false)}>Preview changes</Button>
            <Button variant="danger" disabled={busy || !result.sessions.length && !result.bytes} onClick={() => void update(true, false)}>Clear stream history</Button>
          </div>
          {pending && <ConfirmDialog open title={pending.clear ? 'Clear stream history?' : 'Apply stream history settings?'}
            description={removed(pending.expiry) + ' will be removed (' + bytes(pending.expiry.bytes) +
              '). Shots, clips and recordings stay in place.'}
            confirmLabel={pending.clear ? 'Clear history' : 'Apply settings'} onClose={() => setPending(undefined)}
            onConfirm={() => update(pending.clear, true)} />}
        </>}
      </div>
    </Card>
    {!!result?.sessions.length && <Card title="Compare streams" description="A gap shows missing or expired coverage. Events near a shot do not establish what caused the outcome."
      actions={<Button onClick={() => refresh(n => n + 1)}>Refresh</Button>}>
      <div className="stack">
        {(['First stream', 'Second stream'] as const).map((label, index) => <Field key={label} label={label}>
          <Select value={(index ? second : first) ?? ''} onValueChange={value => {
            if (index) setRight(value); else setLeft(value);
            setFrom(0);
          }}>
            {result.sessions.map(c => <SelectOption key={c.id} value={c.id}>{selection(c)}</SelectOption>)}
          </Select>
        </Field>)}
        <SessionTable selected={selected} />
        <StatusText>Means include expired readings. Percentiles use retained intervals only. A dash means no measurement.</StatusText>
        <div className="button-group">
          <Button disabled={from === 0} onClick={() => setFrom(Math.max(0, from - 60))}>Earlier intervals</Button>
          <Button disabled={from + 60 >= max} onClick={() => setFrom(from + 60)}>Later intervals</Button>
        </div>
        {max > 0 && <StatusText live>Intervals {from}–{Math.min(from + 59, max - 1)} of {max}, starting at zero</StatusText>}
        {selected.map(({connection, data}) => <section className="stack" key={connection.id} aria-label={selection(connection)}>
          <strong>{selection(connection)}</strong>
          <StreamDetail data={data} onOpen={open} />
        </section>)}
      </div>
    </Card>}
  </>;
}
