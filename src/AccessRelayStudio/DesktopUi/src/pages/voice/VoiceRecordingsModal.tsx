import { useEffect, useMemo, useState } from 'react';
import { AudioSourceForms, DialogueIsolation, type AudioSource } from './AudioSourceForm';
import { Badge, Button, Checkbox, Disclosure, EmptyState, Field, Icon, Input, Meter, Modal, Notice, SelectableCard, Toggle, useUnsavedChanges } from '../../ui';

interface Piece { id: number; recording: number; startMs: number; durationMs: number; speaker: number; clarity: number }
interface Recording { id: string; name: string; durationMs: number; isolateDialogue: boolean }
export interface VoiceDataset {
  analysisId: string; maxMinutes: number;
  referenceMs: number; trainingMs: number; maxTrainingMs: number;
  recordings: Recording[]; pieces?: Piece[] | null;
}

const PAGE = 25;
export const speechTime = (ms: number) => ms < 60_000 ? `${(ms / 1000).toFixed(ms < 10_000 ? 1 : 0)} s`
  : `${Math.floor(Math.round(ms / 1000) / 60)}:${String(Math.round(ms / 1000) % 60).padStart(2, '0')} min`;
const total = (pieces: Piece[]) => pieces.reduce((sum, piece) => sum + piece.durationMs, 0);

