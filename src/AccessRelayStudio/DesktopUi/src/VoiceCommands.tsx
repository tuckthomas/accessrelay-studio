import { useMemo, useState } from 'react';
import {
  Button, Card, ConfirmDialog, DirtyFormFooter, Disclosure, Field, Icon, Input, Notice,
  Select, SelectOption, Slider, StatusText, type PageProps,
} from './ui';
import { useDraftSettings } from './hooks/useDraftSettings';

const defaults = { schemaVersion: 1, recognizerId: '', minimumRms: 0.015, bindings: [] as any[] };
const controls = ['a', 'b', 'x', 'y', 'leftBumper', 'rightBumper', 'leftTrigger', 'rightTrigger', 'leftStick', 'rightStick', 'dPadUp', 'dPadDown', 'dPadLeft', 'dPadRight', 'menu', 'view'];
const controlLabel = (value: string) => ({ a: 'A', b: 'B', x: 'X', y: 'Y' }[value] || value.replace(/([A-Z])/g, ' $1'));

export function VoiceCommands({ state, status, command }: PageProps) {
  const saved = useMemo(() => state.commands?.settings || defaults, [state.commands?.settings]);
  const profile = state.commands?.profileId || '';
  const { draft: settings, setDraft: setSettings, dirty, reset, markSaved } = useDraftSettings<any>(saved, { resetKey: profile });
  const [microphone, setMicrophone] = useState(state.microphoneId || '');
  const [expanded, setExpanded] = useState<Record<string, boolean>>({});
  const [removing, setRemoving] = useState<any>(null);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');

  const recognition = status.commands?.recognition;
  const output = status.commands?.output;
  const running = !!(recognition?.running && !recognition?.learning && output?.enabled);
  const locked = !!busy || running;

  const update = (id: string, patch: Record<string, unknown>) =>
    setSettings((value: any) => ({ ...value, bindings: value.bindings.map((b: any) => b.id === id ? { ...b, ...patch } : b) }));

  const execute = async (action: string, args?: any) => {
    setBusy(action); setError(''); setMessage('');
    try {
      const result = await command(action, args);
      if (result?.message) setMessage(result.message);
      return true;
    } catch (e) { setError(e instanceof Error ? e.message : String(e)); return false; }
    finally { setBusy(''); }
  };

  const statusLine = recognition?.running && recognition?.ready === false
    ? 'Starting local commands…'
    : recognition?.learning
      ? 'Recording a personal sound…'
      : running
        ? 'Local commands are listening.'
        : 'Local commands are off.';

  return <div className="page-stack">
    <Card
      title="Local voice commands"
      description={state.commands?.profileName
        ? `Commands belong to controller profile “${state.commands.profileName}”. Live audio stays on this PC.`
        : 'Commands belong to the active controller profile. Live audio stays on this PC.'}
    >
      <div className="stack">
        <div className="form-grid">
          <Field label="Command microphone">
            <Select value={microphone} disabled={!!busy || !!recognition?.running} onValueChange={setMicrophone}>
              <SelectOption value="">Choose a physical microphone</SelectOption>
              {(state.devices?.microphones || []).map((device: any) => <SelectOption key={device.id} value={device.id}>{device.name}</SelectOption>)}
            </Select>
          </Field>
          <Field label="Local phrase recognizer">
            <Select value={settings.recognizerId} disabled={locked} onValueChange={recognizerId => setSettings({ ...settings, recognizerId })}>
              <SelectOption value="">Personal sounds only</SelectOption>
              {(state.commands?.engines || []).map((engine: any) => <SelectOption key={engine.id} value={engine.id}>{engine.name} ({engine.culture})</SelectOption>)}
            </Select>
          </Field>
          <Field
            label="Sound activation level"
            valueText={Math.round(settings.minimumRms * 1000) + '%'}
            hint="Raise to ignore background noise; lower for soft vocalizations."
            info="Experimental personalized matching. Test with game audio before relying on a command."
          >
            <Slider min="1" max="100" step="1" value={Math.round(settings.minimumRms * 1000)}
              aria-valuetext={Math.round(settings.minimumRms * 1000) + ' percent'}
              disabled={locked}
              onChange={event => setSettings({ ...settings, minimumRms: Number(event.target.value) / 1000 })} />
          </Field>
        </div>

        {!state.commands?.engines?.length && (
          <Notice announce={false}>No Windows desktop speech engine is available. Personal sound templates can still be used. Install a supported Windows speech language to use phrases.</Notice>
        )}

        <div className="stack-sm">
          {settings.bindings.map((binding: any, index: number) => (
            <Disclosure
              key={binding.id}
              open={expanded[binding.id] ?? false}
              onToggle={open => setExpanded(prev => ({ ...prev, [binding.id]: open }))}
              title={binding.name || `Command ${index + 1}`}
              meta={`${binding.phrase ? `“${binding.phrase}” · ` : ''}${controlLabel(binding.control)}`}
            >
              <div className="form-grid">
                <Field label={`Command ${index + 1} name`}>
                  <Input maxLength={80} value={binding.name} disabled={locked} onChange={event => update(binding.id, { name: event.target.value })} />
                </Field>
                <Field label={`Command ${index + 1} phrase`} hint="Leave blank for personal sounds only.">
                  <Input maxLength={80} value={binding.phrase} disabled={locked} onChange={event => update(binding.id, { phrase: event.target.value })} />
                </Field>
                <Field label={`Command ${index + 1} action`}>
                  <Select value={binding.action} disabled={locked} onValueChange={action => update(binding.id, { action })}>
                    <SelectOption value="pulse">Brief button press</SelectOption>
                    <SelectOption value="sequence">Run this control's script</SelectOption>
                  </Select>
                </Field>
                <Field label={`Command ${index + 1} control`}>
                  <Select value={binding.control} disabled={locked} onValueChange={control => update(binding.id, { control })}>
                    {[...controls, ...(binding.action === 'sequence' ? ['smallLeft', 'smallRight', 'largeLeft', 'largeRight'] : [])].map(control => (
                      <SelectOption key={control} value={control}>{controlLabel(control)}</SelectOption>
                    ))}
                  </Select>
                </Field>
                <Field label={`Command ${index + 1} duration (ms)`}>
                  <Input type="number" min={20} max={500} value={binding.durationMs} disabled={locked || binding.action !== 'pulse'}
                    onChange={event => update(binding.id, { durationMs: Number(event.target.value) })} />
                </Field>
                <Field label={`Command ${index + 1} minimum score`} info="Higher scores reduce false triggers but may miss quieter sounds.">
                  <Input type="number" min={0.5} max={1} step={0.01} value={binding.minimumConfidence} disabled={locked}
                    onChange={event => update(binding.id, { minimumConfidence: Number(event.target.value) })} />
                </Field>
                <Field label={`Command ${index + 1} repeat delay (ms)`}>
                  <Input type="number" min={200} max={5000} value={binding.refractoryMs} disabled={locked}
                    onChange={event => update(binding.id, { refractoryMs: Number(event.target.value) })} />
                </Field>
              </div>
              <StatusText>{binding.templates.length} of 3 personal sound examples saved.</StatusText>
              <div className="row">
                <Button disabled={dirty || !microphone || locked} onClick={() => void execute('commandLearn', { id: binding.id, microphoneId: microphone })}>
                  Record sound for command {index + 1}
                </Button>
                <Button disabled={locked || binding.templates.length === 0} onClick={() => update(binding.id, { templates: [] })}>
                  Clear examples
                </Button>
                <Button variant="danger" disabled={locked} onClick={() => setRemoving(binding)}>
                  Remove command {index + 1}
                </Button>
              </div>
            </Disclosure>
          ))}
        </div>

        <div className="row">
          <Button disabled={locked || settings.bindings.length >= 24} onClick={() => {
            const id = crypto.randomUUID();
            setExpanded(prev => ({ ...prev, [id]: true }));
            setSettings({
              ...settings,
              bindings: [...settings.bindings, { id, name: 'New command', phrase: '', control: 'a', action: 'pulse', durationMs: 100, minimumConfidence: 0.95, refractoryMs: 750, templates: [] }],
            });
          }}>
            <Icon name="plus" size={16} />Add voice command
          </Button>
        </div>

        <StatusText tone={running ? 'success' : 'muted'}>{statusLine}</StatusText>

        {output?.lastCommand && (
          <Disclosure title="Command latency details">
            <StatusText>
              Last command: {output.lastCommand}. Onset to host: {output.onsetToHostMs?.toFixed(0)} ms. Sound end to host: {output.endToHostMs?.toFixed(0)} ms. Console receipt is not measured.
            </StatusText>
          </Disclosure>
        )}

        <DirtyFormFooter
          dirty={dirty}
          busy={busy === 'commandsSave'}
          disabled={locked}
          saveLabel="Save voice commands"
          discardLabel="Discard edits"
          error={error || recognition?.error || state.commands?.error || ''}
          message={message}
          extraActions={<>
            <Button active={running} aria-pressed={undefined} disabled={dirty || !!busy || running || !microphone || settings.bindings.length === 0}
              onClick={() => void execute('commandsStart', { microphoneId: microphone })}>
              Start command listening
            </Button>
            <Button variant="secondary" disabled={!recognition?.running && !output?.enabled && !busy}
              onClick={() => void command('commandsStop').catch(e => setError(String(e)))}>
              Stop commands and recording
            </Button>
          </>}
          onDiscard={() => { reset(); setError(''); setMessage(''); }}
          onSave={async () => {
            if (await execute('commandsSave', { settings })) {
              markSaved(settings);
              setMessage('Voice commands saved. Listening remains off.');
            }
          }}
        />
      </div>
    </Card>

    <ConfirmDialog
      open={!!removing}
      title="Remove this voice command?"
      description={`“${removing?.name || 'Command'}” and its recorded examples will be removed when you save.`}
      confirmLabel="Remove command"
      onClose={() => setRemoving(null)}
      onConfirm={() => {
        setSettings((value: any) => ({ ...value, bindings: value.bindings.filter((item: any) => item.id !== removing.id) }));
      }}
    />
  </div>;
}
