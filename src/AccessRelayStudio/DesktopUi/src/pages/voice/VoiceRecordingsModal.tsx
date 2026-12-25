import { useEffect, useMemo, useState } from 'react';
import { AudioSourceForms, DialogueIsolation, type AudioSource } from './AudioSourceForm';
import { Badge, Button, Checkbox, Disclosure, EmptyState, Field, Icon, Input, Meter, Modal, Notice, SelectableCard, Toggle, useUnsavedChanges } from '../../ui';

interface Piece { id: number; recording: number; startMs: number; durationMs: number; speaker: number; clarity: number }
interface Recording { id: string; name: string; durationMs: number; isolateDialogue: boolean }
export interface VoiceDataset {
  detectionInstalled: boolean; maxMinutes: number;
  referenceMs: number; trainingMs: number; maxTrainingMs: number;
  recordings: Recording[]; pieces?: Piece[] | null;
}

const PAGE = 25;
export const speechTime = (ms: number) => ms < 60_000 ? `${(ms / 1000).toFixed(ms < 10_000 ? 1 : 0)} s`
  : `${Math.floor(Math.round(ms / 1000) / 60)}:${String(Math.round(ms / 1000) % 60).padStart(2, '0')} min`;
const total = (pieces: Piece[]) => pieces.reduce((sum, piece) => sum + piece.durationMs, 0);
const clearest = (pieces: Piece[]) => pieces.reduce((best, piece) => piece.clarity > best.clarity ? piece : best);

