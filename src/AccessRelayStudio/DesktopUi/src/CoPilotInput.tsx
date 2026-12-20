import { useMemo, useState } from 'react';
import { Card, DirtyFormFooter, Disclosure, Field, Select, SelectOption, StatusText, Toggle, type PageProps } from './ui';
import { useDraftSettings } from './hooks/useDraftSettings';

const defaults = { enabled: false, primaryDeviceId: '', companionDeviceId: '', leftStick: 'primary', rightStick: 'companion', triggers: 'strongest', buttons: {} as Record<string, string> };

export function CoPilotInput({ state, status, command }: PageProps) {
  const saved = useMemo(() => ({ ...defaults, ...state.coPilot, buttons: { ...(state.coPilot?.buttons || {}) } }), [state.coPilot]);
  const { draft: settings, setDraft: setSettings, dirty, reset, markSaved } = useDraftSettings(saved);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const devices = status.devices || state.devices || [];
  const locked = busy || !!status.training || !!status.recording?.isRecording || !!status.recording?.pending;
  const update = (key: string, value: unknown) => {
    setSettings((current: any) => ({ ...current, [key]: value }));
    setMessage('');
  };
  const valid = !settings.enabled || (settings.primaryDeviceId && settings.companionDeviceId && settings.primaryDeviceId !== settings.companionDeviceId);

  return <Card title="Co-pilot controllers" description="Combine two verified physical controllers into one output. Merging starts only when you enable and save it.">
    <div className="stack">
      <Toggle label="Enable co-pilot merging" checked={settings.enabled} disabled={locked} onChange={value => update('enabled', value)} />
      <p className="subtle">Shared buttons stay pressed while either player holds them. Opposite D-pad directions cancel. Paddles, navigation, and rumble belong to primary.</p>
      <div className="form-grid">
        {(['primary', 'companion'] as const).map(role => (
          <Field key={role} label={role === 'primary' ? 'Primary controller' : 'Companion controller'}>
            <Select value={settings[role + 'DeviceId']} disabled={locked} onValueChange={selectionValue => update(role + 'DeviceId', selectionValue)}>
              <SelectOption value="">Choose a physical controller</SelectOption>
              {settings[role + 'DeviceId'] && !devices.some((device: any) => device.id === settings[role + 'DeviceId']) && (
                <SelectOption value={settings[role + 'DeviceId']}>Saved controller unavailable</SelectOption>
              )}
              {devices.map((device: any) => <SelectOption key={device.id} value={device.id}>{device.name}</SelectOption>)}
            </Select>
          </Field>
        ))}
        {(['leftStick', 'rightStick', 'triggers'] as const).map(control => (
          <Field key={control} label={control === 'leftStick' ? 'Left stick owner' : control === 'rightStick' ? 'Right stick owner' : 'Trigger owner'}>
            <Select value={settings[control]} disabled={locked} onValueChange={selectionValue => update(control, selectionValue)}>
              <SelectOption value="primary">Primary</SelectOption>
              <SelectOption value="companion">Companion</SelectOption>
              <SelectOption value="strongest">Strongest</SelectOption>
            </Select>
          </Field>
        ))}
      </div>
      <Disclosure title="Button ownership">
        <div className="form-grid">
          {(state.controls || []).filter((control: any) => !/^(small|large)/.test(control.id) && !/Trigger$/.test(control.id)).map((control: any) => (
            <Field key={control.id} label={control.label + ' owner'}>
              <Select value={settings.buttons[control.id] || 'shared'} disabled={locked} onValueChange={selectionValue => {
                const buttons = { ...settings.buttons };
                if (selectionValue === 'shared') delete buttons[control.id];
                else buttons[control.id] = selectionValue;
                update('buttons', buttons);
              }}>
                <SelectOption value="shared">Shared</SelectOption>
                <SelectOption value="primary">Primary</SelectOption>
                <SelectOption value="companion">Companion</SelectOption>
              </Select>
            </Field>
          ))}
        </div>
      </Disclosure>
      {status.coPilot?.enabled && (
        <StatusText>Primary: {status.coPilot.primaryConnected ? 'connected' : 'unavailable'}. Companion: {status.coPilot.companionConnected ? 'connected' : 'unavailable'}.</StatusText>
      )}
      <p className="subtle">Return the controls to neutral before saving. Saving pauses scripts and turns off vision assistance. Stop All disconnects output.</p>
      <DirtyFormFooter
        dirty={dirty}
        busy={busy}
        disabled={locked || !valid}
        saveLabel="Save co-pilot preferences"
        discardLabel="Discard edits"
        error={error}
        message={message}
        onDiscard={() => { reset(); setError(''); setMessage(''); }}
        onSave={async () => {
          const submitted = structuredClone(settings);
          setBusy(true); setError('');
          try {
            await command('coPilotSave', { settings: submitted });
            markSaved(submitted);
            setMessage(submitted.enabled ? 'Co-pilot saved. Release controls before continuing.' : 'Co-pilot disabled.');
          } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
          finally { setBusy(false); }
        }}
      />
    </div>
  </Card>;
}
