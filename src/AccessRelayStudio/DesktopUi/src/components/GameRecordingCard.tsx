import { useCallback, useEffect, useState } from 'react';
import { Button, Card, ConfirmDialog, DataTable, EmptyState, Icon, KeyValueList, Notice, StatusText } from '../ui';

interface Recording {
  id: string; startedUtc: string; source: string; seconds: number; bytes: number;
  width: number; height: number; recording: boolean; interrupted: boolean;
}
interface RecordingLibrary { folder: string; freeBytes?: number | null; reservedBytes: number; totalBytes: number; recordings: Recording[] }

const gigabytes = (bytes: number) => bytes < 1e8 ? `${(bytes / 1e6).toFixed(0)} MB` : `${(bytes / 1e9).toFixed(1)} GB`;
export function duration(seconds: number) {
  const whole = Math.max(0, Math.floor(seconds));
  const [h, m, s] = [Math.floor(whole / 3600), Math.floor(whole / 60) % 60, whole % 60];
  return h ? `${h}:${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}` : `${m}:${String(s).padStart(2, '0')}`;
}
/** Uses the rate of this recording. Before it has one, the usual Xbox rate of 11.5 GB an hour. */
export function timeLeft(freeBytes: number, reservedBytes: number, current?: { seconds: number; bytes: number } | null) {
  const rate = current && current.seconds > 10 ? current.bytes / current.seconds : 11.5e9 / 3600;
  const minutes = Math.floor(Math.max(0, freeBytes - reservedBytes) / rate / 60);
  return minutes >= 120 ? `about ${Math.floor(minutes / 60)} hours` : `about ${minutes} minutes`;
}

export function GameRecordingCard({ status, command }: { status: any; command: (action: string, args?: any) => Promise<any> }) {
  const [library, setLibrary] = useState<RecordingLibrary | null>(null);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const [removing, setRemoving] = useState<Recording | null>(null);
  const current = status?.current;
  const active = !!current && !current.isFinished;
  const message = (e: unknown) => e instanceof Error ? e.message : String(e);

  const refresh = useCallback(async () => {
    try { setLibrary(await command('gameRecordList')); }
    catch (e) { setError(message(e)); }
  }, [command]);
  // The list changes when a recording begins and when it is saved.
  useEffect(() => { void refresh(); }, [refresh, current?.id, current?.isFinished]);

  async function run(action: string, args?: any) {
    setError(''); setBusy(action);
    try {
      const next = await command(action, args);
      if (next?.recordings) setLibrary(next);
    } catch (e) { setError(message(e)); }
    finally { setBusy(''); }
  }

  const free = active ? current.freeBytes : library?.freeBytes;
  return <Card title="Game recording">
    <div className="stack">
      <p className="subtle">
        Record a whole game at full quality, with your controller input beside it. Recording continues when you stop the preview or turn assistance off. Sound is not recorded.
      </p>
      <div className="button-group">
        <Button active={active} aria-pressed={undefined} busy={busy === 'gameRecordStart' || !!status?.starting}
          disabled={active ? !current.isRecording : !status?.available}
          onClick={() => void run(active ? 'gameRecordStop' : 'gameRecordStart')}>
          <Icon name={active ? 'stop' : 'play'} size={17} />{active ? 'Stop recording' : 'Record game'}
        </Button>
        <Button onClick={() => void run('gameRecordOpen')}>Open folder</Button>
        <Button disabled={active} busy={busy === 'gameRecordFolder'} onClick={() => void run('gameRecordFolder')}>Change folder…</Button>
      </div>
      {!active && !status?.available && <StatusText>Connect to your Xbox or choose a game window to record.</StatusText>}
      {current && <StatusText live tone={current.failed ? 'danger' : 'muted'}>{current.message}</StatusText>}
      {active && <StatusText>{duration(current.seconds)} · {gigabytes(current.bytes)}{current.height > 0 ? ` · ${current.width}×${current.height}` : ''}</StatusText>}
      {current?.missedFrames > 0 && <StatusText tone="warning">{current.missedFrames} pictures were missed because the drive could not keep up.</StatusText>}
      {error && <Notice tone="danger">{error}</Notice>}
      {library && <>
        <KeyValueList items={[
          { label: 'Folder', value: library.folder },
          { label: 'Used by recordings', value: gigabytes(library.totalBytes) },
          { label: 'Free on this drive', value: free == null ? 'Unavailable'
            : `${gigabytes(free)}, ${timeLeft(free, library.reservedBytes, active ? current : null)} of recording` },
        ]} />
        <StatusText>Studio never deletes a recording by itself. It stops recording when {gigabytes(library.reservedBytes)} is left on the drive.</StatusText>
        {library.recordings.length === 0
          ? <EmptyState title="No recordings yet" description="Recorded games appear here." icon="folder" />
          : <DataTable caption="Saved recordings" headers={['Recorded', 'Source', 'Length', 'Size', 'Actions']} rows={library.recordings.map(item => ({
            key: item.id, cells: [
              new Date(item.startedUtc).toLocaleString(), item.source || 'Unknown',
              item.recording ? 'Recording now' : duration(item.seconds) + (item.interrupted ? ' (interrupted)' : ''),
              gigabytes(item.recording ? current?.bytes ?? item.bytes : item.bytes),
              <div className="button-group">
                <Button aria-label={`Open the recording from ${new Date(item.startedUtc).toLocaleString()}`} onClick={() => void run('gameRecordOpen', { id: item.id })}>Open</Button>
                <Button variant="danger" disabled={item.recording} aria-label={`Delete the recording from ${new Date(item.startedUtc).toLocaleString()}`} onClick={() => setRemoving(item)}>Delete</Button>
              </div>,
            ],
          }))} />}
      </>}
    </div>
    <ConfirmDialog open={removing !== null} title="Delete this recording?" confirmLabel="Delete recording"
      description={removing ? `The recording from ${new Date(removing.startedUtc).toLocaleString()} (${gigabytes(removing.bytes)}) will be permanently deleted. It does not go to the Recycle Bin.` : ''}
      onClose={() => setRemoving(null)}
      onConfirm={async () => { if (removing) setLibrary(await command('gameRecordDelete', { id: removing.id })); }} />
  </Card>;
}
