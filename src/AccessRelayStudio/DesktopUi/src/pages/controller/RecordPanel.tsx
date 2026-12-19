import { useState } from 'react';
import { Button, Checkbox, Disclosure, Field, Icon, Input, Notice, StatusText, formatDuration, type PageProps } from '../../ui';

const options = [
  { id: 'rightStick', label: 'Right stick' },
  { id: 'leftStick', label: 'Left stick' },
  { id: 'buttons', label: 'Buttons & bumpers' },
  { id: 'leftTrigger', label: 'Left trigger' },
  { id: 'rightTrigger', label: 'Right trigger' },
];

export function RecordPanel({ state, status, command, onSaved }: PageProps & { onSaved: (script: any) => void }) {
  const [channels, setChannels] = useState(['rightStick']);
  const [name, setName] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState('');
  const capture = status.recording || {};
  const pending = capture.pending;

  const run = async (action: string, args?: any) => {
    setBusy(action); setError('');
    try {
      const result = await command(action, args);
      if (action === 'recordSave') { setName(''); onSaved(result); }
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally { setBusy(''); }
  };

  const extraChannels = (state.recordingChannels || []).filter((item: any) =>
    !['all', 'buttons', 'rightStick', 'leftStick', 'leftTrigger', 'rightTrigger'].includes(item.id));

  return <div className="stack">
    <p className="subtle">Choose the controls to capture. Saving creates an editable Lua script.</p>
    <div className="checkbox-grid">
      {options.map(option => (
        <label key={option.id} className="check-row">
          <Checkbox
            disabled={capture.isRecording || !!pending}
            checked={channels.includes(option.id)}
            onChange={event => setChannels(event.target.checked ? [...channels, option.id] : channels.filter(id => id !== option.id))}
          />
          {option.label}
        </label>
      ))}
    </div>
    {extraChannels.length > 0 && (
      <Disclosure title="Choose individual axes or buttons">
        <div className="checkbox-grid">
          {extraChannels.map((option: any) => (
            <label key={option.id} className="check-row">
              <Checkbox
                disabled={capture.isRecording || !!pending}
                checked={channels.includes(option.id)}
                onChange={event => setChannels(event.target.checked ? [...channels, option.id] : channels.filter(id => id !== option.id))}
              />
              {option.label}
            </label>
          ))}
        </div>
      </Disclosure>
    )}
    {capture.isRecording ? (
      <div className="stack">
        <div>
          <span className="capture-counter">{(Math.max(0, capture.elapsedMs || 0) / 1000).toFixed(2)}<span className="capture-unit"> s</span></span>
          <StatusText>{capture.hasInput ? 'Recording your controller input…' : 'Waiting for your first selected movement…'}</StatusText>
        </div>
        <Button active={true} aria-pressed={undefined} busy={busy === 'recordStop'} onClick={() => void run('recordStop')}>
          <Icon name="stop" size={16} />Stop recording
        </Button>
      </div>
    ) : pending ? (
      <div className="stack">
        <Notice tone="success" title="Movement captured">
          {formatDuration(pending.durationMs)} · {pending.frameCount} samples. Give the Lua script a name to save it.
        </Notice>
        <Field label="Script name">
          <Input placeholder="A name you will remember" maxLength={80} value={name} onChange={event => setName(event.target.value)} />
        </Field>
        <div className="row">
          <Button onClick={() => void run('recordDiscard')}>Discard</Button>
          <Button variant="primary" busy={busy === 'recordSave'} disabled={!name.trim()} onClick={() => void run('recordSave', { name: name.trim() })}>
            <Icon name="save" size={16} />Save as Lua script
          </Button>
        </div>
      </div>
    ) : (
      <div className="stack">
        <Button active={false} aria-pressed={undefined} disabled={!status.connected || !channels.length || status.training} busy={busy === 'recordStart'} onClick={() => void run('recordStart', { channels })}>
          <Icon name="circle" size={16} />Start recording
        </Button>
        <StatusText>{status.connected ? 'The timer starts when you first move a selected control.' : 'Connect a controller before recording.'}</StatusText>
      </div>
    )}
    {error && <Notice tone="danger">{error}</Notice>}
    {capture.note && <StatusText>{capture.note}</StatusText>}
  </div>;
}
