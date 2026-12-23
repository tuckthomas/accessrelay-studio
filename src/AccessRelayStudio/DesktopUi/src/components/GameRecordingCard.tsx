import { useCallback, useEffect, useState } from 'react';
import { isMoving, movedAway, movesFor, useRecordingFolders } from '../hooks/useRecordingFolders';
import { MoveButton, MoveStatus } from './RecordingFolders';
import { duration, gigabytes, timeLeft } from './recordingFormat';
import { Button, Card, ConfirmDialog, DataTable, EmptyState, Icon, KeyValueList, Notice, StatusText } from '../ui';

interface Recording {
  id: string; startedUtc: string; source: string; seconds: number; bytes: number;
  width: number; height: number; recording: boolean; interrupted: boolean;
}
interface RecordingLibrary { folder: string; freeBytes?: number | null; reservedBytes: number; totalBytes: number; recordings: Recording[] }

export function GameRecordingCard({ status, command, openSettings }: { status: any; command: (action: string, args?: any) => Promise<any>; openSettings?: () => void }) {
  const folders = useRecordingFolders();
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
  // The list changes when a recording begins, when it is saved, and when it leaves this PC.
  const moves = movesFor(folders, 'recordings');
  const onThisPc = [...moves.values()].filter(move => move.onThisPc).length;
  useEffect(() => { void refresh(); }, [refresh, current?.id, current?.isFinished, onThisPc]);

  async function run(action: string, args?: any) {
    setError(''); setBusy(action);
    try {
      const next = await command(action, args);
      if (next?.recordings) setLibrary(next);
    } catch (e) { setError(message(e)); }
    finally { setBusy(''); }
  }

  const free = active ? current.freeBytes : library?.freeBytes;
  const showMoves = !!folders.state?.folders.recordings || moves.size > 0;
  const here = new Set(library?.recordings.map(item => item.id));
  const rows = [
    ...(library?.recordings ?? []).map(item => ({ ...item, onThisPc: true })),
    ...movedAway(moves).filter(move => !here.has(move.id)).map(move => ({
      id: move.id, startedUtc: move.startedUtc, source: move.source, seconds: move.seconds, bytes: move.bytes, width: 0, height: 0,
      recording: false, interrupted: false, onThisPc: false })),
  ].sort((a, b) => b.startedUtc.localeCompare(a.startedUtc));
  const copied = removing && moves.get(removing.id)?.state === 'moved';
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
        {openSettings && <Button onClick={openSettings}>Recording settings</Button>}
      </div>
      {!active && !status?.available && <StatusText>Connect to your Xbox or choose a game window to record.</StatusText>}
      {current && <StatusText live tone={current.failed ? 'danger' : 'muted'}>{current.message}</StatusText>}
      {active && <StatusText>{duration(current.seconds)} · {gigabytes(current.bytes)}{current.height > 0 ? ` · ${current.width}×${current.height}` : ''}</StatusText>}
      {current?.missedFrames > 0 && <StatusText tone="warning">{current.missedFrames} pictures were missed because the drive could not keep up.</StatusText>}
      {(error || folders.error) && <Notice tone="danger">{error || folders.error}</Notice>}
      {library && <>
        <KeyValueList items={[
          { label: 'Folder', value: library.folder },
          { label: 'Used by recordings', value: gigabytes(library.totalBytes) },
          { label: 'Free on this drive', value: free == null ? 'Unavailable'
            : `${gigabytes(free)}, ${timeLeft(free, library.reservedBytes, active ? current : null)} of recording` },
        ]} />
        {rows.length === 0
          ? <EmptyState title="No recordings yet" description="Recorded games appear here." icon="folder" />
          : <DataTable caption="Saved recordings" headers={['Recorded', 'Source', 'Length', 'Size', ...(showMoves ? ['Saved in'] : []), 'Actions']} rows={rows.map(item => {
            const when = new Date(item.startedUtc).toLocaleString(), move = moves.get(item.id);
            return { key: item.id, cells: [
              when, item.source || 'Unknown',
              item.recording ? 'Recording now' : duration(item.seconds) + (item.interrupted ? ' (interrupted)' : ''),
              gigabytes(item.recording ? current?.bytes ?? item.bytes : item.bytes),
              ...(showMoves ? [<MoveStatus move={move} folders={folders} />] : []),
              <div className="button-group">
                {item.onThisPc && <Button aria-label={`Open the recording from ${when}`} onClick={() => void run('gameRecordOpen', { id: item.id })}>Open</Button>}
                <MoveButton id={item.id} kind="recordings" when={when} move={move} folders={folders} disabled={item.recording} />
                {item.onThisPc && <Button variant="danger" disabled={item.recording || isMoving(move)} aria-label={`Delete the recording from ${when}`} onClick={() => setRemoving(item)}>Delete</Button>}
              </div>,
            ] };
          })} />}
      </>}
    </div>
    <ConfirmDialog open={removing !== null} title="Delete this recording?" confirmLabel="Delete recording"
      description={removing ? `The recording from ${new Date(removing.startedUtc).toLocaleString()} (${gigabytes(removing.bytes)}) will be permanently deleted from this PC. It does not go to the Recycle Bin.${copied ? ' The copy in your chosen folder stays.' : ''}` : ''}
      onClose={() => setRemoving(null)}
      onConfirm={async () => { if (removing) setLibrary(await command('gameRecordDelete', { id: removing.id })); }} />
  </Card>;
}
