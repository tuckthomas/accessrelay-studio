import { useEffect, useState } from 'react';
import { Button, Card, DirtyFormFooter, DiscardDialog, Field, Icon, Select, SelectGroup, SelectOption, SelectableCard, StatusText, Toggle, humanize, useUnsavedChanges, type PageProps } from '../../ui';
import { ControllerVisual } from './ControllerVisual';
import { stableEqual } from '../../hooks/useDraftSettings';

const controlGlyph = (control: string) => ({
  a: 'A', b: 'B', x: 'X', y: 'Y', leftBumper: 'LB', rightBumper: 'RB',
  leftTrigger: 'LT', rightTrigger: 'RT', leftStick: 'LS', rightStick: 'RS',
  smallLeft: 'P1', smallRight: 'P2', largeLeft: 'P3', largeRight: 'P4',
  dPadUp: '↑', dPadDown: '↓', dPadLeft: '←', dPadRight: '→', menu: 'M', view: 'V',
} as Record<string, string>)[control] || control.slice(0, 2).toUpperCase();

const groups = [
  { title: 'Buttons & bumpers', controls: ['a', 'b', 'x', 'y', 'leftBumper', 'rightBumper', 'leftTrigger', 'rightTrigger'] },
  { title: 'Sticks & navigation', controls: ['leftStick', 'rightStick', 'dPadUp', 'dPadDown', 'dPadLeft', 'dPadRight', 'menu', 'view'] },
  { title: 'Elite paddles', controls: ['smallLeft', 'smallRight', 'largeLeft', 'largeRight'] },
];

export function MappingEditor({ state, status, command, openScript }: PageProps & { openScript: (id: string) => void }) {
  const profile = state.activeProfile || {};
  const [selected, setSelected] = useState('largeRight');
  const binding = (profile.bindings || []).find((item: any) => item.control === selected)
    || { control: selected, label: humanize(selected), script: 'passthrough', enabled: true, consume: false };
  const [draft, setDraft] = useState<any>(binding);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState('');
  const [error, setError] = useState('');

  useEffect(() => {
    setDraft(binding);
    setMessage('');
    setError('');
  }, [selected, profile.id, JSON.stringify(binding)]);

  const dirty = !stableEqual(draft, binding);
  useUnsavedChanges(dirty);
  const [nextControl, setNextControl] = useState<string | null>(null);
  const chooseControl = (control: string) => {
    if (control === selected) return;
    if (dirty) setNextControl(control); else setSelected(control);
  };
  const selectedScript = draft.script === 'lua' ? 'lua:' + draft.luaScriptId : draft.script;
  // Studio's own scripts join the profile the first time one is assigned.
  const builtIn = (state.builtInScripts || []).filter((item: any) => !profile.luaScripts?.some((script: any) => script.id === item.id));
  const scriptName = (item: any) => item.script === 'lua'
    ? profile.luaScripts?.find((script: any) => script.id === item.luaScriptId)?.name || 'Lua script'
    : 'Normal input';

  return <div className="controller-layout mapping-layout">
    <div className="stack">
      <ControllerVisual state={state} status={status} selected={selected} onSelect={chooseControl} />
      <Card title="Choose a control" description="Pick it on the controller or choose it below.">
        <div className="binding-groups">
          {groups.map(group => (
            <div key={group.title}>
              <p className="binding-group-label">{group.title}</p>
              <div className="binding-grid">
                {group.controls.map(control => {
                  const item = (profile.bindings || []).find((b: any) => b.control === control);
                  if (!item) return null;
                  const summary = item.enabled ? scriptName(item) : 'Disabled';
                  return <SelectableCard
                    key={control}
                    selected={selected === control}
                    className="binding-item"
                    aria-label={item.label + ': ' + summary}
                    aria-pressed={selected === control}
                    onClick={() => chooseControl(control)}
                  >
                    <span className="control-glyph" aria-hidden="true">{controlGlyph(control)}</span>
                    <span className="binding-copy"><strong>{item.label}</strong><small>{summary}</small></span>
                  </SelectableCard>;
                })}
              </div>
            </div>
          ))}
        </div>
      </Card>
    </div>

    <Card className="mapping-editor">
      <div className="editor-heading">
        <span className="control-glyph">{controlGlyph(selected)}</span>
        <h2>{binding.label}</h2>
      </div>
      <div className="stack">
        <Field label="What should it do?" hint={draft.script === 'passthrough' ? "Keep this control's usual behavior." : 'Run this script when the control is pressed.'}>
          <Select value={selectedScript} disabled={status.training} onValueChange={selectionValue => {
            const [script, id] = selectionValue.split(':');
            setDraft({ ...draft, script, recordingId: null, luaScriptId: script === 'lua' ? id : null });
            setMessage('');
          }}>
            {(state.scripts || []).filter((item: any) => item.id === 'passthrough').map((item: any) => (
              <SelectOption key={item.id} value={item.id}>{item.label}</SelectOption>
            ))}
            {!!profile.luaScripts?.length && (
              <SelectGroup label="Your Lua scripts">
                {profile.luaScripts.map((item: any) => <SelectOption key={item.id} value={'lua:' + item.id}>{item.name}</SelectOption>)}
              </SelectGroup>
            )}
            {builtIn.length > 0 && (
              <SelectGroup label="Built into Studio">
                {builtIn.map((item: any) => <SelectOption key={item.id} value={'lua:' + item.id}>{item.name}</SelectOption>)}
              </SelectGroup>
            )}
          </Select>
        </Field>
        <Toggle label="Use this mapping" checked={draft.enabled !== false} disabled={status.training} onChange={enabled => setDraft({ ...draft, enabled })} />
        {!/^(small|large)/.test(selected) && draft.script !== 'passthrough' && (
          <Toggle
            label="Replace the physical press"
            description="Run the script without also passing this button press to the game."
            checked={!!draft.consume}
            disabled={status.training}
            onChange={consume => setDraft({ ...draft, consume })}
          />
        )}
        {draft.script !== 'passthrough' && (
          <>
            <StatusText>{!status.outputActive ? 'Start controller to use this mapping.' : !status.scriptsEnabled ? 'Scripts are paused. Turn on Run scripts to use this mapping.' : 'Runs when you press this control.'}</StatusText>
            {!builtIn.some((item: any) => item.id === draft.luaScriptId) && <Button variant="ghost" onClick={() => openScript(draft.luaScriptId)}><Icon name="code" size={17} />Edit script<Icon name="arrowRight" size={16} /></Button>}
          </>
        )}
        <DirtyFormFooter
          dirty={dirty}
          busy={busy}
          disabled={!!status.training}
          saveLabel="Save mapping"
          discardLabel="Discard edits"
          error={error}
          message={message}
          onDiscard={() => { setDraft(binding); setError(''); setMessage(''); }}
          onSave={async () => {
            setBusy(true); setError('');
            try { await command('bindingSave', { ...draft, control: selected }); setMessage('Mapping saved.'); }
            catch (e) { setError(e instanceof Error ? e.message : String(e)); }
            finally { setBusy(false); }
          }}
        />
      </div>
    </Card>

    <DiscardDialog open={nextControl !== null} onKeep={() => setNextControl(null)} onDiscard={() => {
      if (nextControl) setSelected(nextControl);
      setNextControl(null);
    }} />
  </div>;
}
