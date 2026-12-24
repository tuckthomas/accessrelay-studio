import { useEffect, useState } from 'react';
import { Button, DiscardDialog, Field, Icon, Modal, Notice, StatusText, Textarea, useUnsavedChanges } from '../../ui';

/** The words said in a saved voice's clip. Some text to speech models need them to copy the voice. */
export function VoiceWordsModal({ profile, saved, canTranscribe, busy, blocked, error, run, onCancel, onClose, openModels }: {
  profile?: any; saved: string; canTranscribe: boolean; busy: string; blocked: boolean; error: string;
  run: (action: string, args?: any) => Promise<any>; onCancel: () => void; onClose: () => void; openModels?: () => void;
}) {
  const [text, setText] = useState(saved);
  const [leaving, setLeaving] = useState<(() => void) | null>(null);
  useEffect(() => { setText(saved); }, [profile?.id, saved]);
  const dirty = !!profile && text !== saved;
  useUnsavedChanges(dirty);
  const leave = (next: () => void) => { if (blocked) return; if (dirty) setLeaving(() => next); else next(); };
  const writing = busy === 'profileTranscribe';

  return <>
    <Modal open={!!profile} onClose={() => leave(onClose)} title="Words in the clip"
      description={`What is said in the clip of “${profile?.name ?? ''}”. Some text to speech models need this to copy the voice.`}
      footer={<>
        <Button onClick={() => writing ? onCancel() : leave(onClose)} disabled={blocked && !writing}>Cancel</Button>
        <Button variant="primary" busy={busy === 'profileWords'} disabled={blocked || !dirty}
          onClick={async () => { if (await run('profileWords', { id: profile.id, text })) onClose(); }}>Save</Button>
      </>}>
      <div className="stack-sm">
        {error && <Notice tone="danger">{error}</Notice>}
        <Field label="Words" hint="Fix anything that was heard wrong. The words should match the clip exactly.">
          <Textarea rows={5} maxLength={1000} value={text} disabled={blocked} onChange={event => setText(event.target.value)} />
        </Field>
        <div className="row">
          {canTranscribe ? <Button busy={writing} disabled={blocked} onClick={async () => {
            const result = await run('profileTranscribe', { id: profile.id });
            if (result) setText(result.text);
          }}><Icon name="mic" size={17} />Write them down for me</Button>
            : openModels && <Button disabled={blocked} onClick={() => leave(openModels)}><Icon name="store" size={17} />Get speech to text models</Button>}
        </div>
        {writing ? <StatusText live>Listening to the clip…</StatusText>
          : !canTranscribe && <p className="field-hint">With a speech to text model, Studio writes down the words by itself when you save a voice.</p>}
      </div>
    </Modal>
    <DiscardDialog open={leaving !== null} onKeep={() => setLeaving(null)} onDiscard={() => { const next = leaving; setLeaving(null); setText(saved); next?.(); }} />
  </>;
}
