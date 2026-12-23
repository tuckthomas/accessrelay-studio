import { Button, KeyValueList, Notice, StatusText } from '../ui';
import { isMoving, movesFor, moveText, type RecordingFolders, type RecordingKind, type RecordingMove } from '../hooks/useRecordingFolders';

/** The folder that finished recordings of one kind are moved to. */
export function MoveFolder({ kind, folders }: { kind: RecordingKind; folders: RecordingFolders }) {
  const { state, busy, error, run } = folders;
  if (!state) return null;
  const folder = state.folders[kind], moves = [...movesFor(folders, kind).values()];
  const waiting = moves.filter(isMoving).length;
  return <div className="stack">
    <KeyValueList items={[{ label: 'Move to after you play', value: folder ?? 'Nowhere. They stay on this PC.' }]} />
    <p className="subtle">
      Choose any folder, such as one on another drive or in Google Drive. Studio moves new {kind} there after you stop playing, and names each one by date and game.
      It checks the copy before it removes the original.
    </p>
    <div className="button-group">
      <Button busy={busy === 'folder'} disabled={!!busy} onClick={() => void run('folder', { kind })}>{folder ? 'Change…' : 'Choose folder…'}</Button>
      {folder && <Button disabled={!!busy} onClick={() => void run('folderClear', { kind })}>Stop moving {kind}</Button>}
    </div>
    {waiting > 0 && <StatusText live>{waiting === 1 ? '1 recording is' : `${waiting} recordings are`} waiting to move.{state.hold ? ` ${state.hold}` : ''}</StatusText>}
    {error && <Notice tone="danger">{error}</Notice>}
  </div>;
}

export function MoveStatus({ move, folders }: { move?: RecordingMove; folders: RecordingFolders }) {
  return <StatusText tone={move?.state === 'failed' ? 'danger' : 'ink'}>{moveText(move, folders.state?.hold)}</StatusText>;
}

export function MoveButton({ id, kind, when, move, folders, disabled }: {
  id: string; kind: RecordingKind; when: string; move?: RecordingMove; folders: RecordingFolders; disabled?: boolean;
}) {
  if (isMoving(move)) return <Button aria-label={`Stop moving the recording from ${when}`} onClick={() => void folders.run('moveStop', { id })}>Stop moving</Button>;
  if (move?.state === 'moved' && !move.onThisPc)
    return <Button aria-label={`Open the moved recording from ${when}`} onClick={() => void folders.run('open', { id })}>Open</Button>;
  return folders.state?.folders[kind] ? <Button disabled={disabled} aria-label={`Move the recording from ${when}`} onClick={() => void folders.run('move', { id, kind })}>Move</Button> : null;
}
