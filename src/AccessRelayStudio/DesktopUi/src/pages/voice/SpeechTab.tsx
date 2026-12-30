import { useState } from 'react';
import {
  Button, Card, EmptyState, Field, Icon, Input, Notice, Select, SelectOption, SelectableCard, StatusText, Textarea,
} from '../../ui';
import { BoardProfileField, type BoardProfile } from './SoundboardTab';
import { clipAdvice } from './clipLength';

export interface SpeechDraft { text: string; modelId?: string; profileId?: string; destination?: string }
export const emptySpeech: SpeechDraft = { text: '' };

const destinations = [
  { id: 'headphones', icon: 'headphones', name: 'Headphones or speakers', detail: 'Hear it on this PC' },
  { id: 'xbox', icon: 'gamepad', name: 'Xbox player', detail: 'Say it in games and parties on your Xbox' },
  { id: 'virtual', icon: 'mic', name: 'Virtual microphone', detail: 'Say it in other apps' },
];
const stages: Record<string, string> = { listening: 'Writing down the words in the voice’s clip…', loading: 'Loading the model. A large one can take a minute.', generating: 'Making the speech…', speaking: 'Speaking…' };

function SaveSpeech({ profiles, duration, disabled, run }: {
  profiles: BoardProfile[]; duration: number; disabled: boolean; run: (action: string, args: any) => Promise<any>;
}) {
  const [name, setName] = useState('');
  const [boardProfileId, setProfile] = useState('');
  const [start, setStart] = useState('0');
  const [end, setEnd] = useState('30');
  const [saved, setSaved] = useState('');
  const startMs = Math.round(Number(start) * 1000), endMs = Math.round(Number(end) * 1000);
  const trim = duration > 30000;
  const valid = !trim || (start !== '' && end !== '' && startMs >= 0 && endMs <= duration &&
    endMs - startMs >= 100 && endMs - startMs <= 30000);
  return <div className="stack-sm">
    <Field label="Sound name"><Input value={name} maxLength={80} disabled={disabled} onChange={e => setName(e.target.value)} /></Field>
    <BoardProfileField profiles={profiles} value={boardProfileId} disabled={disabled} onChange={setProfile} />
    {trim && <>
      <StatusText>Select 0.1 to 30 seconds from the last recording ({duration / 1000} s).</StatusText>
      <div className="form-grid">
        <Field label="Start (seconds)"><Input type="number" min={0} step="0.001" value={start} disabled={disabled} onChange={e => setStart(e.target.value)} /></Field>
        <Field label="End (seconds)"><Input type="number" max={duration / 1000} step="0.001" value={end} disabled={disabled} onChange={e => setEnd(e.target.value)} /></Field>
      </div>
    </>}
    <Button variant="primary" disabled={disabled || !name.trim() || !valid} onClick={async () => {
      setSaved('');
      const result = await run('speechSaveSound', { name: name.trim(), boardProfileId, ...(trim ? { startMs, endMs } : {}) });
      if (result) {
        setSaved(`Saved “${name.trim()}” to ${profiles.find(p => p.id === boardProfileId)?.name ?? 'No profile'}.`);
        setName('');
      }
    }}>Save sound</Button>
    {saved && <StatusText live>{saved}</StatusText>}
  </div>;
}

