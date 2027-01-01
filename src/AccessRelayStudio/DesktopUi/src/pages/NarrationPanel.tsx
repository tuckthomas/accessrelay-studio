import { useEffect, useState } from 'react';
import { isDesignPreview } from '../api';
import { audioPageName } from '../pageNames';
import { Badge, Button, Card, Disclosure, Field, Icon, Notice, Select, SelectOption, Slider, StatusText, Toggle } from '../ui';
import { defaultNarration, previewEvent, type NarrationChoices, type NarrationSettings, type NarrationState, type NarrationStatus } from '../narration';

const states: Record<NarrationStatus['state'], string> = {
  off: 'Off', idle: 'On demand', loading: 'Loading voice', ready: 'Voice ready',
  speaking: 'Speaking', screenReader: 'Windows Narrator active', paused: 'Paused', error: 'Check voice',
};

const badgeTone = (state: NarrationStatus['state']) => {
  if (state === 'error') return 'danger';
  if (state === 'ready' || state === 'speaking') return 'success';
  return 'neutral';
};

export function NarrationPanel({ initial, live, command }: {
  initial?: NarrationState; live?: NarrationStatus; command: (action: string, args?: any) => Promise<any>;
}) {
  const settings = initial?.settings ?? defaultNarration;
  const enabled = settings.mode !== 'off';
  const status = live ?? initial?.status;
  const paused = status?.state === 'paused';
  const savedVoice = settings.voice.startsWith('pocket:profile:');
  const neural = savedVoice || settings.voice.startsWith('kitten:');
  const [choices, setChoices] = useState<NarrationChoices>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');

  useEffect(() => {
    if (!enabled) return;
    let active = true;
    void command('narration.choices').then(value => { if (active) setChoices(value); })
      .catch(() => { if (active) setError('Could not list narration voices. Reopen Settings to try again.'); });
    return () => { active = false; };
  }, [enabled, command]);

  const run = async (action: string, patch?: Partial<NarrationSettings>) => {
    if (busy) return;
    if (action === 'preview') window.dispatchEvent(new Event(previewEvent));
    setBusy(true); setError('');
    try { await command('narration.' + action, patch ? { ...settings, ...patch } : undefined); }
    catch (reason) { setError(reason instanceof Error ? reason.message : 'Studio could not update narration.'); }
    finally { setBusy(false); }
  };
  const update = (patch: Partial<NarrationSettings>) => void run('configure', patch);
  const missing = choices && !choices.voices.some(v => v.id === settings.voice);
  const selected = status?.state ?? 'idle';
  const rateText = settings.rate === 0 ? 'Normal' : settings.rate > 0 ? `+${settings.rate} faster` : `${Math.abs(settings.rate)} slower`;

  return <Card
    title="Studio narration"
    description="Hear controls and status updates through your default speakers or headphones. The microphone stays off unless started separately."
    actions={enabled && <Badge tone={badgeTone(selected)}>{states[selected]}</Badge>}
  >
    <div className="stack">
      <div className="form-grid">
        <Field label="Narration mode" hint={enabled
          ? settings.mode === 'ready' ? 'Keeps the selected voice in memory for faster responses.' : 'Loads when needed and releases after 30 seconds of silence.'
          : 'No narration model or audio device is loaded.'}>
          <Select value={settings.mode} onValueChange={mode => update({ mode: mode as NarrationSettings['mode'], ...(mode !== 'off' && missing ? { voice: 'windows' } : {}) })}>
            <SelectOption value="off">Off</SelectOption>
            <SelectOption value="onDemand">On demand</SelectOption>
            <SelectOption value="ready">Keep ready</SelectOption>
          </Select>
        </Field>
        {enabled && (
          <Field label="Narration voice" hint={choices?.profilesInstalled ? 'Use only voices you own or have permission to use.' : 'Windows speech works without an extra download.'}>
            <Select value={settings.voice} disabled={!choices} onValueChange={voice => update({ voice })}>
              {!choices && <SelectOption value={settings.voice}>Finding voices…</SelectOption>}
              {missing && <SelectOption value={settings.voice} disabled>Saved voice unavailable</SelectOption>}
              {choices?.voices.map(v => <SelectOption key={v.id} value={v.id}>{v.label}</SelectOption>)}
            </Select>
          </Field>
        )}
      </div>

      {enabled && <>
        <div className="form-grid">
          <Field label="Speech volume" valueText={`${settings.volume}%`}>
            <Slider min={10} max={100} step={10} value={settings.volume} aria-valuetext={`${settings.volume} percent`}
              onChange={event => update({ volume: Number(event.target.value) })} />
          </Field>
          {!neural && (
            <Field label="Speech speed" valueText={rateText}>
              <Slider min={-5} max={5} step={1} value={settings.rate} aria-valuetext={rateText}
                onChange={event => update({ rate: Number(event.target.value) })} />
            </Field>
          )}
        </div>
        <div className="form-grid">
          <Toggle label="Pages and controls" description="Read labels as focus moves, including switch navigation."
            checked={settings.readFocus} disabled={!settings.readStatus} onChange={readFocus => update({ readFocus })} />
          <Toggle label="Status updates" description="Announce changes to the controller, voice, and Capture."
            checked={settings.readStatus} disabled={!settings.readFocus} onChange={readStatus => update({ readStatus })} />
        </div>
        {(!settings.readFocus || !settings.readStatus) && (
          <StatusText>Keep at least one narration category on, or switch Narration mode to Off.</StatusText>
        )}
        <div className="row">
          <Button variant="primary" disabled={busy || paused || !!missing || isDesignPreview} onClick={() => void run('preview')}>
            <Icon name="volume" size={17} />Preview voice
          </Button>
          <Button disabled={busy} onClick={() => void run(paused ? 'resume' : 'pause')}>
            <Icon name={paused ? 'play' : 'pause'} size={17} />{paused ? 'Resume narration' : 'Pause narration'}
          </Button>
        </div>
        <StatusText>
          {paused
            ? 'Narration is paused for this session. Resume it here when ready.'
            : 'Automatic speech pauses while Windows Narrator is running. F9 stops all processing.'}
        </StatusText>
        {choices && (!choices.packInstalled || !choices.profilesInstalled || !choices.voices.some(v => v.id.startsWith('pocket:profile:'))) && (
          <Disclosure title="Optional local voice packs">
            {!choices.packInstalled && <p className="subtle">The optional English voice pack adds Jasper and Luna. Extract it beside Studio to add the Narration folder.</p>}
            {choices.packInstalled && !choices.profilesInstalled && <p className="subtle">To use your own reference voice, add the optional saved voices pack.</p>}
            {choices.profilesInstalled && !choices.voices.some(v => v.id.startsWith('pocket:profile:')) && <p className="subtle">Create a reference voice under {audioPageName} → Your Voices to use it here.</p>}
            {neural && <p className="subtle">English voices run locally on the CPU. For rapid switch scanning, a Windows voice may respond faster.</p>}
            {savedVoice && <p className="subtle">Saved voices can mispronounce short labels. Preview the voice before relying on it.</p>}
          </Disclosure>
        )}
        {choices?.warning && <Notice>{choices.warning}</Notice>}
        {missing && <Notice>Choose another voice or reinstall the saved voice pack.</Notice>}
        {status?.error && <Notice tone="danger">{status.error}</Notice>}
      </>}
      {error && <Notice tone="danger">{error}</Notice>}
    </div>
  </Card>;
}
