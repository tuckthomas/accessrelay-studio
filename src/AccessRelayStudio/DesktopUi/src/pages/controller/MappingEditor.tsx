import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { Button, Card, Icon, Input, Notice, SelectableCard, StatusText, Toggle, humanize, type PageProps } from '../../ui';
import { ControllerVisual } from './ControllerVisual';

const controlGlyph = (control: string) => ({
  a: 'A', b: 'B', x: 'X', y: 'Y', leftBumper: 'LB', rightBumper: 'RB',
  leftTrigger: 'LT', rightTrigger: 'RT', leftStick: 'LS', rightStick: 'RS',
  // As printed on the Elite: P1 and P2 are under the right hand.
  smallRight: 'P1', largeRight: 'P2', smallLeft: 'P3', largeLeft: 'P4',
  dPadUp: '↑', dPadDown: '↓', dPadLeft: '←', dPadRight: '→', menu: 'M', view: 'V',
} as Record<string, string>)[control] || control.slice(0, 2).toUpperCase();

const groups = [
  { title: 'Paddles', controls: ['smallRight', 'largeRight', 'smallLeft', 'largeLeft'] },
  { title: 'Face buttons', controls: ['a', 'b', 'x', 'y'] },
  { title: 'Bumpers & triggers', controls: ['leftBumper', 'rightBumper', 'leftTrigger', 'rightTrigger'] },
  { title: 'Sticks & menus', controls: ['leftStick', 'rightStick', 'view', 'menu'] },
  { title: 'D-pad', controls: ['dPadUp', 'dPadDown', 'dPadLeft', 'dPadRight'] },
];
const allControls = groups.flatMap(group => group.controls);
const searchFrom = 9;

type Choice = { key: string; label: string; description?: string; change: Record<string, unknown> };
const normalInput = { script: 'passthrough', recordingId: null, luaScriptId: null, pluginId: null, pluginActionId: null };
const luaChoice = (id: string, label: string, description?: string): Choice =>
  ({ key: 'lua:' + id, label, description, change: { ...normalInput, script: 'lua', luaScriptId: id } });
const choiceKey = (binding: any) => binding.script === 'lua' ? 'lua:' + binding.luaScriptId
  : binding.script === 'pluginAction' ? 'plugin:' + binding.pluginId + ':' + binding.pluginActionId
    : 'passthrough';

/** Everything a control can do, grouped by where it comes from. */
function choiceGroups(state: any): { title: string; choices: Choice[] }[] {
  const profile = state.activeProfile || {};
  const scripts: any[] = profile.luaScripts || [];
  const actions: any[] = state.pluginActions || [];
  const addOns = new Map<string, Choice[]>();
  for (const action of actions) {
    const name = String(action.pluginName || action.pluginId);
    const choice = action.kind === 'visionTrigger'
      ? {
          key: 'plugin:' + action.pluginId + ':' + action.id, label: action.label, description: action.description,
          change: { ...normalInput, script: 'pluginAction', pluginId: action.pluginId, pluginActionId: action.id, consume: false },
        }
      : luaChoice(action.luaScriptId, action.label, action.description);
    addOns.set(name, [...(addOns.get(name) || []), choice]);
  }
  const fromAddOns = new Set(actions.filter(item => item.kind === 'luaScript' && item.luaScriptId).map(item => item.luaScriptId));
  // Studio's own scripts join the profile the first time one is assigned.
  const builtIn = (state.builtInScripts || []).filter((item: any) => !scripts.some(script => script.id === item.id));
  return [
    ...[...addOns].map(([title, choices]) => ({ title, choices })),
    { title: 'Your Lua scripts', choices: scripts.filter(item => !fromAddOns.has(item.id)).map(item => luaChoice(item.id, item.name)) },
    { title: 'Built into Studio', choices: builtIn.map((item: any) => luaChoice(item.id, item.name)) },
  ].filter(group => group.choices.length);
}

/** Saves each mapping change at once, in order, and shows it before Studio confirms it. */
function useMappings(profile: any, command: PageProps['command']) {
  const [changed, setChanged] = useState<Record<string, any>>({});
  const queue = useRef<Promise<unknown>>(Promise.resolve());
  const waiting = useRef(0);
  const refreshed = useRef(false);
  const saved = JSON.stringify(profile.bindings || []);

  useEffect(() => {
    if (waiting.current) refreshed.current = true; else setChanged({});
  }, [profile.id, saved]);

  const find = (control: string) => changed[control]
    || (profile.bindings || []).find((item: any) => item.control === control)
    || { control, label: humanize(control), script: 'passthrough', enabled: true, consume: false };
  const save = async (next: any) => {
    if (!waiting.current++) refreshed.current = false;
    setChanged(current => ({ ...current, [next.control]: next }));
    const request = queue.current.then(() => command('bindingSave', next));
    queue.current = request.catch(() => {});
    try { await request; }
    catch (error) {
      setChanged(current => {
        if (current[next.control] !== next) return current;
        const { [next.control]: _rejected, ...rest } = current;
        return rest;
      });
      throw error;
    } finally {
      if (!--waiting.current && refreshed.current) setChanged({});
    }
  };
  return { find, save };
}

