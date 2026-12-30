import { useCallback, useEffect, useState } from 'react';
import { desktop } from '../../api';
import { MoveFolder } from '../../components/RecordingFolders';
import { RecordingSearch } from '../../components/RecordingSearch';
import { gigabytes, timeLeft } from '../../components/recordingFormat';
import { useRecordingFolders } from '../../hooks/useRecordingFolders';
import { Button, Card, KeyValueList, Notice, StatusText } from '../../ui';

interface Library { folder: string; freeBytes?: number | null; reservedBytes: number; totalBytes: number }

export function RecordingSettings({ openCapture }: { openCapture?: () => void }) {
  const folders = useRecordingFolders();
  const [library, setLibrary] = useState<Library | null>(null);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const run = useCallback(async (action: string) => {
    setBusy(action); setError('');
    try { const next = await desktop.command('vision.' + action); if (next?.folder) setLibrary(next); }
    catch (reason) { setError(reason instanceof Error ? reason.message : 'Studio could not finish that action.'); }
    finally { setBusy(''); }
  }, []);
  // Space changes when a recording leaves this PC.
  const onThisPc = folders.state?.moves.filter(move => move.onThisPc).length;
  useEffect(() => { void run('gameRecordList'); }, [run, onThisPc]);
  return <>
    <Card title="Record to" description="Use a folder on this PC, so a slow connection cannot interrupt a recording.">
      <div className="stack">
        {library && <KeyValueList items={[
          { label: 'Folder', value: library.folder },
          { label: 'Used by recordings', value: gigabytes(library.totalBytes) },
          { label: 'Free on this drive', value: library.freeBytes == null ? 'Unavailable'
            : `${gigabytes(library.freeBytes)}, ${timeLeft(library.freeBytes, library.reservedBytes)} of recording` },
        ]} />}
        <div className="button-group">
          <Button busy={busy === 'gameRecordFolder'} onClick={() => void run('gameRecordFolder')}>Change folder…</Button>
          <Button onClick={() => void run('gameRecordOpen')}>Open folder</Button>
          {openCapture && <Button onClick={openCapture}>See recordings</Button>}
        </div>
        {library && <StatusText>Recording stops by itself when {gigabytes(library.reservedBytes)} is left on the drive.</StatusText>}
        {error && <Notice tone="danger">{error}</Notice>}
      </div>
    </Card>
    <Card title="Move finished recordings"><MoveFolder kind="recordings" folders={folders} /></Card>
    <RecordingSearch />
  </>;
}
