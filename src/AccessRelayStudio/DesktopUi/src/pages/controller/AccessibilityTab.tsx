import { useMemo, useState } from 'react';
import { Button, Card, DirtyFormFooter, Disclosure, Field, Slider, Toggle, type PageProps } from '../../ui';
import { useDraftSettings } from '../../hooks/useDraftSettings';
import { AlternativeInputs } from './AlternativeInputs';
import { CoPilotInput } from '../../CoPilotInput';

export function AccessibilityTab({ state, status, command }: PageProps) {
  const profileId = state.activeProfile?.id || 'default';
  return <div className="page-stack">
    <AlternativeInputs state={state} status={status} command={command} />
    <StickyInput key={'sticky-' + profileId} state={state} status={status} command={command} />
    <SmoothingInput key={'smoothing-' + profileId} state={state} status={status} command={command} />
    <FeedbackInput state={state} status={status} command={command} />
    <CoPilotInput state={state} status={status} command={command} />
  </div>;
}

function StickyInput({ state, status, command }: PageProps) {
  const saved = useMemo(() => [...(state.activeProfile?.stickyControls || [])].sort(), [state.activeProfile?.stickyControls]);
  const { draft: selected, setDraft: setSelected, dirty, reset, markSaved } = useDraftSettings(saved);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const locked = busy || !!status.training || !!status.recording?.isRecording || !!status.recording?.pending;
  const controls = (state.controls ?? []).filter((control: { id: string }) => !/^(small|large)/.test(control.id)) as { id: string; label: string }[];
  const groups = [
    { name: 'D-pad', controls: controls.filter(c => /^dpad/i.test(c.id)) },
    { name: 'Face buttons', controls: controls.filter(c => /^[abxy]$/.test(c.id)) },
    { name: 'Bumpers and triggers', controls: controls.filter(c => /Bumper$|Trigger$/.test(c.id)) },
    { name: 'Sticks and menus', controls: controls.filter(c => /Stick$|^menu$|^view$/.test(c.id)) },
  ];

  return <Card title="Sticky buttons" description="Press once to hold a control. Press again to release it.">
    <div className="stack">
      <div className="sticky-controls">
        {groups.map(group => group.controls.length > 0 && (
          <fieldset key={group.name}>
            <legend>{group.name}</legend>
            {group.controls.map(control => (
              <Toggle
                key={control.id}
                label={control.label}
                checked={selected.includes(control.id)}
                disabled={locked}
                onChange={checked => {
                  const next = checked ? [...selected, control.id].sort() : selected.filter(id => id !== control.id);
                  setSelected(next);
                  setMessage('');
                }}
              />
            ))}
          </fieldset>
        ))}
      </div>
      <Disclosure title="How sticky controls work">
        <p className="subtle">These settings apply to this controller profile. Triggers switch between fully pressed and released. Paddles keep their usual mappings.</p>
        <p className="subtle">Stop All, disconnecting, or changing profiles releases held controls. Release a control before pressing it again.</p>
        <p className="subtle">Scripts can override sticky output. Recordings capture physical input. Turn off sticky input for the activation button before turning on vision assistance.</p>
      </Disclosure>
      <DirtyFormFooter
        dirty={dirty}
        busy={busy}
        disabled={locked}
        saveLabel="Save sticky controls"
        discardLabel="Discard edits"
        error={error}
        message={message}
        onDiscard={() => { reset(); setError(''); setMessage(''); }}
        onSave={async () => {
          const ordered = [...selected].sort();
          setBusy(true); setError('');
          try {
            await command('stickySave', { controls: ordered });
            markSaved(ordered);
            setMessage('Sticky controls saved. Release the controls before pressing to latch.');
          } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
          finally { setBusy(false); }
        }}
      />
    </div>
  </Card>;
}