export function MappingEditor({ state, status, command, openScript }: PageProps & { openScript: (id?: string) => void }) {
  const profile = state.activeProfile || {};
  const { find, save } = useMappings(profile, command);
  const [selected, setSelected] = useState('largeRight');
  const [listening, setListening] = useState(false);
  const [search, setSearch] = useState('');
  const [result, setResult] = useState<{ control: string; verb: string; text: string; undo?: any } | null>(null);
  const [error, setError] = useState('');
  useEffect(() => { setResult(null); setError(''); }, [profile.id]);

  const binding = find(selected);
  const available = useMemo(() => choiceGroups(state), [state.pluginActions, state.builtInScripts, profile.luaScripts]);
  const normal: Choice = { key: 'passthrough', label: 'Normal input', description: "Keeps this control's usual behavior.", change: normalInput };
  const choices = [normal, ...available.flatMap(group => group.choices)];
  const nameOf = (item: any) => choices.find(choice => choice.key === choiceKey(item))?.label
    || (item.script === 'lua' ? profile.luaScripts?.find((script: any) => script.id === item.luaScriptId)?.name || 'Lua script'
      : item.pluginActionId || 'Add-on action');
  const summary = (item: any) => nameOf(item) + (item.enabled === false && choiceKey(item) !== 'passthrough' ? ' (off)' : '');

  const key = choiceKey(binding);
  const mapped = key !== 'passthrough';
  const missing = mapped && !choices.some(choice => choice.key === key);
  const locked = !!status.training;
  const query = search.trim().toLowerCase();
  const matches = (choice: Choice) => !query || (choice.label + ' ' + (choice.description || '')).toLowerCase().includes(query);
  const shown = available.map(group => ({ ...group, choices: group.choices.filter(matches) })).filter(group => group.choices.length);
  const editable = binding.script === 'lua' && !!profile.luaScripts?.some((script: any) => script.id === binding.luaScriptId);

  const apply = async (next: any, before: any, undoing = false) => {
    setError(''); setResult(null);
    try {
      await save(next);
      setResult({ control: next.control, verb: undoing ? 'Undone.' : 'Saved.', text: next.label + ': ' + summary(next), undo: undoing ? undefined : before });
    } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
  };
  const change = (values: Record<string, unknown>) => void apply({ ...binding, ...values, control: selected }, binding);
  const choose = (choice: Choice) => {
    if (choice.key !== key || (mapped && binding.enabled === false)) change({ ...choice.change, enabled: true });
  };
  const select = (control: string) => { if (allControls.includes(control)) setSelected(control); };

  // Only a new press selects, so a held control does not fight a mouse click.
  const pressed = Number(status.visibleControls || status.input?.buttons || 0);
  const lastPressed = useRef(pressed);
  useEffect(() => {
    const added = pressed & ~lastPressed.current;
    lastPressed.current = pressed;
    if (!listening || !added || !document.hasFocus()) return;
    const control = (state.controls || []).find((item: any) => Number(item.mask) & added && allControls.includes(item.id));
    if (control) setSelected(control.id);
  }, [pressed, listening, state.controls]);
  const isPressed = (control: string) => !!(pressed & Number((state.controls || []).find((item: any) => item.id === control)?.mask || 0));

  // The list gets shorter when a mapping's options appear, so keep its choice in view without moving the page.
  const list = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const current = list.current?.querySelector('[aria-pressed="true"]');
    if (!list.current || !current) return;
    const box = list.current.getBoundingClientRect(), item = current.getBoundingClientRect();
    if (item.top < box.top) list.current.scrollTop -= box.top - item.top + 4;
    else if (item.bottom > box.bottom) list.current.scrollTop += item.bottom - box.bottom + 4;
  }, [selected, key]);

  const actions = Object.fromEntries(allControls.map(find).filter(item => choiceKey(item) !== 'passthrough').map(item => [item.control, summary(item)]));
  const card = (choice: Choice) => <SelectableCard
    key={choice.key}
    className="action-choice"
    selected={choice.key === key}
    aria-pressed={choice.key === key}
    disabled={locked}
    onClick={() => choose(choice)}
  >
    <span className="action-choice-copy"><strong>{choice.label}</strong>{choice.description && <small>{choice.description}</small>}</span>
    {choice.key === key && <Icon name="check" size={18} />}
  </SelectableCard>;

  return <div className="controller-layout mapping-layout">
    <ControllerVisual state={state} status={status} selected={selected} actions={actions} onSelect={select} tools={
      <Button active={listening && !!status.connected} disabled={!status.connected} title={status.connected
        ? 'Press a control on your controller to select it here' : 'Connect a controller first'} onClick={() => setListening(!listening)}>
        Select by pressing
      </Button>
    } />

    <Card className="mapping-editor">
      <div className="editor-heading">
        <span className="control-glyph" aria-hidden="true">{controlGlyph(selected)}</span>
        <div><h2>{binding.label}</h2><p className="subtle">{summary(binding)}</p></div>
      </div>
      <div className="mapping-result">
        <StatusText live>{!result ? 'Changes are saved as you make them.' : result.control === selected ? result.verb : result.verb + ' ' + result.text}</StatusText>
        {result?.undo && <Button disabled={locked} onClick={() => void apply({ ...result.undo }, null, true)}><Icon name="undo" size={17} />Undo</Button>}
      </div>
      {error && <Notice tone="danger">{error}</Notice>}
      <div className="action-picker" role="group" aria-labelledby="mapping-question">
        <h3 id="mapping-question">What should it do?</h3>
        {choices.length >= searchFrom && <Input type="search" aria-label="Search actions" placeholder="Search actions" value={search}
          onChange={event => setSearch(event.target.value)} />}
        <div ref={list} className="action-list">
          {matches(normal) && card(normal)}
          {missing && card({ key, label: nameOf(binding), description: 'Not available right now', change: {} })}
          {shown.map(group => (
            <div key={group.title} className="action-group" role="group" aria-label={group.title}>
              <p className="binding-group-label">{group.title}</p>
              {group.choices.map(card)}
            </div>
          ))}
          {!!query && !matches(normal) && !shown.length && <StatusText live>No actions match your search.</StatusText>}
          {!available.length && <div className="action-empty">
            <StatusText>Add-on actions and your Lua scripts appear here.</StatusText>
            <Button onClick={() => openScript()}><Icon name="code" size={17} />Open Scripts</Button>
          </div>}
        </div>
      </div>
      {mapped && <div className="mapping-options">
        <Toggle label="Use this mapping" checked={binding.enabled !== false} disabled={locked} onChange={enabled => change({ enabled })} />
        {!/^(small|large)/.test(selected) && binding.script !== 'pluginAction' && (
          <Toggle
            label="Replace the physical press"
            description="Run the script without also passing this button press to the game."
            checked={!!binding.consume}
            disabled={locked}
            onChange={consume => change({ consume })}
          />
        )}
        {missing && <Notice tone="warning">This action is not available. Turn on its add-on, or choose something else.</Notice>}
        {binding.script === 'lua' && <div className="mapping-script">
          <StatusText>{!status.outputActive ? 'Start controller to use this mapping.' : !status.scriptsEnabled ? 'Scripts are paused. Turn on Run scripts to use this mapping.' : 'Runs when you press this control.'}</StatusText>
          {editable && <Button onClick={() => openScript(binding.luaScriptId)}><Icon name="code" size={17} />Edit script</Button>}
        </div>}
      </div>}
    </Card>

    <Card title="Choose a control" className="control-list">
      <div className="binding-groups">
        {groups.map(group => (
          <div key={group.title} role="group" aria-label={group.title}>
            <p className="binding-group-label">{group.title}</p>
            <div className="binding-grid">
              {group.controls.map(control => {
                const item = find(control);
                return <SelectableCard
                  key={control}
                  selected={selected === control}
                  className={'binding-item' + (isPressed(control) ? ' is-pressed' : '') + (actions[control] ? ' is-mapped' : '')}
                  aria-label={item.label + ': ' + summary(item)}
                  aria-pressed={selected === control}
                  onClick={() => setSelected(control)}
                >
                  <span className="control-glyph" aria-hidden="true">{controlGlyph(control)}</span>
                  <span className="binding-copy"><strong>{item.label}</strong><small>{summary(item)}</small></span>
                </SelectableCard>;
              })}
            </div>
          </div>
        ))}
      </div>
    </Card>
  </div>;
}
