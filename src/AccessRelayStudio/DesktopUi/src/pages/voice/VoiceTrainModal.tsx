import { useState } from 'react';
import { Button, Icon, Meter, Modal, Notice, StatusText, Toggle } from '../../ui';
import { speechTime } from './VoiceRecordingsModal';

export interface VoiceTraining {
  installed: boolean; minimumMs: number; goalMs: number;
  gpu?: { supported: boolean; name?: string | null; reason?: string | null } | null;
  remoteProvider?: { id: string; name: string; ready: boolean; statusMessage?: string | null } | null;
}
export interface TrainingJob { profileId: string; name: string; stage: string; percent: number; running: boolean; stopping: boolean; error?: string | null }

const stages: Record<string, string> = {
  start: 'Getting ready', prepare: 'Reading the speech', train: 'Training',
};

/** Shown on the Voice page while a voice trains, and after it finishes or fails. */
export function TrainingNotice({ job, onCancel, onDismiss }: { job?: TrainingJob | null; onCancel: () => void; onDismiss: () => void }) {
  if (!job) return null;
  // The percentage changes often, so screen readers only hear the start and the result.
  if (job.running) return <Notice title={`Training “${job.name}”`} announce={false}>
    <div className="page-stack">
      <Meter label={job.stopping ? 'Stopping' : stages[job.stage] || 'Working'} value={job.percent} />
      <div className="row"><Button disabled={job.stopping} onClick={onCancel}>Stop training</Button></div>
    </div>
  </Notice>;
  return <Notice tone={job.error ? 'danger' : 'success'} title={job.error ? `“${job.name}” was not trained` : `“${job.name}” is trained`}>
    <div className="page-stack">
      <span>{job.error || 'Choose Use this voice to try it.'}</span>
      <div className="row"><Button onClick={onDismiss}>Dismiss</Button></div>
    </div>
  </Notice>;
}

export function VoiceTrainModal({ profile, onClose, training, job, error, blocked, running, busy, run, openModels }: {
  profile: any;
  onClose: () => void;
  training: VoiceTraining;
  job?: TrainingJob | null;
  error: string;
  blocked: boolean;
  running: boolean;
  busy: string;
  run: (action: string, args?: any) => Promise<any>;
  openModels?: () => void;
}) {
  const [longer, setLonger] = useState(false);
  const { gpu, remoteProvider } = training;
  const spoken = profile?.trainingMs || 0;
  const enough = spoken >= training.minimumMs;
  const canStart = remoteProvider ? remoteProvider.ready : (training.installed && !!gpu?.supported);

  async function start() {
    // A refused start leaves the reason in the dialog.
    if (await run('trainStart', { id: profile.id, longer }) !== undefined) onClose();
  }

  return (
    <Modal
      open={!!profile}
      onClose={onClose}
      title={profile?.trained ? `Train “${profile?.name}” again` : `Train “${profile?.name || ''}”`}
      description="Studio learns this voice from its recordings, so it doesn't have to copy a short clip each time."
      footer={<>
        <Button onClick={onClose}>Close</Button>
        {(remoteProvider || training.installed)
          ? <Button variant="primary" busy={busy === 'trainStart'} disabled={blocked || running || job?.running || !enough || !canStart} onClick={() => void start()}>Start training</Button>
          : openModels && <Button variant="primary" onClick={openModels}><Icon name="store" size={17} />Get RVC training in Marketplace</Button>}
      </>}
    >
      {error && <Notice tone="danger">{error}</Notice>}
      <Meter label={`Clean speech: ${speechTime(Math.min(spoken, training.goalMs))} of ${speechTime(training.goalMs)}`} value={Math.min(spoken, training.goalMs)} max={training.goalMs} />
      <p className="field-hint">{!enough ? 'Training needs at least one minute of clean speech. Use Build from recordings to make this voice with more.'
        : spoken < training.goalMs ? 'This is enough to try. Ten minutes or more usually sounds closer.' : 'This is a good amount.'}</p>
      {remoteProvider ? (
        <>
          <Notice tone={remoteProvider.ready ? 'info' : 'warning'} title={`Active AI provider: ${remoteProvider.name}`}>
            {remoteProvider.ready
              ? `Training will run using ${remoteProvider.name}. Change the active AI provider in Settings to train on this PC instead.`
              : remoteProvider.statusMessage || `${remoteProvider.name} is not ready yet.`}
          </Notice>
          <Toggle label="Train for longer" description="Takes three times as long. Try it if the first result isn't close enough."
            checked={longer} disabled={blocked} onChange={setLonger} />
        </>
      ) : (
        <>
          {!gpu ? <StatusText>Checking your graphics card…</StatusText>
            : gpu.reason && <Notice tone={gpu.supported ? 'warning' : 'danger'}>{gpu.reason}</Notice>}
          {!training.installed && <Notice title="Training needs an extra download">
            RVC voice training is in Marketplace, under voice models. Training runs on this PC, and your recordings are never uploaded.
          </Notice>}
          {training.installed && <>
            <Toggle label="Train for longer" description="Takes three times as long. Try it if the first result isn't close enough."
              checked={longer} disabled={blocked} onChange={setLonger} />
            <p className="field-hint">With 11 minutes of speech, an RTX 2070 took about 10 minutes. Training uses most of the graphics card, so close games and streams first. You can keep using the rest of Studio.</p>
          </>}
        </>
      )}
      {running && <StatusText tone="warning">Stop voice processing before you train.</StatusText>}
    </Modal>
  );
}
