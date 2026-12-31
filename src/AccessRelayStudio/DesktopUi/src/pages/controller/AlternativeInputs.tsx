import { useState } from 'react';
import { Button, Card, DirtyFormFooter, Disclosure, Field, Select, SelectOption, StatusText, Toggle, type PageProps } from '../../ui';
import { useDraftSettings } from '../../hooks/useDraftSettings';

type Mapping = { key: string; control: string };
type Settings = { enabled: boolean; deviceId: string; bindings: Mapping[] };
const empty: Settings = { enabled: false, deviceId: '', bindings: [] };
const keyLabel = (key: string) => key === 'NumpadEnter' ? 'Number pad Enter' : key;

export function AlternativeInputs({ state, status, command }: PageProps) {
  const saved: Settings = state.gameSwitches ?? empty;
  const { draft, setDraft, dirty, reset, markSaved } = useDraftSettings(saved);
  const [detecting, setDetecting] = useState(false);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const locked = saving || detecting || !!status.training || !!status.recording?.isRecording || !!status.recording?.pending;
  const targets = (state.controls ?? []).filter((item: { id: string }) => !/^(small|large)/.test(item.id));
  const edit = (next: Settings) => { setDraft(next); setMessage(''); setError(''); };

  async function detect() {
    setDetecting(true); setError(''); setMessage('');
    try {
      const press = await command('gameSwitchDetect');
      if (!press) { setError('No switch detected. Keep Studio in focus and press a supported key within 10 seconds.'); return; }
      if (draft.deviceId && draft.deviceId !== press.deviceId) {
        setError('That switch belongs to a different device. Remove all assignments to change devices.'); return;
      }
      if (draft.bindings.some(item => item.key === press.key)) {
        setError(keyLabel(press.key) + ' is already assigned. Change its action below.'); return;
      }
      edit({ ...draft, deviceId: press.deviceId, bindings: [...draft.bindings, { key: press.key, control: 'a' }] });
      setMessage(keyLabel(press.key) + ' detected. Choose its action below.');
    } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
    finally { setDetecting(false); }
  }

  async function save() {
    setSaving(true); setError(''); setMessage('');
    try {
      await command('gameSwitchSave', { settings: draft });
      markSaved(draft);
      setMessage(draft.enabled ? 'Switches enabled. Release all controls, start the controller and focus your game or player.' : 'Assignments saved. Gameplay switches are off.');
    } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
    finally { setSaving(false); }
  }

  return <Card title="Alternative inputs" description="Use a switch, foot pedal or sip-and-puff device that sends keyboard keys. Play with or without a gamepad.">
    <div className="stack">
      <div className="row">
        <Button disabled={locked} onClick={detect}>Detect switch</Button>
        <StatusText live>{detecting ? 'Press a switch within 10 seconds.' : saved.enabled
          ? status.switchesConnected ? 'Switch device connected' : 'Switch device disconnected'
          : 'Gameplay switches off'}</StatusText>
      </div>
      <p className="subtle">Press Space, Enter, number pad Enter, an arrow key or F13–F24 on the device. Choose a button for each key, then enable and save.</p>
      {draft.bindings.map(({ key, control }) => (
        <div className="form-grid" key={key}>
          <Field label={keyLabel(key) + ' action'}>
            <Select disabled={locked} value={control} onValueChange={value => edit({ ...draft,
              bindings: draft.bindings.map(item => item.key === key ? { key, control: value } : item) })}>
              {targets.map((item: { id: string; label: string }) =>
                <SelectOption key={item.id} value={item.id}>{item.label}</SelectOption>)}
            </Select>
          </Field>
          <div className="row">
            <Button variant="danger" disabled={locked} aria-label={'Remove ' + keyLabel(key)} onClick={() => {
              const bindings = draft.bindings.filter(item => item.key !== key);
              edit(bindings.length ? { ...draft, bindings } : empty);
            }}>Remove</Button>
          </div>
        </div>
      ))}
      {draft.bindings.length > 0 && <Toggle label="Enable gameplay switches" checked={draft.enabled} disabled={locked}
        description="Assignments apply to all controller profiles. Enable them each time Studio opens."
        onChange={enabled => edit({ ...draft, enabled })} />}
      <Disclosure title="Choosing an input device">
        <p className="subtle">For an adaptive gamepad, choose it in the controller list above. Combine two gamepads under Co-pilot controllers. To navigate Studio with switches, open Settings and choose Switch navigation.</p>
        <p className="subtle">Use one keyboard device at a time. Gameplay keys pause while the Studio editor has focus. Windows still sends the keys to the active app. F13–F24 help avoid shortcuts.</p>
        <p className="subtle">Triggers press fully. Use Sticky buttons to hold an action between presses. Changing active assignments pauses scripts and turns off vision assistance.</p>
      </Disclosure>
      {(draft.bindings.length > 0 || dirty || error || message) && <DirtyFormFooter dirty={dirty} busy={saving} disabled={locked}
        saveLabel="Save switch assignments" discardLabel="Discard switch edits" error={error} message={message}
        onDiscard={() => { reset(); setError(''); setMessage(''); }} onSave={save} />}
    </div>
  </Card>;
}
