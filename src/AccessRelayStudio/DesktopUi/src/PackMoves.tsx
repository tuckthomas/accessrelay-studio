import { useState } from 'react';
import { Button, Checkbox, Select, SelectOption, StatusText } from './ui';

export type PackMove = { path: string; label: string };
type MoveOrigin = { packId: string; version: string; manifestSha256: string; path: string; edited: boolean; tuning: Record<string, number> };
export type AddedMove = { id: string; origin: MoveOrigin };

/** Moves of this pack already copied into the active controller profile. */
export function addedMoves(profile: any, packId?: string): AddedMove[] {
  return (profile?.luaScripts || []).filter((script: any) => packId && script.origin?.packId === packId);
}

export function PackMoves({ pack, profile, controls, added, locked, busy, onAdd, onUpdate }: {
  pack: { manifestSha256: string; moves: PackMove[]; manifest: { version: string } };
  profile: any; controls: { id: string; label: string }[]; added: AddedMove[]; locked: boolean; busy: string;
  onAdd: (moves: { path: string; control: string | null }[]) => Promise<boolean>; onUpdate: () => void;
}) {
  // A chosen move maps to its button, or to an empty string for none.
  const [chosen, setChosen] = useState<Record<string, string>>({});
  const bindings: any[] = profile?.bindings || [];
  const free = controls.filter(control => (bindings.find(item => item.control === control.id)?.script ?? 'passthrough') === 'passthrough');
  const buttonFor = (id: string) => bindings.filter(item => item.luaScriptId === id)
    .map(item => controls.find(control => control.id === item.control)?.label || item.label).join(', ');
  const outdated = added.some(script => script.origin.manifestSha256 !== pack.manifestSha256);
  const moves = pack.moves.filter(move => move.path in chosen).map(move => ({ path: move.path, control: chosen[move.path] || null }));

  return <div className="stack">
    <h3>Moves</h3>
    <StatusText>Add moves to “{profile?.name}”. Its other scripts and buttons stay as they are. Run scripts keeps its current state.</StatusText>
    {outdated && <div className="row">
      <StatusText tone="warning">This profile uses moves from another version of this pack.</StatusText>
      <Button disabled={locked} busy={busy === 'packUpdateMoves'} onClick={onUpdate}>Update moves</Button>
    </div>}
    <ul className="pack-moves">
      {pack.moves.map(move => {
        const copies = added.filter(script => script.origin.path === move.path);
        const current = copies.find(script => !script.origin.edited);
        if (current) return <li key={move.path} className="pack-move">
          <span>{move.label}</span>
          <StatusText>In this profile · {buttonFor(current.id) || 'No button'}</StatusText>
        </li>;
        const selected = move.path in chosen;
        return <li key={move.path} className="pack-move">
          <label className="check-row">
            <Checkbox disabled={locked} checked={selected} onChange={event => {
              const { [move.path]: _, ...rest } = chosen;
              setChosen(event.target.checked ? { ...rest, [move.path]: '' } : rest);
            }} />
            <span>{copies.length ? move.label + ': add a fresh copy' : move.label}</span>
          </label>
          {selected ? <Select aria-label={'Button for ' + move.label} value={chosen[move.path]} disabled={locked}
            onValueChange={control => setChosen({ ...chosen, [move.path]: control })}>
            <SelectOption value="">No button yet</SelectOption>
            {free.filter(control => control.id === chosen[move.path] || !Object.values(chosen).includes(control.id))
              .map(control => <SelectOption key={control.id} value={control.id}>{control.label}</SelectOption>)}
          </Select> : copies.length > 0 && <StatusText>You edited the copy in this profile</StatusText>}
        </li>;
      })}
    </ul>
    <div className="row">
      <Button variant="primary" disabled={locked || !moves.length} busy={busy === 'packAddMoves'}
        onClick={() => void onAdd(moves).then(saved => { if (saved) setChosen({}); })}>Add moves</Button>
    </div>
  </div>;
}
