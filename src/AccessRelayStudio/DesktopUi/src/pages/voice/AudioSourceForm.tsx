import { useState } from 'react';
import { Button, Checkbox, Field, Icon, Input, Notice } from '../../ui';

/** An installed add-on that supplies audio. The add-on provides all of its own text. */
export interface AudioSource {
  id: string;
  form: { label: string; placeholder: string; hint: string };
  setup?: { title: string; details: string } | null;
}

export interface AudioSourceProps {
  sources?: AudioSource[];
  action?: 'datasetFetch' | 'soundFetch';
  busy: string;
  blocked: boolean;
  run: (action: string, args?: any) => Promise<any>;
}

export function DialogueIsolation({ available, checked, blocked, onChange, hint, label = 'Isolate dialogue' }: {
  available: boolean; checked: boolean; blocked: boolean; onChange: (checked: boolean) => void; hint: string; label?: string;
}) {
  return <div>
    <label className="check-row">
      <Checkbox disabled={blocked || !available} checked={available && checked} onChange={event => onChange(event.target.checked)} />
      {label}
    </label>
    <p className="field-hint">{available ? hint : 'The speech cleanup model is missing. Repair or reinstall Studio to restore it.'}</p>
  </div>;
}

/** Offers every installed audio add-on beside the file picker. Shows nothing without one. */
export function AudioSourceForms({ sources = [], ...props }: AudioSourceProps) {
  return <>{sources.map(source => <AudioSourceForm key={source.id} source={source} {...props} />)}</>;
}

function AudioSourceForm({ source, busy, blocked, run, action = 'datasetFetch' }: Omit<AudioSourceProps, 'sources'> & { source: AudioSource }) {
  const [input, setInput] = useState('');
  const [started, setStarted] = useState('');
  const { form, setup } = source;
  const ready = !setup && !blocked && !!input.trim();

  // Another add-on can run the same action, so only the one that started it shows progress.
  async function start(name: string, args: any) {
    setStarted(name);
    try { return await run(name, args); } finally { setStarted(''); }
  }
  async function add() {
    if (ready && await start(action, { source: source.id, input })) setInput('');
  }

  return <section className="audio-source" aria-label={form.label}>
    <Field label={form.label} hint={form.hint}>
      <div className="audio-source-row">
        <Input value={input} placeholder={form.placeholder} disabled={blocked}
          onChange={event => setInput(event.target.value)}
          onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); void add(); } }} />
        <Button busy={busy === action && started === action} disabled={!ready} onClick={() => void add()}><Icon name="download" size={17} />Get audio</Button>
      </div>
    </Field>
    {setup && (
      <Notice title={setup.title}>
        <p>{setup.details}</p>
        <Button className="voice-dataset-download" busy={busy === 'sourceSetUp' && started === 'sourceSetUp'} disabled={blocked}
          onClick={() => void start('sourceSetUp', { source: source.id })}>
          <Icon name="download" size={17} />Set up
        </Button>
      </Notice>
    )}
  </section>;
}