export function VoiceRecordingsModal({ open, onClose, onSaved, dataset, audioSources, musicRemovalAvailable, status, error, busy, blocked, run, onCancel, reference = false }: {
  open: boolean;
  onClose: () => void;
  onSaved: () => void;
  dataset: VoiceDataset;
  audioSources?: AudioSource[];
  musicRemovalAvailable: boolean;
  status: any;
  error: string;
  busy: string;
  blocked: boolean;
  run: (action: string, args?: any, files?: File[]) => Promise<any>;
  onCancel: () => void;
  reference?: boolean;
}) {
  const { recordings, analysisId } = dataset;
  const pieces = dataset.pieces || undefined;
  const [isolate, setIsolate] = useState(true);
  useEffect(() => { setIsolate(true); }, [open, recordings.length]);
  const isolateDialogue = musicRemovalAvailable && isolate;
  const [chosen, setChosen] = useState<number | null>(null);
  const [excluded, setExcluded] = useState<number[]>([]);
  const [shown, setShown] = useState(PAGE);
  const [name, setName] = useState('');
  const [keepTraining, setKeepTraining] = useState(true);
  useUnsavedChanges(open && !!pieces && ((!reference && !!name.trim()) || excluded.length > 0));

  // The person who talks most comes first.
  const speakers = useMemo(() => {
    const groups = new Map<number, Piece[]>();
    for (const piece of pieces || []) {
      if (!groups.has(piece.speaker)) groups.set(piece.speaker, []);
      groups.get(piece.speaker)!.push(piece);
    }
    return [...groups].map(([id, items]) => ({ id, items, ms: total(items) })).sort((a, b) => b.ms - a.ms);
  }, [pieces]);
  // A new analysis renumbers speakers and pieces, so an earlier choice no longer applies.
  useEffect(() => {
    setChosen(speakers.length === 1 ? speakers[0].id : null);
    setExcluded([]); setShown(PAGE);
  }, [analysisId]);
  useEffect(() => { if (!recordings.length) setName(''); }, [recordings.length]);
  const candidates = speakers.find(speaker => speaker.id === chosen)?.items || [];
  const kept = candidates.filter(piece => !excluded.includes(piece.id));
  const keptMs = total(kept);
  const playing = status.datasetPiece;
  const play = (piece: Piece) => void (playing === piece.id ? run('datasetPause') : run('datasetPlay', { analysisId, piece: piece.id }));
  const toggle = (list: number[], value: number) => list.includes(value) ? list.filter(item => item !== value) : [...list, value];
  function playSpeaker(speaker: number) {
    if (status.playingSpeaker === speaker) void run('datasetPause');
    else void run('datasetPlaySpeaker', { analysisId, speaker });
  }

  const sourceForms = <>
    <DialogueIsolation available={musicRemovalAvailable} checked={isolateDialogue} blocked={blocked} onChange={setIsolate}
      label={recordings.length ? 'Isolate dialogue in new recordings' : 'Isolate dialogue'}
      hint="Reduce music and background sounds before Studio finds speakers. Both steps run on this PC." />
    <AudioSourceForms sources={audioSources} busy={busy} blocked={blocked}
      run={(action, args) => run(action, action === 'datasetFetch' ? { ...args, isolateDialogue } : args)} />
  </>;

  async function save() {
    if (chosen === null || !kept.length) return;
    const selection = { analysisId, speaker: chosen, pieces: kept.map(piece => piece.id) };
    if (reference) {
      await run('datasetTrim', selection);
      return;
    }
    const saved = await run('datasetSave', { ...selection, name, keepTraining });
    if (saved) { setName(''); onSaved(); }
  }

  return <Modal
    wide
    open={open}
    onClose={onClose}
    onFiles={blocked ? undefined : files => void run('datasetDrop', { isolateDialogue }, files)}
    dropLabel={reference ? 'Drop the clip to use it' : 'Drop the recordings to add them'}
    title={reference ? 'Create a reference voice' : 'Build a voice from recordings'}
    description="Studio finds speakers automatically. Choose one person to keep only their speech."
    footer={<>
      <Button onClick={onClose} disabled={blocked}>Close</Button>
      {pieces ? (
        <Button variant="primary" busy={busy === (reference ? 'datasetTrim' : 'datasetSave')}
          disabled={blocked || keptMs < 1000 || (!reference && !name.trim())} onClick={() => void save()}>
          <Icon name={reference ? 'waves' : 'save'} size={17} />{reference ? 'Trim selected speech' : 'Save voice'}
        </Button>
      ) : recordings.length > 0 && !blocked && (
        <Button variant="primary" onClick={() => void run('datasetAnalyze')}><Icon name="refresh" size={17} />Retry speaker detection</Button>
      )}
    </>}
  >
    {error && <Notice tone="danger">{error}</Notice>}
    {status.datasetError && <Notice tone="danger">{status.datasetError}</Notice>}
    {status.busy && <Notice title={status.message} announce={false}><Button variant="ghost" onClick={onCancel}>Cancel</Button></Notice>}
    {!recordings.length ? <>
      <EmptyState
        icon="audio"
        title={reference ? 'Start with a speech clip' : 'Add one or more recordings'}
        description={`Drop audio or video files here, or browse for them. Use up to ${dataset.maxMinutes} minutes in total. Other people can be talking in them too.`}
        action={<Button variant="primary" busy={busy === 'datasetAdd'} disabled={blocked} onClick={() => void run('datasetAdd', { isolateDialogue })}>
          <Icon name="plus" size={17} />{reference ? 'Browse files' : 'Add recordings'}
        </Button>}
      />
      {sourceForms}
    </> : (
      <div className="voice-editor-content">
        <section className="voice-dataset-section" aria-label="Recordings">
          <div className="voice-dataset-heading">
            <h3>Recordings</h3>
            <div className="voice-library-actions">
              <Button variant="danger" disabled={blocked} onClick={() => void run('datasetClear')}>Remove all</Button>
              <Button busy={busy === 'datasetAdd'} disabled={blocked} onClick={() => void run('datasetAdd', { isolateDialogue })}><Icon name="plus" size={17} />Add recordings</Button>
            </div>
          </div>
          <ul className="voice-dataset-list">
            {recordings.map(recording => <li key={recording.id}>
              <Icon name="audio" size={18} />
              <span className="voice-dataset-name">{recording.name}</span>
              <span className="muted">{speechTime(recording.durationMs)}</span>
              {musicRemovalAvailable && <label className="check-row">
                <Checkbox aria-label={'Isolate dialogue in ' + recording.name} checked={recording.isolateDialogue} disabled={blocked}
                  onChange={event => void run('datasetIsolation', { id: recording.id, enabled: event.target.checked })} />
                Isolate dialogue
              </label>}
              <Button variant="danger" aria-label={'Remove ' + recording.name} disabled={blocked} onClick={() => void run('datasetRemove', { id: recording.id })}>
                <Icon name="x" size={16} />
              </Button>
            </li>)}
          </ul>
          {sourceForms}
        </section>

        {pieces && <>
          <section className="voice-dataset-section" aria-label="People">
            <div className="voice-dataset-heading">
              <h3>{speakers.length === 1 ? 'Clean speech found' : 'Whose voice do you want?'}</h3>
              <Button variant="ghost" disabled={blocked} onClick={() => void run('datasetAnalyze')}><Icon name="refresh" size={17} />Check again</Button>
            </div>
            <p className="muted">Play each speaker to listen. Select one to keep only their speech. Check the result for missed or mislabeled voices.</p>
            <div className="voice-speaker-grid">
              {speakers.map((speaker, index) => {
                const audible = status.playingSpeaker === speaker.id;
                const label = 'Speaker ' + (index + 1);
                return <div className="voice-speaker" key={speaker.id}>
                  <SelectableCard selected={chosen === speaker.id} aria-pressed={chosen === speaker.id} disabled={blocked}
                    onClick={() => {
                      if (chosen !== speaker.id) { setChosen(speaker.id); setExcluded([]); setShown(PAGE); }
                      if (!audible) playSpeaker(speaker.id);
                    }}>
                    <span><strong>{label}</strong><small>{speechTime(speaker.ms)} of clean speech · {new Set(speaker.items.map(piece => piece.recording)).size} of {recordings.length} recordings</small></span>
                    {chosen === speaker.id && <Icon name="check" size={17} />}
                  </SelectableCard>
                  <Button aria-label={(audible ? 'Stop ' : 'Play ') + label} disabled={blocked} onClick={() => playSpeaker(speaker.id)}>
                    <Icon name={audible ? 'pause' : 'play'} size={17} />
                  </Button>
                </div>;
              })}
            </div>
          </section>

          {chosen !== null && <>
            {reference ? <p className="field-hint">{speechTime(keptMs)} of selected speech. Trim it to 1–30 seconds on the next screen.</p> : (
              <section className="voice-dataset-section" aria-label="Amount of speech">
                <Meter label={`Voice cloning: ${speechTime(Math.min(keptMs, dataset.referenceMs))} of ${speechTime(dataset.referenceMs)}`} value={Math.min(keptMs, dataset.referenceMs)} max={dataset.referenceMs} />
                <Meter label={`Voice training: ${speechTime(Math.min(keptMs, dataset.trainingMs))} of ${speechTime(dataset.trainingMs)}`} value={Math.min(keptMs, dataset.trainingMs)} max={dataset.trainingMs} />
                <p className="field-hint">{keptMs < 10_000 ? 'This is very little speech. Add more recordings of this person for a closer match.'
                  : keptMs < dataset.trainingMs ? 'There is enough to clone this voice. Add more recordings of this person to reach the amount for training.'
                    : 'There is enough for cloning and for training.'}</p>
              </section>)}
            <Disclosure title="Choose the pieces yourself" meta={`${kept.length} of ${candidates.length} used`}>
              <ul className="voice-dataset-list">
                {candidates.slice(0, shown).map(piece => {
                  const label = `${recordings[piece.recording]?.name} at ${speechTime(piece.startMs)}`;
                  return <li key={piece.id}>
                    <Checkbox aria-label={'Use ' + label} checked={!excluded.includes(piece.id)} disabled={blocked} onChange={() => setExcluded(toggle(excluded, piece.id))} />
                    <span className="voice-dataset-name">{label}</span>
                    <span className="muted">{speechTime(piece.durationMs)}</span>
                    {piece.clarity >= 25 && <Badge tone="success">Clear</Badge>}
                    <Button variant="ghost" aria-label={(playing === piece.id ? 'Stop ' : 'Play ') + label} disabled={blocked} onClick={() => play(piece)}>
                      <Icon name={playing === piece.id ? 'pause' : 'play'} size={16} />
                    </Button>
                  </li>;
                })}
              </ul>
              {candidates.length > shown && <Button onClick={() => setShown(shown + PAGE)}>Show more</Button>}
            </Disclosure>
            {!reference && <>
              <Toggle label="Keep extra speech for training" checked={keepTraining} disabled={blocked} onChange={setKeepTraining}
                description={`Saves up to ${dataset.maxTrainingMs / 60_000} minutes with this voice. You can then choose Train this voice from its menu.`} />
              <Field label="Voice name" hint="Use your own voice or one you have permission to use. Your recordings stay unchanged.">
                <Input value={name} maxLength={80} disabled={blocked} onChange={event => setName(event.target.value)} />
              </Field>
            </>}
          </>}
        </>}
      </div>
    )}
  </Modal>;
}
