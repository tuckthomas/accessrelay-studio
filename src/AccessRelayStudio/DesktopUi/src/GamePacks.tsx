import { useEffect, useMemo, useState } from 'react';
import { ControllerTrainer } from './ControllerTrainer';
import { PackMoves, addedMoves } from './PackMoves';
import {
  Button, Card, DirtyFormFooter, DiscardDialog, Disclosure, EmptyState, Field, Notice,
  Select, SelectOption, Slider, StatusText, hasUnsavedChanges, type PageProps,
} from './ui';
import { useDraftSettings } from './hooks/useDraftSettings';

export function GamePacks({ state, status, command, initialPackId }: PageProps & { initialPackId?: string }) {
  const packs: any[] = state.gamePacks || [];
  const preferred = packs.find(item => initialPackId && item.manifest.id === initialPackId)
    || packs.find(item => item.manifest.controllerTrainer && item.manifest.id === state.activeProfile?.gamePack?.id)
    || packs.find(item => item.manifest.id === state.activeProfile?.gamePack?.id && item.manifest.version === state.activeProfile?.gamePack?.version)
    || packs.find(item => item.manifest.controllerTrainer) || packs[0];
  const [key, setKey] = useState(preferred?.key || '');
  const [next, setNext] = useState<string | null>(null);
  const pack = packs.find(item => item.key === key);
  const manifest = pack?.manifest;
  const current = state.activeProfile?.gamePack;
  const matches = !!manifest && current?.id === manifest.id && current?.version === manifest.version && current?.manifestSha256 === pack.manifestSha256;
  const moves = addedMoves(state.activeProfile, manifest?.id);
  // Moves in one profile share their pack's tuning. Moves from another version keep theirs until they are updated.
  const moveTuning = moves.find(script => script.origin.manifestSha256 === pack?.manifestSha256)?.origin.tuning;
  const saved = useMemo<Record<string, number>>(
    () => matches ? current.tuning : moveTuning ?? Object.fromEntries((manifest?.tuning || []).map((control: any) => [control.id, control.default])),
    [matches, current?.tuning, moveTuning, manifest?.tuning],
  );
  const { draft: values, setDraft: setValues, dirty, reset, markSaved } = useDraftSettings(saved, { resetKey: `${key}:${state.activeProfile?.id}` });
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');

  useEffect(() => { setError(''); setMessage(''); }, [key, state.activeProfile?.id]);
  useEffect(() => { if (!packs.some(item => item.key === key)) setKey(packs[0]?.key || ''); }, [packs.map(item => item.key).join('|')]);

  const locked = !!busy || !!status.training || !!status.recording?.isRecording || !!status.recording?.pending;
  const execute = async (action: string, args?: any) => {
    setBusy(action); setError(''); setMessage('');
    try {
      const result = await command(action, args);
      setMessage(result?.message || 'Game pack updated.');
      if (action === 'packTune' || action === 'packTuneMoves' || action === 'packAddMoves') markSaved(values);
      return true;
    } catch (e) { setError(e instanceof Error ? e.message : String(e)); return false; }
    finally { setBusy(''); }
  };

  return <div className="page-stack">
    <Card title="Controller packs" description="Optional game-specific Lua scripts, mappings and tuning. Add moves to this controller profile, or create a separate one from a pack.">
      <div className="stack">
        <p className="subtle">Import packs only from sources you trust. Packs can contain Lua scripts and ONNX models, never native plugins. Importing activates nothing.</p>
        <div className="row">
          <Button disabled={locked} onClick={() => void execute('packImport')}>Import package</Button>
        </div>
        {(state.gamePackErrors || []).map((issue: string, index: number) => <Notice tone="warning" key={index}>{issue}</Notice>)}
        {!packs.length ? (
          <>
            {error && <Notice tone="danger">{error}</Notice>}
            {message && <Notice tone="success">{message}</Notice>}
            <EmptyState title="No controller packs installed" description="Import a pack manifest from a folder containing its declared resources." />
          </>
        ) : (
          <>
            <Field label="Installed package">
              <Select value={key} disabled={locked} onValueChange={selectionValue => { if (hasUnsavedChanges()) setNext(selectionValue); else setKey(selectionValue); }}>
                {packs.map(item => <SelectOption key={item.key} value={item.key}>{item.manifest.name} · {item.manifest.version}</SelectOption>)}
              </Select>
            </Field>
            {manifest && (
              <>
                <p>{manifest.description}</p>
                <StatusText>License: {manifest.license}. {manifest.assets.length} declared resources. {matches ? 'This controller profile is linked to this pack and version.' : pack.moves?.length ? '' : 'Creates a new controller profile with scripts off.'}</StatusText>
                {!!manifest.presets?.length && (
                  <Field label="Tuning preset">
                    <Select value="" disabled={locked} onValueChange={selectionValue => {
                      const preset = manifest.presets[Number(selectionValue)];
                      if (preset) setValues({ ...Object.fromEntries(manifest.tuning.map((control: any) => [control.id, control.default])), ...preset.values });
                    }}>
                      <SelectOption value="">Choose a preset</SelectOption>
                      {manifest.presets.map((preset: any, index: number) => <SelectOption key={index} value={index}>{preset.name}</SelectOption>)}
                    </Select>
                  </Field>
                )}
                <div className="form-grid">
                  {manifest.tuning.map((control: any) => (
                    <Field
                      key={control.id}
                      label={control.label}
                      valueText={control.kind === 'range' ? String(values[control.id] ?? control.default) : undefined}
                    >
                      {control.kind === 'choice' ? (
                        <Select disabled={locked} value={values[control.id] ?? control.default} onValueChange={selectionValue => setValues({ ...values, [control.id]: Number(selectionValue) })}>
                          {control.choices.map((choice: any) => <SelectOption key={choice.value} value={choice.value}>{choice.label}</SelectOption>)}
                        </Select>
                      ) : (
                        <Slider min={control.minimum} max={control.maximum} step={control.step} disabled={locked}
                          value={values[control.id] ?? control.default}
                          onChange={event => setValues({ ...values, [control.id]: Number(event.target.value) })} />
                      )}
                    </Field>
                  ))}
                </div>
                {!!pack.moves?.length && <PackMoves key={`${key}:${state.activeProfile?.id}`} pack={pack} profile={state.activeProfile} controls={state.controls || []}
                  added={moves} locked={locked} busy={busy} onUpdate={() => void execute('packUpdateMoves', { key })}
                  onAdd={chosen => execute('packAddMoves', { key, moves: chosen, values })} />}
                <DirtyFormFooter
                  dirty={dirty}
                  busy={busy === 'packTune' || busy === 'packTuneMoves'}
                  disabled={locked || !(matches || moveTuning)}
                  saveLabel="Save pack tuning"
                  discardLabel="Discard edits"
                  error={error}
                  message={message}
                  extraActions={(!pack.moves?.length || !!manifest.bindings?.length) &&
                    <Button variant="primary" disabled={locked || (matches && !!manifest.controllerTrainer)} onClick={() => void execute('packCreateSetup', { key, values })}>
                      Create profile from pack
                    </Button>
                  }
                  onDiscard={() => { reset(); setError(''); setMessage(''); }}
                  onSave={() => void execute(matches ? 'packTune' : 'packTuneMoves', { key, values })}
                />
                {(pack.models || []).length > 0 && (
                  <div className="row">
                    {(pack.models || []).map((path: string) => (
                      <Button key={path} disabled={locked} onClick={() => void execute('packModelImport', { key, path })}>
                        Import model {path.split('/').at(-1)} into Capture
                      </Button>
                    ))}
                  </div>
                )}
                <Disclosure title="Pack resources and integrity">
                  <StatusText>Manifest SHA-256: <code>{pack.manifestSha256}</code></StatusText>
                  <ul>{manifest.assets.map((asset: any) => <li key={asset.path}>{asset.path} · {asset.kind} · {asset.bytes} bytes</li>)}</ul>
                </Disclosure>
              </>
            )}
          </>
        )}
      </div>
    </Card>
    {matches && manifest?.controllerTrainer && <ControllerTrainer key={key + ':' + state.activeProfile.id} state={state} status={status} command={command} pack={pack} />}
    <DiscardDialog open={next !== null} onKeep={() => setNext(null)} onDiscard={() => { setKey(next!); setNext(null); }} />
  </div>;
}
