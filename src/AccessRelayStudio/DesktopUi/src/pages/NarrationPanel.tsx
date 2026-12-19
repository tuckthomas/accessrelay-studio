import { useEffect, useState } from 'react';
import { isDesignPreview } from '../api';
import { Badge, Button, Card, Field, Icon, Notice, Select, SelectOption, Toggle } from '../ui';
import { defaultNarration, previewEvent, type NarrationChoices, type NarrationSettings, type NarrationState, type NarrationStatus } from '../narration';

const states: Record<NarrationStatus['state'], string> = {
  off: 'Off', idle: 'On demand', loading: 'Loading voice', ready: 'Voice ready',
  speaking: 'Speaking', screenReader: 'Windows Narrator active', paused: 'Paused', error: 'Check voice'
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
  return <Card title="Studio narration" description="Hear controls and status updates through your default speakers or headphones. The microphone stays off unless you start it separately."
    actions={enabled && <Badge tone={selected === 'error' ? 'warning' : 'neutral'}>{states[selected]}</Badge>}>
    <div className="stack">
      <div className="form-grid">
        <Field label="Narration mode" hint={enabled ? settings.mode === 'ready'
          ? 'Keeps the selected voice in memory for faster responses.'
          : 'Loads the voice when needed and releases it after 30 seconds of silence.'
          : 'No narration model or audio device is loaded.'}>
          <Select aria-label="Narration mode" value={settings.mode}
            onValueChange={mode => update({ mode: mode as NarrationSettings['mode'], ...(mode !== 'off' && missing ? { voice: 'windows' } : {}) })}>
            <SelectOption value="off">Off</SelectOption>
            <SelectOption value="onDemand">On demand</SelectOption>
            <SelectOption value="ready">Keep ready</SelectOption>
          </Select>
        </Field>
        {enabled && <Field label="Narration voice" hint={choices?.profilesInstalled
          ? 'Use only voices you own or have permission to use.' : 'Windows speech works without an extra download.'}>
          <Select aria-label="Narration voice" value={settings.voice} disabled={!choices}
            onValueChange={voice => update({ voice })}>
            {!choices && <SelectOption value={settings.voice}>Finding voices…</SelectOption>}
            {missing && <SelectOption value={settings.voice} disabled>Saved voice unavailable</SelectOption>}
            {choices?.voices.map(v => <SelectOption key={v.id} value={v.id}>{v.label}</SelectOption>)}
          </Select>
        </Field>}
      </div>
      {enabled && <>
        <div className="form-grid">
          <Field label="Speech volume">
            <Select aria-label="Speech volume" value={settings.volume} onValueChange={value => update({ volume: Number(value) })}>
              {[10, 20, 30, 40, 50, 60, 70, 80, 90, 100].map(volume => <SelectOption key={volume} value={volume}>{volume}%</SelectOption>)}
            </Select>
          </Field>
          {!neural && <Field label="Speech speed">
            <Select aria-label="Speech speed" value={settings.rate} onValueChange={value => update({ rate: Number(value) })}>
              {[-5, -4, -3, -2, -1, 0, 1, 2, 3, 4, 5].map(rate => <SelectOption key={rate} value={rate}>
                {rate === 0 ? 'Normal' : rate > 0 ? '+' + rate + ' faster' : Math.abs(rate) + ' slower'}
              </SelectOption>)}
            </Select>
          </Field>}
        </div>
        <div className="form-grid">
          <Toggle label="Pages and controls" description="Read labels as focus moves, including switch navigation."
            checked={settings.readFocus} disabled={!settings.readStatus} onChange={readFocus => update({ readFocus })} />
          <Toggle label="Status updates" description="Announce changes to the controller, voice and Remote Play."
            checked={settings.readStatus} disabled={!settings.readFocus} onChange={readStatus => update({ readStatus })} />
        </div>
        <div className="row">
          <Button variant="primary" disabled={busy || paused || !!missing || isDesignPreview} onClick={() => void run('preview')}>
            <Icon name="volume" size={17} />Preview voice</Button>
          <Button disabled={busy} onClick={() => void run(paused ? 'resume' : 'pause')}>
            <Icon name={paused ? 'play' : 'pause'} size={17} />{paused ? 'Resume narration' : 'Pause narration'}</Button>
        </div>
        <p className="field-hint">{paused ? 'Narration is paused for this session. Resume it here when you’re ready.'
          : 'Automatic speech pauses while Windows Narrator is running. Preview still works. F9 stops all processing.'}</p>
        {neural && <p className="field-hint">English voices run locally on the CPU. For rapid switch scanning, a Windows voice may respond faster.</p>}
        {savedVoice && <p className="field-hint">Saved voices can mispronounce short labels. Preview the voice before relying on it.</p>}
        {choices && !choices.packInstalled && <p className="field-hint">The optional English voice pack adds Jasper and Luna. Extract it beside Studio to add the Narration folder.</p>}
        {choices?.packInstalled && !choices.profilesInstalled && <p className="field-hint">To use your own reference voice, add the optional saved voices pack.</p>}
        {choices?.profilesInstalled && !choices.voices.some(v => v.id.startsWith('pocket:profile:')) &&
          <p className="field-hint">Create a reference voice under Voice → Your voices to use it here.</p>}
        {choices?.warning && <Notice>{choices.warning}</Notice>}
        {missing && <Notice>Choose another voice or reinstall the saved voice pack.</Notice>}
        {status?.error && <Notice tone="danger">{status.error}</Notice>}
      </>}
      {error && <Notice tone="danger">{error}</Notice>}
    </div>
  </Card>;
}
