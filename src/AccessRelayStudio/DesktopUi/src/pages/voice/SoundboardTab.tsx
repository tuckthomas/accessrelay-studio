import { useEffect, useState } from 'react';
import { Button, Card, ConfirmDialog, DeleteIcon, Field, Icon, Input, Notice, Select, SelectOption, StatusText, Toggle, type PageProps } from '../../ui';
import { AudioSourceForms, type AudioSource } from './AudioSourceForm';
import { VoiceWaveform } from './VoiceWaveform';

type Sound = { id: string; name: string; durationMs: number; binding: string; builtIn: boolean };
type Clip = { name: string; durationMs: number; waveform: { minimum: number; maximum: number }[] };
type Board = { sounds: Sound[]; bindings: string[]; destination: string; enabled: boolean; clip?: Clip; error?: string };
type Actions = { blocked: boolean; run: PageProps['command'] };
const seconds = (ms: number) => (ms / 1000).toFixed(2) + ' s';

function ClipEditor({ clip, blocked, run }: Actions & { clip: Clip }) {
  const [name, setName] = useState(clip.name.slice(0, 80));
  const [range, setRange] = useState({ startMs: 0, endMs: Math.min(clip.durationMs, 30000) });
  const length = range.endMs - range.startMs;
  const valid = length >= 100 && length <= 30000;
  return <Card title="Trim sound" className="voice-route-card" description="Select 0.1 to 30 seconds. Preview plays locally.">
    <Field label="Sound name"><Input value={name} disabled={blocked} maxLength={80} onChange={e => setName(e.target.value)} /></Field>
    <VoiceWaveform label="Sound" bins={clip.waveform} durationMs={clip.durationMs} {...range} minimumMs={100}
      disabled={blocked} positionMs={-1} onChange={setRange} />
    <div className="row">
      <StatusText>{seconds(range.startMs)} – {seconds(range.endMs)} · {seconds(length)}</StatusText>
      <Button disabled={blocked || !valid} onClick={() => void run('soundPreview', range)}>Preview</Button>
      <Button variant="primary" disabled={blocked || !valid || !name.trim()}
        onClick={() => void run('soundSave', { ...range, name: name.trim() })}>Save sound</Button>
      <Button variant="ghost" disabled={blocked} onClick={() => void run('soundClear')}>Cancel</Button>
    </div>
  </Card>;
}

export function SoundboardTab({ board, status, blocked, run, command, sources, busy }: Actions & {
  sources?: AudioSource[]; busy: string;
  board?: Board; status?: { error?: string; playing?: string }; command: PageProps['command'];
}) {
  const [remove, setRemove] = useState<Sound | null>(null);
  const [importOpen, setImportOpen] = useState(false);
  const hasSources = !!sources?.length;
  useEffect(() => {
    if (board?.clip || !hasSources) setImportOpen(false);
  }, [board?.clip, hasSources]);
  if (!board || board.error) return <Notice tone="danger">{board?.error || 'Soundboard unavailable.'}</Notice>;
  return <>
    <Card title="Soundboard" className="voice-route-card"
      actions={<Button variant="primary" disabled={blocked || !!board.clip} aria-expanded={hasSources ? importOpen : undefined}
        onClick={() => hasSources ? setImportOpen(open => !open) : void run('soundBrowse')}>Import audio or video</Button>}>
      {hasSources && importOpen && !board.clip && <section className="page-stack" aria-label="Import source">
        <div className="row">
          <Button disabled={blocked} onClick={() => void run('soundBrowse')}>Choose a local file</Button>
        </div>
        <AudioSourceForms sources={sources} busy={busy} blocked={blocked} run={run} action="soundFetch" />
      </section>}
      <StatusText>For Elite paddles or other custom controls, add a sound in Script Builder and assign the macro under Controls → Button mapping.</StatusText>
      <div className="form-grid">
        <Field label="Play sounds through">
          <Select value={board.destination} disabled={blocked} onValueChange={destination => void run('soundRoute', { destination })}>
            <SelectOption value="headphones">Headphones or speakers</SelectOption>
            <SelectOption value="xbox">Xbox chat</SelectOption>
            <SelectOption value="virtual">Virtual microphone</SelectOption>
          </Select>
        </Field>
        <Toggle label="Enable shortcuts" checked={board.enabled} disabled={blocked || !board.sounds.some(s => s.binding)}
          description="New assignments enable shortcuts across apps, including while typing. Studio remembers this setting. Controller buttons still reach the game."
          onChange={enabled => void run('soundEnable', { enabled })} />
      </div>
      {!board.enabled && board.sounds.some(s => s.binding) && <StatusText>Shortcuts are off. Turn on Enable shortcuts to use saved bindings.</StatusText>}
      {board.clip && board.enabled && <StatusText>Shortcuts pause while trimming a sound.</StatusText>}
      {board.destination !== 'headphones' && <StatusText>Stop live voice on this destination before sending sounds.</StatusText>}
      {status?.playing && <div className="row" role="status">Playing {status.playing}
        <Button onClick={() => void run('soundStop')}>Stop sound</Button></div>}
      {status?.error && <Notice tone="danger">{status.error}</Notice>}
    </Card>
    {board.clip && <ClipEditor clip={board.clip} blocked={blocked} run={run} />}
    <div className="form-grid">
      {board.sounds.map(sound => <Card key={sound.id} title={sound.name} className="voice-route-card"
        description={(sound.builtIn ? 'Built-in · ' : '') + seconds(sound.durationMs)}
        actions={<div className="row">
          <Button aria-label={'Play ' + sound.name} disabled={blocked} onClick={() => void run('soundPlay', { id: sound.id })}>
            <Icon name="play" size={17} />Play
          </Button>
          <DeleteIcon tooltip="Delete sound" label={'Delete ' + sound.name}
            disabled={blocked} onActivate={() => setRemove(sound)} />
        </div>}>
        <Field label="Keyboard key or controller button">
          <Select value={sound.binding || 'none'} disabled={blocked}
            onValueChange={value => void run('soundBind', { id: sound.id, binding: value === 'none' ? '' : value })}>
            <SelectOption value="none">Unassigned</SelectOption>
            {board.bindings.map(binding => <SelectOption key={binding} value={binding}>{binding}</SelectOption>)}
          </Select>
        </Field>
      </Card>)}
    </div>
    <ConfirmDialog open={!!remove} title="Delete sound?" description={remove?.builtIn
      ? `Remove "${remove.name}" and its shortcut from the soundboard?`
      : `Remove "${remove?.name}" and its shortcut? The original file is kept.`}
      confirmLabel="Delete" onClose={() => setRemove(null)} onConfirm={async () => { if (remove) await command('soundRemove', { id: remove.id }); }} />
  </>;
}