function SmoothingInput({ state, status, command }: PageProps) {
  const saved = useMemo(() => state.activeProfile?.smoothing || { leftTimeConstantMs: 0, rightTimeConstantMs: 0 }, [state.activeProfile?.smoothing]);
  const { draft: settings, setDraft: setSettings, dirty, reset, markSaved } = useDraftSettings<any>(saved);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const locked = busy || !!status.training || !!status.recording?.isRecording || !!status.recording?.pending;

  return <Card title="Tremor smoothing" description="Soften small jitters in manual stick movement. Both sticks start unsmoothed.">
    <div className="stack">
      <div className="form-grid">
        {(['left', 'right'] as const).map(side => {
          const value = Number(settings[side + 'TimeConstantMs'] || 0);
          return <Field
            key={side}
            label={side === 'left' ? 'Left stick smoothing' : 'Right stick smoothing'}
            valueText={value === 0 ? 'Off' : value + ' ms'}
            hint="Higher values smooth more with slightly slower response. Returning to center is immediate."
            info="Time constant in milliseconds: output reaches about 63% of a sudden change in one constant and 95% in three. Script output is never smoothed."
          >
            <Slider
              min={0}
              max={100}
              step={1}
              value={value}
              aria-valuetext={value === 0 ? 'Off' : value + ' milliseconds'}
              disabled={locked}
              onChange={event => { setSettings({ ...settings, [side + 'TimeConstantMs']: Number(event.target.value) }); setMessage(''); }}
            />
          </Field>;
        })}
      </div>
      <DirtyFormFooter
        dirty={dirty}
        busy={busy}
        disabled={locked}
        saveLabel="Save smoothing"
        discardLabel="Discard edits"
        error={error}
        message={message}
        onDiscard={() => { reset(); setError(''); setMessage(''); }}
        onSave={async () => {
          const submitted = { ...settings };
          setBusy(true); setError('');
          try {
            await command('smoothingSave', { settings: submitted });
            markSaved(submitted);
            setMessage('Stick smoothing saved.');
          } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
          finally { setBusy(false); }
        }}
      />
    </div>
  </Card>;
}

function FeedbackInput({ state, status, command }: PageProps) {
  const saved = useMemo(() => state.feedback || { audioEnabled: false, hapticsEnabled: false, volume: 0.2, strength: 0.15 }, [state.feedback]);
  const { draft: settings, setDraft: setSettings, dirty, reset, markSaved } = useDraftSettings<any>(saved);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');

  return <Card title="Nonvisual feedback" description="Optional sounds and controller pulses for profile changes, player lock, and completed releases. Applies to all controller profiles.">
    <div className="stack">
      <div className="form-grid">
        <div className="stack">
          <Toggle
            label="Audio cues"
            description="Play short tones through the Windows default playback device."
            checked={settings.audioEnabled}
            disabled={busy}
            onChange={audioEnabled => setSettings({ ...settings, audioEnabled })}
          />
          <Field label="Cue volume" valueText={Math.round(settings.volume * 100) + '%'}>
            <Slider
              min={0}
              max={100}
              step={1}
              disabled={busy}
              value={settings.volume * 100}
              aria-valuetext={Math.round(settings.volume * 100) + ' percent'}
              onChange={event => setSettings({ ...settings, volume: Number(event.target.value) / 100 })}
            />
          </Field>
        </div>
        <div className="stack">
          <Toggle
            label="Controller pulses"
            description="Use the selected physical gamepad's rumble motors."
            checked={settings.hapticsEnabled}
            disabled={busy}
            onChange={hapticsEnabled => setSettings({ ...settings, hapticsEnabled })}
          />
          <Field label="Pulse intensity" valueText={Math.round(settings.strength * 100) + '%'} info="Pulses last 40–120 ms. Stop All, context changes, and saving cancel pending cues.">
            <Slider
              min={0}
              max={50}
              step={1}
              disabled={busy}
              value={settings.strength * 100}
              aria-valuetext={Math.round(settings.strength * 100) + ' percent'}
              onChange={event => setSettings({ ...settings, strength: Number(event.target.value) / 100 })}
            />
          </Field>
        </div>
      </div>
      <DirtyFormFooter
        dirty={dirty}
        busy={busy}
        saveLabel="Save feedback preferences"
        discardLabel="Discard edits"
        error={error || status.feedback?.error || ''}
        message={message}
        messageTone="success"
        extraActions={
          <Button disabled={busy || dirty || (!settings.audioEnabled && !settings.hapticsEnabled)} onClick={async () => {
            setBusy(true); setError('');
            try {
              const result = await command('feedbackTest');
              setMessage(result?.message || (result?.queued ? 'Test cue queued. Listen or check the selected controller.' : 'The test cue is disabled or rate-limited.'));
            } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
            finally { setBusy(false); }
          }}>
            Test feedback
          </Button>
        }
        onDiscard={() => { reset(); setError(''); setMessage(''); }}
        onSave={async () => {
          const submitted = { ...settings };
          setBusy(true); setError('');
          try {
            await command('feedbackSave', { settings: submitted });
            markSaved(submitted);
            setMessage('Feedback preferences saved.');
          } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
          finally { setBusy(false); }
        }}
      />
    </div>
  </Card>;
}
