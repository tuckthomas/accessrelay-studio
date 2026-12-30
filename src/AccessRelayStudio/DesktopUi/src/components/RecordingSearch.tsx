import { useState } from 'react';
import { desktop } from '../api';
import { Button, Card, DataTable, Field, Input, Select, SelectOption, StatusText } from '../ui';
import { gigabytes } from './recordingFormat';

interface Item {
  id: string; kind: string; title: string; startedUtc: string; availability: string; bytes: number; clips: number;
}

const states: Record<string, string> = {
  local: 'On this PC', archived: 'Archived', offline: 'Drive offline', partial: 'Partial', missing: 'Missing', expired: 'Expired',
};

export function RecordingSearch() {
  const [search, setSearch] = useState('');
  const [availability, setAvailability] = useState('');
  const [rows, setRows] = useState<Item[]>();
  const [busy, setBusy] = useState(false);
  const [status, setStatus] = useState('');

  async function request(action: string, args: object) {
    const reply = await desktop.command('vision.' + action, args);
    if (reply?.state !== 'ready') throw new Error(reply?.reason === 'locked'
      ? 'The recording scan waits until gameplay stops.' : 'The recording index is unavailable.');
    return reply;
  }

  async function perform(action: 'search' | 'refresh' | 'open', row?: Item) {
    setBusy(true);
    setStatus('');
    try {
      if (action === 'open' && row) {
        const linked = await request('historyEvidence', { id: 'recording/' + row.id });
        const match = linked.items.find((item: { availability: string }) => ['local', 'archived'].includes(item.availability));
        if (!match || !(await request('historyEvidenceOpen', { evidenceId: match.evidenceId, as: 'folder' })).opened)
          setStatus('No accessible file remains. Check the drive and refresh the index.');
        return;
      }
      if (action === 'refresh') await request('historyCatalogRefresh', {});
      const result = await request('historyRecordings', { search, availability, limit: 100 });
      setRows(result.items);
      if (result.items.length === 100) setStatus('Showing the latest 100 matches. Narrow the search for older recordings.');
      if (result.items.length === 0) setStatus('No matching recordings.');
    } catch (e) { setStatus(e instanceof Error ? e.message : 'The search could not finish.'); }
    finally { setBusy(false); }
  }

  return <Card title="Find recordings and diagnostics">
    <div className="stack">
      <Field label="Game, recording ID or UTC date"><Input value={search} onChange={event => setSearch(event.target.value)}
        onKeyDown={event => { if (event.key === 'Enter' && !busy) void perform('search'); }} /></Field>
      <Field label="Availability">
        <Select value={availability} onValueChange={setAvailability}>
          <SelectOption value="">All locations</SelectOption>
          {Object.entries(states).map(([value, label]) => <SelectOption key={value} value={value}>{label}</SelectOption>)}
        </Select>
      </Field>
      <div className="button-group">
        <Button disabled={busy} onClick={() => void perform('search')}>Search recordings</Button>
        <Button disabled={busy} onClick={() => void perform('refresh')}>Refresh index</Button>
      </div>
      {status && <StatusText live>{status}</StatusText>}
      {!!rows?.length && <DataTable caption="Recording search results" headers={['Recorded', 'Game', 'Type', 'Availability', 'Size', 'Action']}
        rows={rows.map(row => ({ key: row.id, cells: [
          new Date(row.startedUtc).toLocaleString(), row.title || row.id, row.kind === 'recordings' ? 'Game' : 'Diagnostics · ' + row.clips + ' clips',
          states[row.availability] ?? 'Unknown', gigabytes(row.bytes),
          <Button aria-label={'Open folder for ' + row.id} disabled={busy || !['local', 'archived'].includes(row.availability)}
            onClick={() => void perform('open', row)}>Open folder</Button>,
        ] }))} />}
    </div>
  </Card>;
}