export function VoiceRecordingsModal({ open, onClose, onSaved, dataset, audioSources, musicRemovalAvailable, status, error, busy, blocked, run, onCancel, openModels }: {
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
  openModels?: () => void;
}) {
  const { recordings, detectionInstalled } = dataset;
  const pieces = dataset.pieces || undefined;
  const [singleSpeaker, setSingleSpeaker] = useState(false);
  const [isolate, setIsolate] = useState(true);
  useEffect(() => { if (!open) setIsolate(true); }, [open]);
  const isolateDialogue = musicRemovalAvailable && isolate;
  const [chosen, setChosen] = useState<number[]>([]);
  const [excluded, setExcluded] = useState<number[]>([]);
  const [shown, setShown] = useState(PAGE);
  const [name, setName] = useState('');
  const [keepTraining, setKeepTraining] = useState(true);
  useUnsavedChanges(open && !!pieces && (!!name.trim() || excluded.length > 0));

  // The person who talks most comes first.
  const speakers = useMemo(() => {
    const groups = new Map<number, Piece[]>();
    for (const piece of pieces || []) groups.set(piece.speaker, [...groups.get(piece.speaker) || [], piece]);
    return [...groups].map(([id, items]) => ({ id, items, ms: total(items) })).sort((a, b) => b.ms - a.ms);
  }, [pieces]);
  // A new analysis renumbers speakers and pieces, so an earlier choice no longer applies.
  const analysis = pieces?.map(piece => `${piece.speaker}:${piece.recording}:${piece.startMs}`).join();
  useEffect(() => {
    setChosen(speakers.length === 1 ? [speakers[0].id] : []); setExcluded([]); setShown(PAGE);
  }, [analysis]);

  const candidates = (pieces || []).filter(piece => chosen.includes(piece.speaker));
  const kept = candidates.filter(piece => !excluded.includes(piece.id));
  const keptMs = total(kept);
  const playing = status.datasetPiece;
  const play = (piece: Piece) => void (playing === piece.id ? run('datasetPause') : run('datasetPlay', { piece: piece.id }));
  const toggle = (list: number[], value: number) => list.includes(value) ? list.filter(item => item !== value) : [...list, value];
  const needsDownload = !detectionInstalled && !singleSpeaker;

  const sourceForms = <>
    <DialogueIsolation available={musicRemovalAvailable} checked={isolateDialogue} blocked={blocked} onChange={setIsolate}
      label={recordings.length ? 'Isolate dialogue in new recordings' : 'Isolate dialogue'}
      hint="Reduce music and background sounds on this PC before finding speech. You can change this for each recording." />
    <AudioSourceForms action="datasetFetch" sources={audioSources} busy={busy} blocked={blocked}
      run={(action, args) => run(action, action === 'datasetFetch' ? { ...args, isolateDialogue } : args)} />
  </>;

  async function save() {
    const saved = await run('datasetSave', { name, pieces: kept.map(piece => piece.id), keepTraining });
    if (saved) { setName(''); onSaved(); }
  }

  return <Modal
    wide
    open={open}
    onClose={onClose}
    onFiles={blocked ? undefined : files => void run('datasetDrop', { isolateDialogue }, files)}
    dropLabel="Drop the recordings to add them"
    title="Build a voice from recordings"
    description="Add recordings, pick the person you want, and Studio splices their cleanest speech together."
    footer={<>
      <Button onClick={onClose} disabled={blocked}>Close</Button>
      {pieces
        ? <Button variant="primary" busy={busy === 'datasetSave'} disabled={blocked || keptMs < 1000 || !name.trim()} onClick={() => void save()}>
            <Icon name="save" size={17} />Save voice
          </Button>
        : <Button variant="primary" busy={busy === 'datasetAnalyze'} disabled={blocked || !recordings.length || needsDownload}
            onClick={() => void run('datasetAnalyze', { singleSpeaker })}>
            <Icon name="search" size={17} />{singleSpeaker ? 'Find clean speech' : 'Find speakers'}
          </Button>}
    </>}
  >
    {error && <Notice tone="danger">{error}</Notice>}
    {status.datasetError && <Notice tone="danger">{status.datasetError}</Notice>}
    {status.busy && <Notice title={status.message} announce={false}><Button variant="ghost" onClick={onCancel}>Cancel</Button></Notice>}
    {!recordings.length ? <>
      <EmptyState
        icon="audio"
        title="Add one or more recordings"
        description={`Drop audio or video files here, or browse for them. Use up to ${dataset.maxMinutes} minutes in total. Other people can be talking in them too.`}
        action={<Button variant="primary" busy={busy === 'datasetAdd'} disabled={blocked} onClick={() => void run('datasetAdd', { isolateDialogue })}>
          <Icon name="plus" size={17} />Add recordings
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
              {!pieces && musicRemovalAvailable && <label className="check-row">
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

        {!pieces && <>
          <Toggle label="Only one person talks in these recordings" description="Skips telling voices apart and just finds the clean speech."
            checked={singleSpeaker} disabled={blocked} onChange={setSingleSpeaker} />
          {needsDownload && (
            <Notice title="Telling people apart needs speaker detection">
              <p>Get it from the voice models in Marketplace. It runs on this PC, and your recordings stay here while you do.</p>
              {openModels && <Button className="voice-dataset-download" disabled={blocked} onClick={openModels}><Icon name="store" size={17} />Get speaker detection in Marketplace</Button>}
            </Notice>
          )}
        </>}

        {pieces && <>
          <section className="voice-dataset-section" aria-label="People">
            <div className="voice-dataset-heading">
              <h3>{speakers.length === 1 ? 'Clean speech found' : 'Whose voice do you want?'}</h3>
              <Button variant="ghost" disabled={blocked} onClick={() => void run('datasetAnalyze', { singleSpeaker })}><Icon name="refresh" size={17} />Check again</Button>
            </div>
            {speakers.length > 1 && <p className="muted">Play each one to check. If the same person shows up twice, choose both.</p>}
            <div className="voice-speaker-grid">
              {speakers.map((speaker, index) => {
                const sample = clearest(speaker.items);
                const label = 'Speaker ' + (index + 1);
                return <div className="voice-speaker" key={speaker.id}>
                  <SelectableCard selected={chosen.includes(speaker.id)} aria-pressed={chosen.includes(speaker.id)} disabled={blocked}
                    onClick={() => setChosen(toggle(chosen, speaker.id))}>
                    <span><strong>{label}</strong><small>{speechTime(speaker.ms)} of clean speech · {new Set(speaker.items.map(piece => piece.recording)).size} of {recordings.length} recordings</small></span>
                    {chosen.includes(speaker.id) && <Icon name="check" size={17} />}
                  </SelectableCard>
                  <Button aria-label={(playing === sample.id ? 'Stop ' : 'Play ') + label} disabled={blocked} onClick={() => play(sample)}>
                    <Icon name={playing === sample.id ? 'pause' : 'play'} size={17} />
                  </Button>
                </div>;
              })}
            </div>
          </section>

          {chosen.length > 0 && <>
            <section className="voice-dataset-section" aria-label="Amount of speech">
              <Meter label={`Voice cloning: ${speechTime(Math.min(keptMs, dataset.referenceMs))} of ${speechTime(dataset.referenceMs)}`} value={Math.min(keptMs, dataset.referenceMs)} max={dataset.referenceMs} />
              <Meter label={`Voice training: ${speechTime(Math.min(keptMs, dataset.trainingMs))} of ${speechTime(dataset.trainingMs)}`} value={Math.min(keptMs, dataset.trainingMs)} max={dataset.trainingMs} />
              <p className="field-hint">{keptMs < 10_000 ? 'This is very little speech. Add more recordings of this person for a closer match.'
                : keptMs < dataset.trainingMs ? 'There is enough to clone this voice. Add more recordings of this person to reach the amount for training.'
                  : 'There is enough for cloning and for training.'}</p>
            </section>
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
            <Toggle label="Keep extra speech for training" checked={keepTraining} disabled={blocked} onChange={setKeepTraining}
              description={`Saves up to ${dataset.maxTrainingMs / 60_000} minutes with this voice. You can then choose Train this voice from its menu.`} />
            <Field label="Voice name" hint="Use your own voice or one you have permission to use. Your recordings stay unchanged.">
              <Input value={name} maxLength={80} disabled={blocked} onChange={event => setName(event.target.value)} />
            </Field>
          </>}
        </>}
      </div>
    )}
  </Modal>;
}