export function SpeechTab({ boardProfiles = [], speech = {}, status = {}, profiles, outputName, xboxConnected, draft, setDraft, blocked, run, openModels, openTranscriptionModels, openLibrary }: {
  boardProfiles?: BoardProfile[]; speech?: any; status?: any; profiles: any[]; outputName?: string; xboxConnected: boolean;
  draft: SpeechDraft; setDraft: (draft: SpeechDraft) => void;
  blocked: boolean; run: (action: string, args?: any) => Promise<any>; openModels?: () => void; openTranscriptionModels?: () => void; openLibrary: () => void;
}) {
  const [saveOpen, setSaveOpen] = useState(false);
  const [sending, setSending] = useState(false);
  const models: any[] = speech.models || [];
  const wantedModel = draft.modelId ?? speech.modelId;
  const model = models.find(item => item.id === wantedModel) || models[0];
  const voices = model?.savedVoices ? profiles.filter(profile => profile.kind === 'reference') : [];
  const wantedVoice = draft.profileId ?? speech.profileId ?? '';
  const voice = voices.find(profile => profile.id === wantedVoice) || (model?.ownVoice ? undefined : voices[0]);
  const destination = draft.destination ?? speech.destination ?? 'headphones';
  const wordsMissing = !!voice && model.needsWords && !speech.transcripts?.some((item: any) => item.id === voice.id);
  const maxText = speech.maxText || 1000;
  const active = !!status.stage && status.stage !== 'idle';
  const disabled = blocked || active || sending;
  const update = (change: Partial<SpeechDraft>) => setDraft({ ...draft, ...change });

  if (!models.length) return <Card>
    <EmptyState icon="audio" title="Add a text to speech model" description="Type a message and Studio says it aloud, in the model’s own voice or in one you saved."
      action={openModels && <Button variant="primary" onClick={openModels}><Icon name="store" size={17} />Get text to speech models</Button>} />
  </Card>;

  async function send(action: string, args: any) {
    setSending(true);
    try { await run(action, args); } finally { setSending(false); }
  }
  const provider = speech.provider as { id: string; name: string; ready: boolean; statusMessage?: string | null } | null | undefined;
  const needsVoice = !model.ownVoice && !voice;
  const canSpeak = !disabled && !needsVoice && !!draft.text.trim() && (!wordsMissing || speech.canTranscribe) && (!provider || provider.ready);
  const speak = () => {
    if (canSpeak) setSaveOpen(false);
    if (canSpeak) void send('speechSay', { text: draft.text, modelId: model.id, destination, ...(voice ? { profileId: voice.id } : {}) });
  };

  return <div className="voice-workbench">
    <Card className="voice-route-card" title="Model & voice" description="Choose what speaks and how it sounds.">
      {provider && <Notice tone={provider.ready ? 'info' : 'warning'} title={`Active AI provider: ${provider.name}`}>
        {provider.ready
          ? `Speech synthesis runs using ${provider.name}. Change the active AI provider in Settings to run locally instead.`
          : provider.statusMessage || `${provider.name} is not ready yet.`}
      </Notice>}
      <Field label="Text to speech model">
        <Select value={model.id} disabled={disabled} onValueChange={modelId => update({ modelId })}>
          {models.map(item => <SelectOption key={item.id} value={item.id}>{item.name}</SelectOption>)}
        </Select>
      </Field>
      <Field label="Voice" hint={!model.savedVoices ? 'This model speaks only in its own voice.' : needsVoice ? 'This model copies a saved voice. Create one from a clip in Your voices first.'
        : voice ? clipAdvice(model.clip, voice.durationMs) || undefined : undefined}>
        <Select value={voice?.id || ''} disabled={disabled} onValueChange={profileId => update({ profileId })}>
          {(model.ownVoice || needsVoice) && <SelectOption value="">{needsVoice ? 'No saved voice yet' : 'The model’s own voice'}</SelectOption>}
          {voices.map(profile => <SelectOption key={profile.id} value={profile.id}>{profile.name}</SelectOption>)}
        </Select>
      </Field>
      {wordsMissing && (speech.canTranscribe
        ? <p className="field-hint">This model needs the words in this voice’s clip. Studio will write them down first.</p>
        : <Notice tone="warning" title="This model needs the words in the clip">
          <div className="stack-sm">
          <p>A speech to text model can write them down for you, or you can type them in Your voices.</p>
          <div className="row">
            {openTranscriptionModels && <Button onClick={openTranscriptionModels}><Icon name="store" size={17} />Get speech to text models</Button>}
            <Button onClick={openLibrary}>Open Your voices</Button>
          </div>
          </div>
        </Notice>)}
      {openModels && <div className="row"><Button onClick={openModels}><Icon name="store" size={17} />Get text to speech models</Button></div>}
    </Card>

    <Card className="voice-output-card" title="Say something">
      <Field label="Message" valueText={`${draft.text.length} of ${maxText}`} hint="Press Enter to speak. Press Shift and Enter for a new line.">
        <Textarea rows={4} maxLength={maxText} value={draft.text} onChange={event => update({ text: event.target.value })}
          onKeyDown={event => {
            if (event.key !== 'Enter' || event.shiftKey || event.nativeEvent.isComposing) return;
            event.preventDefault(); speak();
          }} />
      </Field>
      <div className="stack-sm">
        <h3>Output destination</h3>
        <div className="voice-destinations" role="radiogroup" aria-label="Speech destination">
          {destinations.map(item => <SelectableCard key={item.id} role="radio" selected={destination === item.id} className="voice-destination" disabled={disabled}
            onClick={() => update({ destination: item.id })}>
            <Icon name={item.icon} />
            <span><strong>{item.name}</strong><small>{item.detail}</small></span>
            {destination === item.id && <Icon name="check" size={17} />}
          </SelectableCard>)}
        </div>
      </div>
      {destination === 'headphones' && <p className="field-hint">{outputName ? `Plays on ${outputName}. You can change the playback device in Live voice.` : 'No headphones or speakers were found.'}</p>}
      {destination === 'xbox' && !xboxConnected && <p className="field-hint">Connect Studio’s Xbox player in Capture first.</p>}
      {destination === 'virtual' && <p className="field-hint">Select <strong>AccessRelay Virtual Microphone</strong> in the other app.</p>}
      <div className="voice-start-row">
        <Button active={active} aria-pressed={undefined} busy={sending && !active} disabled={active ? false : !canSpeak}
          onClick={() => active ? void run('speechStop') : speak()}>
          <Icon name={active ? 'stop' : 'play'} size={18} />{active ? 'Stop speaking' : 'Speak'}
        </Button>
        {status.hasAudio && <>
          <Button disabled={disabled} onClick={() => void send('speechReplay', { destination })}><Icon name="refresh" size={18} />Say it again</Button>
          <Button disabled={disabled} onClick={() => void send('speechSave', {})}><Icon name="save" size={18} />Save as WAV</Button>
          <Button disabled={disabled} aria-expanded={saveOpen} onClick={() => setSaveOpen(open => !open)}>Save to soundboard</Button>
        </>}
      </div>
      {status.hasAudio && saveOpen && <SaveSpeech profiles={boardProfiles} duration={status.durationMs} disabled={disabled} run={run} />}
      {status.error && !active && <Notice tone="danger">{status.error}</Notice>}
      {active && <StatusText live>{stages[status.stage] || ''}</StatusText>}
    </Card>
  </div>;
}
