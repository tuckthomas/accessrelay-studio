import { useCallback, useEffect, useState } from 'react';
import { desktop } from '../api';

export type RecordingKind = 'recordings' | 'diagnostics';
export interface RecordingMove {
  id: string; kind: RecordingKind; startedUtc: string; title: string; source: string; seconds: number;
  state: 'waiting' | 'copying' | 'moved' | 'failed' | 'stopped';
  message: string; target: string; onThisPc: boolean; bytes: number; copied: number;
}
export interface RecordingFoldersState {
  /** Why moving waits, such as a running game. */
  hold?: string | null;
  /** Where finished recordings are moved to. Empty when they stay where Studio made them. */
  folders: Record<RecordingKind, string | null>;
  moves: RecordingMove[];
}
export interface RecordingFolders { state: RecordingFoldersState | null; busy: string; error: string; run: (action: string, args?: object) => Promise<void> }

export function useRecordingFolders(): RecordingFolders {
  const [state, setState] = useState<RecordingFoldersState | null>(null);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  useEffect(() => {
    let current = true;
    const load = () => { void desktop.command('app.recordings.state').then(value => { if (current && value) setState(value); }).catch(() => {}); };
    load();
    const unsubscribe = desktop.subscribe(event => { if (event.type === 'recordingsChanged') load(); });
    return () => { current = false; unsubscribe(); };
  }, []);
  const run = useCallback(async (action: string, args: object = {}) => {
    setBusy(action); setError('');
    try { const value = await desktop.command('app.recordings.' + action, args); if (value) setState(value); }
    catch (reason) { setError(reason instanceof Error ? reason.message : 'Studio could not finish that action.'); }
    finally { setBusy(''); }
  }, []);
  return { state, busy, error, run };
}

export const movesFor = (folders: RecordingFolders, kind: RecordingKind) =>
  new Map((folders.state?.moves ?? []).filter(move => move.kind === kind).map(move => [move.id, move] as const));
export const isMoving = (move?: RecordingMove) => move?.state === 'waiting' || move?.state === 'copying';
/** Recordings that are now only in the chosen folder. */
export const movedAway = (moves: Map<string, RecordingMove>) => [...moves.values()].filter(move => move.state === 'moved' && !move.onThisPc);

export function moveText(move: RecordingMove | undefined, hold?: string | null) {
  if (!move) return 'This PC';
  const percent = move.bytes ? Math.min(99, Math.floor(move.copied / move.bytes * 100)) : 0;
  switch (move.state) {
    case 'copying': return hold ? `Paused at ${percent}%. ${hold}` : `Moving, ${percent}%`;
    case 'waiting': return move.message || hold || 'Waiting to move';
    case 'moved': return move.message || 'Moved';
    case 'failed': return move.message || 'Not moved';
    default: return 'This PC';
  }
}
