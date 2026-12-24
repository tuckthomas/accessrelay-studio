import { useEffect, useState } from 'react';
import { Button, Card, ConfirmDialog, DiscardDialog, Disclosure, EmptyState, Field, Icon, Input, KeyValueList, ListRow, Modal, Notice, Textarea, useUnsavedChanges, type PageProps } from '../../ui';
import { stableEqual } from '../../hooks/useDraftSettings';
import { RecordPanel } from './RecordPanel';

export function LuaEditor({ state, status, command, initialId }: PageProps & { initialId?: string }) {
  const scripts = state.activeProfile?.luaScripts || [];
  const [selected, setSelected] = useState('');
  const [draft, setDraft] = useState<any>(null);
  const [original, setOriginal] = useState<any>(null);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const [deleting, setDeleting] = useState(false);
  const [recordOpen, setRecordOpen] = useState(false);
  const [discardRecording, setDiscardRecording] = useState(false);

  const open = async (id: string) => {
    setBusy('open'); setError('');
    try {
      const value = await command('luaGet', { id });
      setSelected(id); setDraft(value); setOriginal(value); setMessage('');
    } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
    finally { setBusy(''); }
  };

  useEffect(() => {
    setSelected(''); setDraft(null); setOriginal(null); setMessage('');
    if (initialId) void open(initialId);
  }, [state.activeProfile?.id, initialId]);

  const create = async () => {
    setBusy('new'); setError('');
    try {
      const value = await command('luaNew');
      setSelected(value.id); setDraft(value); setOriginal(null);
      setMessage('New script ready. Check it, then save it to this controller profile.');
    } catch (e) { setError(String(e)); }
    finally { setBusy(''); }
  };

  const dirty = !!draft && !stableEqual(draft, original);
  useUnsavedChanges(dirty);
  const [nextAction, setNextAction] = useState<(() => void) | null>(null);
  const transition = (action: () => void) => { if (dirty) setNextAction(() => action); else action(); };
  const recordingBusy = status.recording?.isRecording || !!status.recording?.pending;

  return <div className="split-grid lua-layout">
    <Card title="Your Lua scripts" description="Write a script or record controller input to create one.">
      <div className="stack">
        <div className="row">
          <Button onClick={() => transition(() => setRecordOpen(true))}><Icon name="radio" size={17} />Record input</Button>
          <Button onClick={() => transition(() => void command('luaImport').then(value => {
            if (value) { setSelected(value.id); setDraft(value); setOriginal(value); }
          }).catch(e => setError(String(e))))}><Icon name="upload" size={17} />Import</Button>
          {scripts.length > 0 && (
            <Button variant="primary" busy={busy === 'new'} onClick={() => transition(() => void create())}><Icon name="plus" size={17} />New</Button>
          )}
        </div>
        {scripts.length ? (
          <div className="sequence-list">
            {scripts.map((script: any) => (
              <ListRow key={script.id} icon="code" selected={selected === script.id} onClick={() => transition(() => void open(script.id))}>
                {script.name}
              </ListRow>
            ))}
          </div>
        ) : (
          <EmptyState
            title="No scripts yet"
            description="Write Lua or record your controller input, then assign the saved script in Button mapping."
            icon="code"
            action={<Button variant="primary" busy={busy === 'new'} onClick={() => transition(() => void create())}><Icon name="plus" size={16} />Create a script</Button>}
          />
        )}
        {error && !draft && <Notice tone="danger">{error}</Notice>}
        <Disclosure title="Controller API quick reference">
          <KeyValueList items={[
            { label: 'Read button', value: 'input.button("A")', mono: true },
            { label: 'Press output', value: 'output.button("A", true)', mono: true },
            { label: 'Move stick', value: 'output.stick("right", x, y)', mono: true },
            { label: 'Pause', value: 'wait(ms)', mono: true },
            { label: 'Replay capture', value: 'output.replay(rateMs, channel, samples)', mono: true },
          ]} />
          <p className="subtle">Scripts run with a bounded instruction budget. Check Lua before assigning a script.</p>
        </Disclosure>
      </div>
    </Card>

    <Card title={draft ? 'Edit script' : 'Your script editor'} description="Check the Lua, save it, then assign it in Button mapping.">
      {draft ? (
        <div className="stack">
          <Field label="Script name">
            <Input value={draft.name || ''} maxLength={80} onChange={event => setDraft({ ...draft, name: event.target.value })} />
          </Field>
          <Field label="Lua source">
            <Textarea
              className="code-editor"
              spellCheck={false}
              maxLength={state.limits?.maximumSourceLength || 524288}
              value={draft.source || ''}
              onChange={event => setDraft({ ...draft, source: event.target.value })}
              onKeyDown={event => {
                if (event.key === 'Tab') {
                  event.preventDefault();
                  const target = event.currentTarget;
                  const start = target.selectionStart;
                  const end = target.selectionEnd;
                  setDraft({ ...draft, source: draft.source.slice(0, start) + '  ' + draft.source.slice(end) });
                  requestAnimationFrame(() => { target.selectionStart = target.selectionEnd = start + 2; });
                }
              }}
            />
          </Field>
          <div className="code-meta">
            <span>{draft.source?.split('\n').length || 0} lines</span>
            <span>{draft.source?.length || 0} characters</span>
            <span>{dirty ? 'Unsaved changes' : 'All changes saved'}</span>
          </div>
          {error && <Notice tone="danger">{error}</Notice>}
          {message && <Notice tone="success">{message}</Notice>}
          <div className="editor-actions">
            <Button variant="danger" className="icon-button" title="Delete script" aria-label="Delete script" disabled={!original} onClick={() => setDeleting(true)}>
              <Icon name="trash" size={18} />
            </Button>
            <Button disabled={!original || dirty} onClick={() => void command('luaExport', { id: draft.id }).catch(e => setError(String(e)))}>
              <Icon name="download" size={17} />Export
            </Button>
            <Button busy={busy === 'validate'} onClick={async () => {
              setBusy('validate'); setError('');
              try {
                const result = await command('luaValidate', { source: draft.source });
                setMessage(result?.message || (typeof result === 'string' ? result : 'Syntax check passed.'));
              } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
              finally { setBusy(''); }
            }}>
              <Icon name="check" size={17} />Check Lua
            </Button>
            <Button variant="primary" busy={busy === 'save'} disabled={!dirty || status.training} onClick={async () => {
              setBusy('save'); setError('');
              try {
                await command('luaSave', { script: draft });
                setOriginal(structuredClone(draft));
                setMessage('Script saved. It is ready to assign in Button mapping.');
              } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
              finally { setBusy(''); }
            }}>
              <Icon name="save" size={17} />Save script
            </Button>
          </div>
        </div>
      ) : (
        <EmptyState
          icon="code"
          title="Choose a script or start a new one"
          description="Your controller logic will appear here. Opening the editor never starts a script."
        />
      )}
    </Card>

    <ConfirmDialog
      open={deleting}
      onClose={() => setDeleting(false)}
      title="Delete this Lua script?"
      description={`“${draft?.name}” and its control assignments will be removed.`}
      confirmLabel="Delete script"
      onConfirm={async () => { await command('luaDelete', { id: draft.id }); setDraft(null); setOriginal(null); setSelected(''); }}
    />
    <Modal open={recordOpen} title="Record controller input" wide onClose={() => { if (recordingBusy) setDiscardRecording(true); else setRecordOpen(false); }}>
      <RecordPanel state={state} status={status} command={command} onSaved={script => {
        setRecordOpen(false); setSelected(script.id); setDraft(script); setOriginal(script); setMessage('Recording saved as a Lua script.');
      }} />
    </Modal>
    <ConfirmDialog
      open={discardRecording}
      onClose={() => setDiscardRecording(false)}
      title="Discard this recording?"
      description="The unsaved controller input will be discarded."
      confirmLabel="Discard recording"
      onConfirm={async () => {
        if (status.recording?.isRecording) await command('recordStop');
        await command('recordDiscard');
        setDiscardRecording(false);
        setRecordOpen(false);
      }}
    />
    <DiscardDialog open={nextAction !== null} onKeep={() => setNextAction(null)} onDiscard={() => {
      const action = nextAction; setNextAction(null); action?.();
    }} />
  </div>;
}
