import { useEffect, useState } from 'react';
import { desktop } from '../../api';
import { Button, Card, ConfirmDialog, KeyValueList, StatusText } from '../../ui';

type Owner = { id: string; name: string; count: number };
type Overview = { state: string; reason?: string; owners?: Owner[]; bytes?: number; backlog?: number;
  lostEvents?: number; droppedSamples?: number; failedWrites?: number; recoveryPending?: boolean; gaps?: number;
  malformed?: number; unclassified?: number };

export function HistoryStorage() {
  const [info, set] = useState<Overview>();
  const [pending, choose] = useState<Owner>();
  const [busy, lock] = useState(false);
  const [message, notice] = useState('');
  useEffect(() => {
    let active = true;
    void desktop.command('vision.historyOverview').then(r => { if (active) set(r); })
      .catch(() => { if (active) set({state:'unavailable'}); });
    return () => { active = false; };
  }, []);
  async function run(action: string, args?: object) {
    lock(true);
    notice('');
    choose(undefined);
    try {
      const result = await desktop.command('vision.' + action, args);
      if (result?.state !== 'ready' && action !== 'historyOverview')
        throw new Error(result?.reason === 'busy' ? 'Stop gameplay and wait for import to finish first.' : 'The requested history operation is unavailable.');
      set(action === 'historyOverview' ? result : await desktop.command('vision.historyOverview'));
      if (result?.fileName) notice('Backup saved as ' + result.fileName + '.');
      if (action === 'historyClearOwner') notice('Saved entries and their links were cleared. Original files are unchanged.');
    } catch (e) { notice(e instanceof Error ? e.message : 'History is unavailable.'); }
    finally { lock(false); }
  }
  if (!info) return null;
  const ready = info.state === 'ready';
  return <Card title="Gameplay history" description="Indexed history stays on this PC. Backups include the database and exclude recording files.">
    <div className="stack">
      <KeyValueList items={[
        {label:'Database',value:ready ? 'Ready' : info.state === 'importing' ? 'Importing' : info.state === 'off' ? 'Off' : 'Unavailable'},
        {label:'Storage including pending writes',value:((info.bytes ?? 0) / 1048576).toFixed(1) + ' MiB'},
        {label:'Waiting to save',value:String(info.backlog ?? 0)},
        {label:'Dropped samples / lost events',value:(info.droppedSamples ?? 0) + ' / ' + (info.lostEvents ?? 0)},
        {label:'Write failures / recorded gaps',value:(info.failedWrites ?? 0) + ' / ' + (info.gaps ?? 0)},
        {label:'Malformed rows / unclassified attempts',value:(info.malformed ?? 0) + ' / ' + (info.unclassified ?? 0)},
      ]}/>
      {info.recoveryPending && <StatusText tone="warning">Recovery is pending. Studio will retry saved events at the next start.</StatusText>}
      <div className="button-group">
        <Button disabled={busy} onClick={() => void run('historyOverview')}>Refresh history</Button>
        <Button disabled={!ready || busy} onClick={() => void run('historyBackup')}>Save database backup</Button>
        <Button disabled={!ready || busy} onClick={() => void run('historyOpenFolder')}>Open history folder</Button>
      </div>
      {info.owners?.map(owner => <div className="button-group" key={owner.id}>
        <Button variant="danger" disabled={!ready || busy || !owner.count} onClick={() => choose(owner)}>
          Clear {owner.name} history ({owner.count.toLocaleString()})
        </Button>
      </div>)}
      {pending && <ConfirmDialog open title={'Clear ' + pending.name + ' history?'}
        description={'Remove ' + pending.count.toLocaleString() + ' saved events, reviews and changes from the index. Original files, backups, recordings and current timing settings stay in place. Cleared entries will be skipped during import.'}
        confirmLabel="Clear history" onClose={() => choose(undefined)}
        onConfirm={() => void run('historyClearOwner', {owner:pending.id, count:pending.count, confirmed:true})}/>}
      {message && <StatusText live>{message}</StatusText>}
    </div>
  </Card>;
}
