import { useCallback, useEffect, useState } from 'react';
import { desktop } from '../../api';
import { MoveButton, MoveFolder, MoveStatus } from '../../components/RecordingFolders';
import { gigabytes } from '../../components/recordingFormat';
import { movedAway, movesFor, useRecordingFolders } from '../../hooks/useRecordingFolders';
import { Button, Card, DataTable, EmptyState, KeyValueList, Notice, type PageProps } from '../../ui';
import { DiagnosticsPanel } from '../DiagnosticsPanel';
import { StreamHistorySettings } from './StreamHistorySettings';
import { HistoryStorage } from './HistoryStorage';

interface DiagnosticRecording { id: string; startedUtc: string; shots: number; bytes: number; recording: boolean }
interface Library { folder: string; freeBytes?: number | null; totalBytes: number; recordings: DiagnosticRecording[] }

export function DiagnosticsSettings({ command }: Pick<PageProps, 'command'>) {
  const folders = useRecordingFolders();
  const [library, setLibrary] = useState<Library | null>(null);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const run = useCallback(async (action: string, args?: object) => {
    setBusy(action); setError('');
    try { const next = await desktop.command('vision.' + action, args); if (next?.recordings) setLibrary(next); }
    catch (reason) { setError(reason instanceof Error ? reason.message : 'Studio could not finish that action.'); }
    finally { setBusy(''); }
  }, []);
  const moves = movesFor(folders, 'diagnostics');
  const onThisPc = [...moves.values()].filter(move => move.onThisPc).length;
  useEffect(() => { void run('diagnosticList'); }, [run, onThisPc]);
  const showMoves = !!folders.state?.folders.diagnostics || moves.size > 0;
  const recordings = library?.recordings ?? [];
  const here = new Set(recordings.map(item => item.id));
  const rows = [
    ...recordings.map(item => ({ id: item.id, startedUtc: item.startedUtc, shots: String(item.shots), bytes: item.bytes, recording: item.recording, onThisPc: true })),
    ...movedAway(moves).filter(move => !here.has(move.id))
      .map(move => ({ id: move.id, startedUtc: move.startedUtc, shots: '', bytes: move.bytes, recording: false, onThisPc: false })),
  ].sort((a, b) => b.startedUtc.localeCompare(a.startedUtc));
  return <>
    <Card title="Record to" description="Use a folder on this PC, so a slow connection cannot interrupt a recording.">
      <div className="stack">
        {library && <KeyValueList items={[
          { label: 'Folder', value: library.folder },
          { label: 'Used by diagnostics', value: gigabytes(library.totalBytes) },
          { label: 'Free on this drive', value: library.freeBytes == null ? 'Unavailable' : gigabytes(library.freeBytes) },
        ]} />}
        <div className="button-group">
          <Button busy={busy === 'diagnosticFolder'} onClick={() => void run('diagnosticFolder')}>Change folder…</Button>
          <Button onClick={() => void run('diagnosticOpen')}>Open folder</Button>
        </div>
        {error && <Notice tone="danger">{error}</Notice>}
      </div>
    </Card>
    <Card title="Move finished diagnostics"><MoveFolder kind="diagnostics" folders={folders} /></Card>
    <Card title="Diagnostic recordings" description="Shot clips and timing details from Record diagnostics.">
      <div className="stack">
        {library && (rows.length === 0
          ? <EmptyState title="No diagnostic recordings yet" description="Recorded diagnostics appear here." icon="folder" />
          : <DataTable caption="Diagnostic recordings" headers={['Recorded', 'Shots', 'Size', ...(showMoves ? ['Saved in'] : []), 'Actions']} rows={rows.map(item => {
            const when = new Date(item.startedUtc).toLocaleString(), move = moves.get(item.id);
            return { key: item.id, cells: [
              when, item.recording ? 'Recording now' : item.shots, gigabytes(item.bytes),
              ...(showMoves ? [<MoveStatus move={move} folders={folders} />] : []),
              <div className="button-group">
                {item.onThisPc && <Button aria-label={`Open the diagnostics from ${when}`} onClick={() => void run('diagnosticOpen', { id: item.id })}>Open</Button>}
                <MoveButton id={item.id} kind="diagnostics" when={when} move={move} folders={folders} disabled={item.recording} />
              </div>,
            ] };
          })} />)}
      </div>
    </Card>
    <DiagnosticsPanel command={command} />
    <HistoryStorage />
    <StreamHistorySettings />
  </>;
}
