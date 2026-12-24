import { useState } from 'react';
import {
  Button, Card, EmptyState, Field, Icon, Notice, Select, SelectOption, SelectableCard, StatusText, Textarea,
} from '../../ui';

export interface SpeechDraft { text: string; modelId?: string; profileId?: string; destination?: string; transcripts: Record<string, string> }
export const emptySpeech: SpeechDraft = { text: '', transcripts: {} };

const destinations = [
  { id: 'headphones', icon: 'headphones', name: 'Headphones or speakers', detail: 'Hear it on this PC' },
  { id: 'xbox', icon: 'gamepad', name: 'Xbox player', detail: 'Say it in games and parties on your Xbox' },
  { id: 'virtual', icon: 'mic', name: 'Virtual microphone', detail: 'Say it in other apps' },
];
const stages: Record<string, string> = { loading: 'Loading the model. A large one can take a minute.', generating: 'Making the speech…', speaking: 'Speaking…' };

export function SpeechTab({ speech = {}, status = {}, profiles, outputName, xboxConnected, draft, setDraft, blocked, run, openModels }: {
  speech?: any; status?: any; profiles: any[]; outputName?: string; xboxConnected: boolean;
  draft: SpeechDraft; setDraft: (draft: SpeechDraft) => void;
  blocked: boolean; run: (action: string, args?: any) => Promise<any>; openModels?: () => void;
}) {
  const [sending, setSending] = useState(false);
  const models: any[] = speech.models || [];
  const wantedModel = draft.modelId ?? speech.modelId;
  const model = models.find(item => item.id === wantedModel) || models[0];
  const voices = model?.savedVoices ? profiles.filter(profile => profile.kind === 'reference') : [];
  const wantedVoice = draft.profileId ?? speech.profileId ?? '';
  const voice = voices.find(profile => profile.id === wantedVoice) || (model?.ownVoice ? undefined : voices[0]);
  const destination = draft.destination ?? speech.destination ?? 'headphones';
  const transcript = voice ? draft.transcripts[voice.id] ?? speech.transcripts?.find((item: any) => item.id === voice.id)?.text ?? '' : '';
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
  const needsVoice = !model.ownVoice && !voice;
  const canSpeak = !disabled && !needsVoice && !!draft.text.trim() && !(voice && model.needsWords && !transcript.trim());
  const speak = () => {
    if (canSpeak) void send('speechSay', { text: draft.text, modelId: model.id, destination, ...(voice ? { profileId: voice.id, transcript } : {}) });
  };

  return <div className="voice-workbench">
    <Card className="voice-route-card" title="Model & voice" description="Choose what speaks and how it sounds.">
      <Field label="Text to speech model">
        <Select value={model.id} disabled={disabled} onValueChange={modelId => update({ modelId })}>
          {models.map(item => <SelectOption key={item.id} value={item.id}>{item.name}</SelectOption>)}
        </Select>
      </Field>
      <Field label="Voice" hint={!model.savedVoices ? 'This model speaks only in its own voice.' : needsVoice ? 'This model copies a saved voice. Create one from a clip in Your voices first.' : undefined}>
        <Select value={voice?.id || ''} disabled={disabled} onValueChange={profileId => update({ profileId })}>
          {(model.ownVoice || needsVoice) && <SelectOption value="">{needsVoice ? 'No saved voice yet' : 'The model’s own voice'}</SelectOption>}
          {voices.map(profile => <SelectOption key={profile.id} value={profile.id}>{profile.name}</SelectOption>)}
        </Select>
      </Field>
      {voice && <Field label="Words in the saved clip" hint={model.needsWords
        ? 'Type exactly what is said in this voice’s clip. This model needs it.' : 'Optional. Typing exactly what is said in this voice’s clip can make some models sound closer.'}>
        <Textarea rows={3} maxLength={1000} value={transcript} disabled={disabled}
          onChange={event => update({ transcripts: { ...draft.transcripts, [voice.id]: event.target.value } })} />
      </Field>}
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
        </>}
      </div>
      {status.error && !active && <Notice tone="danger">{status.error}</Notice>}
      {active && <StatusText live>{stages[status.stage] || ''}</StatusText>}
    </Card>
  </div>;
}
