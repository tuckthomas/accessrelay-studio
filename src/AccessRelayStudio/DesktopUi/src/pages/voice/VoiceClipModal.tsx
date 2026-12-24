import { Button, Disclosure, EmptyState, Field, Icon, Input, Modal, Notice, Slider, Toggle } from '../../ui';
import { AudioSourceForms, type AudioSource } from './AudioSourceForm';
import { VoiceWaveform } from './VoiceWaveform';

export function VoiceClipModal({
  open, onClose, error, status, blocked, clip, clipDuration, trim, setTrim, selectionMs, clipCanSave,
  editorName, setEditorName, playhead, setPlayhead, busy, musicRemovalAvailable, audioSources, run,
  onBrowse, onFiles, onClear, onSave, onPlayPause, onClean, onUseCleaned,
}: {
  open: boolean;
  onClose: () => void;
  error: string;
  status: any;
  blocked: boolean;
  clip: any;
  clipDuration: number;
  trim: { startMs: number; endMs: number };
  setTrim: (next: { startMs: number; endMs: number }) => void;
  selectionMs: number;
  clipCanSave: boolean;
  editorName: string;
  setEditorName: (name: string) => void;
  playhead: number;
  setPlayhead: (ms: number) => void;
  busy: string;
  musicRemovalAvailable: boolean;
  audioSources?: AudioSource[];
  run: (action: string, args?: any) => Promise<any>;
  onBrowse: () => void;
  onFiles: (files: File[]) => void;
  onClear: () => void;
  onSave: () => void;
  onPlayPause: () => void;
  onClean: () => void;
  onUseCleaned: (enabled: boolean) => void;
}) {
  return <Modal
    wide
    open={open}
    onClose={onClose}
    onFiles={blocked ? undefined : onFiles}
    dropLabel="Drop the clip to use it"
    title="Create a reference voice"
    description="Choose the part of a clip that sounds most like the voice you want."
    footer={<>
      <Button onClick={onClose} disabled={blocked}>Close</Button>
      <Button variant="primary" busy={busy === 'clipSave'} disabled={blocked || !clipCanSave || !clip} onClick={onSave}>
        <Icon name="save" size={17} />Save reference voice
      </Button>
    </>}
  >
    {error && <Notice tone="danger">{error}</Notice>}
    {status.busy && (
      <Notice title={status.message}>
        <Button variant="ghost" onClick={onClear}>Cancel</Button>
      </Notice>
    )}
    {!clip ? <>
      <EmptyState
        icon="waves"
        title="Start with a speech clip"
        description="Drop an audio or video file here, or browse for one. Clear speech from one person works best."
        action={
          <Button variant="primary" busy={busy === 'clipBrowse'} disabled={blocked} onClick={onBrowse}>
            <Icon name="folder" size={17} />Browse files
          </Button>
        }
      />
      <AudioSourceForms action="clipFetch" sources={audioSources} busy={busy} blocked={blocked} run={run} />
    </> : (
      <div className="voice-editor-content">
        <div className="voice-editor-file">
          <span>
            <Icon name="audio" />
            <strong>{clip.name}</strong>
            <span className="muted">{(clipDuration / 1000).toFixed(1)} s total</span>
          </span>
          <div className="voice-library-actions">
            <Button variant="ghost" disabled={blocked} onClick={onBrowse}>Choose another clip</Button>
            <Button variant="ghost" disabled={blocked} onClick={onClear}>Clear editor</Button>
          </div>
        </div>
        <VoiceWaveform
          bins={clip.waveform || []}
          durationMs={clipDuration}
          startMs={trim.startMs}
          endMs={trim.endMs}
          positionMs={status.clipPositionMs || trim.startMs}
          disabled={blocked}
          onChange={setTrim}
        />
        <div className="voice-trim-fields">
          <Field label="Start (seconds)">
            <Input
              type="number"
              min={0}
              max={clipDuration / 1000}
              step="0.001"
              value={trim.startMs / 1000}
              disabled={blocked}
              onChange={event => setTrim({ ...trim, startMs: Math.max(0, Math.round(Number(event.target.value) * 1000)) })}
            />
          </Field>
          <Field label="End (seconds)">
            <Input
              type="number"
              min={0}
              max={clipDuration / 1000}
              step="0.001"
              value={trim.endMs / 1000}
              disabled={blocked}
              onChange={event => setTrim({ ...trim, endMs: Math.min(clipDuration, Math.round(Number(event.target.value) * 1000)) })}
            />
          </Field>
          <div className="voice-selection-length">
            <strong>{(selectionMs / 1000).toFixed(3)} s</strong>
            <span className="muted">selected · 1–30 s to save</span>
          </div>
        </div>
        <Field label="Audition position" hint={status.clipPlaying ? 'Pause to choose another starting point.' : 'Choose a starting point within the selection.'}>
          <Slider
            min={trim.startMs}
            max={Math.max(trim.startMs, trim.endMs)}
            step={10}
            disabled={blocked || status.clipPlaying}
            value={status.clipPlaying ? Math.max(trim.startMs, Math.min(trim.endMs, status.clipPositionMs || trim.startMs)) : Math.max(trim.startMs, Math.min(trim.endMs, playhead))}
            onChange={event => setPlayhead(Number(event.target.value))}
          />
        </Field>
        <div className="voice-editor-transport">
          <Button active={!!status.clipPlaying} aria-pressed={undefined} disabled={blocked || selectionMs < 1000 || selectionMs > 300_000} onClick={onPlayPause}>
            <Icon name={status.clipPlaying ? 'pause' : 'play'} size={17} />{status.clipPlaying ? 'Pause' : 'Play selection'}
          </Button>
          <span className="field-hint">Audition uses the Windows default playback device.</span>
        </div>
        {status.clipError && <Notice tone="danger">{status.clipError}</Notice>}
        <Disclosure title="Speech cleanup" meta="Optional">
          <p className="muted">Separate speech from background music locally. Audition the result before saving.</p>
          <Button disabled={blocked || !musicRemovalAvailable || selectionMs < 1000 || selectionMs > 300_000} onClick={onClean}>
            <Icon name="waves" size={17} />Remove background music
          </Button>
          {!musicRemovalAvailable && <p className="field-hint">To remove background music, get MRX music removal from the voice models in Marketplace.</p>}
          {clip.hasCleaned && (
            <Toggle
              label="Use cleaned speech"
              description="Applies to audition and the saved reference clip."
              checked={clip.useCleaned === true}
              disabled={blocked}
              onChange={onUseCleaned}
            />
          )}
        </Disclosure>
        <Field label="Voice name" hint="Your trimmed reference is saved locally. The original audio or video stays unchanged.">
          <Input value={editorName} maxLength={80} disabled={blocked} onChange={event => setEditorName(event.target.value)} />
        </Field>
        {(selectionMs < 1000 || selectionMs > 30_000) && (
          <Notice tone="warning">Select between 1 and 30 seconds to save a reference voice. Longer selections, up to five minutes, can be auditioned or cleaned first.</Notice>
        )}
      </div>
    )}
  </Modal>;
}
