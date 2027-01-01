import { useEffect, useMemo, useState } from 'react';
import {
  Badge, Button, Card, ConfirmDialog, DirtyFormFooter, DiscardDialog, Disclosure, EmptyState,
  Field, Icon, Input, ListRow, Modal, Notice, SectionHeader, Select, SelectOption,
  StatusText, Tabs, useUnsavedChanges, type PageProps,
} from '../ui';
import { audioPageName } from '../pageNames';
import { LuaEditor } from './controller/LuaEditor';
import { RecordPanel } from './controller/RecordPanel';
import { buildChainedLua, parseChainedLua, type ChainStep } from './scriptChain';

type ChainDraft = {
  id: string;
  name: string;
  steps: ChainStep[];
  tuning: Record<string, number>;
};

const stepBadge = (kind: ChainStep['kind']): { label: string; tone: 'neutral' | 'success' | 'mint' | 'warning' } => {
  switch (kind) {
    case 'sound': return { label: 'Soundboard', tone: 'mint' };
    case 'pluginLua': return { label: 'Add-on script', tone: 'mint' };
    case 'pluginTrigger': return { label: 'Add-on trigger', tone: 'success' };
    case 'luaSnippet': return { label: 'Saved script', tone: 'neutral' };
    case 'delay': return { label: 'Delay', tone: 'warning' };
  }
};

export function ScriptBuilderPage({ state, status, command, onOpenController, sounds = [], soundProfiles = [] }: PageProps & { sounds?: { id: string; name: string; profileId?: string }[]; soundProfiles?: { id: string; name: string }[]; onOpenController?: () => void }) {
  const profile = state.activeProfile || {};
  const scripts: any[] = profile.luaScripts || [];
  const bindings: any[] = profile.bindings || [];
  const controls: any[] = state.controls || [];
  const pluginActions: any[] = state.pluginActions || [];

  const [tab, setTab] = useState<'chain' | 'lua'>('chain');
  const [selectedId, setSelectedId] = useState('');
  const [codeScriptId, setCodeScriptId] = useState<string | undefined>();
  const [draft, setDraft] = useState<ChainDraft | null>(null);
  const [savedSnapshot, setSavedSnapshot] = useState<string>('');
  const [isExisting, setIsExisting] = useState(false);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const [nonChainNotice, setNonChainNotice] = useState('');
  const [deleting, setDeleting] = useState(false);
  const [recordOpen, setRecordOpen] = useState(false);
  const [discardRecording, setDiscardRecording] = useState(false);
  const [pendingAction, setPendingAction] = useState<(() => void) | null>(null);

  const pluginGroups = useMemo(() => {
    const map = new Map<string, any[]>();
    for (const action of pluginActions) {
      const key = String(action.pluginName || action.pluginId);
      const list = map.get(key) || [];
      list.push(action);
      map.set(key, list);
    }
    return Array.from(map.entries());
  }, [pluginActions]);

  const pluginLuaIds = useMemo(
    () => new Set(pluginActions.filter(item => item.kind === 'luaScript' && item.luaScriptId).map(item => item.luaScriptId as string)),
    [pluginActions],
  );

  const generated = useMemo(
    () => (draft ? buildChainedLua(draft.steps) : null),
    [draft],
  );

  const mergedTuning = useMemo(() => {
    if (!draft || !generated) return {};
    return { ...draft.tuning, ...generated.tuning };
  }, [draft, generated]);

  const draftSignature = useMemo(() => {
    if (!draft || !generated) return '';
    return JSON.stringify({ name: draft.name, source: generated.source, tuning: mergedTuning });
  }, [draft, generated, mergedTuning]);

  const dirty = !!draft && draftSignature !== savedSnapshot;
  useUnsavedChanges(dirty);

  useEffect(() => {
    setSelectedId('');
    setDraft(null);
    setSavedSnapshot('');
    setIsExisting(false);
    setNonChainNotice('');
    setMessage('');
    setError('');
  }, [profile.id]);

  const guard = (action: () => void) => {
    if (dirty) setPendingAction(() => action);
    else action();
  };

  const controlLabel = (id: string) => controls.find(item => item.id === id)?.label || id;
  const boundLabelsFor = (scriptId: string) =>
    bindings
      .filter(item => item.enabled !== false && item.script === 'lua' && item.luaScriptId === scriptId)
      .map(item => controlLabel(item.control));

  const createNew = () => {
    const next: ChainDraft = {
      id: '',
      name: 'New chained macro',
      steps: [],
      tuning: {},
    };
    setSelectedId('');
    setDraft(next);
    setIsExisting(false);
    setSavedSnapshot('');
    setNonChainNotice('');
    setError('');
    setMessage('Add steps from your installed add-ons, saved scripts, or delays below.');
  };

  const openScript = async (id: string) => {
    setBusy('open');
    setError('');
    setMessage('');
    setNonChainNotice('');
    try {
      const full = await command('luaGet', { id });
      const parsed = parseChainedLua(full?.source, pluginActions, scripts);
      if (!parsed) {
        setSelectedId(id);
        setDraft(null);
        setIsExisting(false);
        setSavedSnapshot('');
        setNonChainNotice(`“${full?.name || 'This script'}” is a custom or recorded Lua script. Open it in the Lua Editor tab to edit its source directly.`);
        setCodeScriptId(id);
        return;
      }
      const next: ChainDraft = {
        id: full.id,
        name: full.name,
        steps: parsed,
        tuning: full.tuning && typeof full.tuning === 'object' ? { ...full.tuning } : {},
      };
      const rebuilt = buildChainedLua(parsed);
      const nextTuning = { ...next.tuning, ...rebuilt.tuning };
      setSelectedId(full.id);
      setDraft(next);
      setIsExisting(true);
      setSavedSnapshot(JSON.stringify({ name: next.name, source: rebuilt.source, tuning: nextTuning }));
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy('');
    }
  };

  const addPluginAction = (action: any) => {
    if (!draft) return;
    if (action.kind === 'visionTrigger') {
      setDraft({
        ...draft,
        steps: [
          ...draft.steps,
          {
            kind: 'pluginTrigger',
            pluginId: action.pluginId,
            pluginName: action.pluginName || action.pluginId,
            actionId: action.id,
            label: action.label,
            holdMode: 'whileHeld',
            minHoldMs: 80,
            waitAfterMs: 0,
          },
        ],
      });
    } else {
      setDraft({
        ...draft,
        steps: [
          ...draft.steps,
          {
            kind: 'pluginLua',
            pluginId: action.pluginId,
            pluginName: action.pluginName || action.pluginId,
            actionId: action.id,
            label: action.label,
            source: action.source || '',
            tuning: action.tuning && typeof action.tuning === 'object' ? { ...action.tuning } : undefined,
            waitAfterMs: 0,
          },
        ],
      });
    }
    setMessage('');
  };

  const addSavedScript = async (scriptId: string) => {
    if (!draft) return;
    setBusy('snippet');
    setError('');
    try {
      const full = await command('luaGet', { id: scriptId });
      if (!full?.source) throw new Error('That script has no Lua source.');
      setDraft({
        ...draft,
        steps: [
          ...draft.steps,
          {
            kind: 'luaSnippet',
            scriptId: full.id,
            label: full.name,
            source: full.source,
            tuning: full.tuning && typeof full.tuning === 'object' ? { ...full.tuning } : undefined,
            waitAfterMs: 0,
          },
        ],
      });
      setMessage('');
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy('');
    }
  };

  const addDelay = () => {
    if (!draft) return;
    setDraft({
      ...draft,
      steps: [...draft.steps, { kind: 'delay', durationMs: 50 }],
    });
    setMessage('');
  };

  const updateStep = (index: number, patch: Partial<ChainStep>) => {
    if (!draft) return;
    const next = draft.steps.map((step, at) => (at === index ? ({ ...step, ...patch } as ChainStep) : step));
    setDraft({ ...draft, steps: next });
    setMessage('');
  };

  const moveStep = (from: number, to: number) => {
    if (!draft || to < 0 || to >= draft.steps.length || from === to) return;
    const next = [...draft.steps];
    const [moved] = next.splice(from, 1);
    next.splice(to, 0, moved);
    setDraft({ ...draft, steps: next });
    setMessage('');
  };

  const removeStep = (index: number) => {
    if (!draft) return;
    setDraft({ ...draft, steps: draft.steps.filter((_, at) => at !== index) });
    setMessage('');
  };

  const saveDraft = async () => {
    if (!draft || !generated) return;
    const cleanName = draft.name.trim();
    if (!cleanName) {
      setError('Give your macro a name before saving.');
      return;
    }
    if (draft.steps.length === 0) {
      setError('Add at least one step before saving.');
      return;
    }
    setBusy('save');
    setError('');
    setMessage('');
    try {
      await command('luaValidate', { source: generated.source });
      const payload = {
        id: draft.id || undefined,
        name: cleanName,
        source: generated.source,
        tuning: mergedTuning,
      };
      const result = await command('luaSave', { script: payload });
      const savedId = result?.id || result?.script?.id || draft.id;
      const savedTuning = result?.script?.tuning || mergedTuning;
      const nextDraft: ChainDraft = { ...draft, id: savedId || '', name: cleanName, tuning: savedTuning };
      setDraft(nextDraft);
      setSelectedId(savedId || '');
      setIsExisting(true);
      setSavedSnapshot(JSON.stringify({ name: cleanName, source: generated.source, tuning: savedTuning }));
      setMessage(`Saved “${cleanName}” to profile “${profile.name || 'active profile'}”. Assign it on the Controls page.`);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy('');
    }
  };

  const deleteDraft = async () => {
    if (!draft?.id) return;
    await command('luaDelete', { id: draft.id });
    setDeleting(false);
    setDraft(null);
    setSelectedId('');
    setIsExisting(false);
    setSavedSnapshot('');
    setMessage('Macro deleted.');
  };

  const recordingBusy = status.recording?.isRecording || !!status.recording?.pending;
  const soundGroups = [{ id: '', name: 'No profile' }, ...soundProfiles].map(({ id, name }) => ({
    id, name, clips: sounds.filter(sound => (sound.profileId || '') === id),
  })).filter(group => group.clips.length > 0);
  const savedScripts = scripts.filter(item => !pluginLuaIds.has(item.id));
  const reusableScripts = savedScripts.filter(item => item.id !== draft?.id);

  return <div className="page-stack script-builder-page">
    <SectionHeader
      title="Script Builder"
      actions={
        <div className="row">
          <Button onClick={() => guard(() => setRecordOpen(true))}><Icon name="radio" size={16} />Record input</Button>
          <Button variant="primary" onClick={() => guard(() => { setTab('chain'); createNew(); })}><Icon name="plus" size={16} />New macro</Button>
          {onOpenController && (
            <Button variant="ghost" onClick={() => guard(onOpenController)}><Icon name="gamepad" size={16} />Button mapping</Button>
          )}
        </div>
      }
    />

    <Tabs
      value={tab}
      onChange={next => { if (next !== tab) guard(() => setTab(next as 'chain' | 'lua')); }}
      ariaLabel="Script Builder views"
      items={[
        { id: 'chain', label: 'Chain Builder' },
        { id: 'lua', label: 'Lua Editor', count: savedScripts.length },
      ]}
    />

    {tab === 'lua' ? (
      <LuaEditor state={{ ...state, activeProfile: { ...profile, luaScripts: savedScripts } }} status={status} command={command} initialId={codeScriptId} />
    ) : (
      <div className="script-builder-layout">
        <Card title="Saved scripts & macros" description={`Profile · ${profile.name || 'No active profile'}`}>
          <div className="stack">
            {savedScripts.length === 0 ? (
              <EmptyState
                icon="code"
                title="No scripts yet"
                description="Create a chained macro from your add-ons, or record controller input to turn it into a Lua script."
                action={<Button variant="primary" onClick={createNew}><Icon name="plus" size={16} />New macro</Button>}
              />
            ) : (
              <div className="sequence-list">
                {savedScripts.map(script => {
                  const boundTo = boundLabelsFor(script.id);
                  const refs = Array.isArray(script.referencedPluginActions) && script.referencedPluginActions.length > 0;
                  return (
                    <ListRow
                      key={script.id}
                      icon="code"
                      selected={selectedId === script.id}
                      onClick={() => guard(() => void openScript(script.id))}
                    >
                      <span className="script-builder-list-meta">
                        <strong>{script.name}</strong>
                        <small>
                          {boundTo.length > 0 ? boundTo.join(', ') : 'Unassigned'}
                          {refs ? ' · Triggers add-on' : ''}
                        </small>
                      </span>
                    </ListRow>
                  );
                })}
              </div>
            )}
            {nonChainNotice && (
              <Notice tone="info">
                <p>{nonChainNotice}</p>
                <div className="row">
                  <Button onClick={() => setTab('lua')}><Icon name="code" size={16} />Open in Lua Editor</Button>
                </div>
              </Notice>
            )}
          </div>
        </Card>

        <Card
          title={draft ? (isExisting ? 'Edit chained macro' : 'New chained macro') : 'Chain Builder'}
          description="Combine sounds, add-on actions, saved scripts and delays. Assign the saved macro to a button or paddle under Controls → Button mapping."
          actions={draft && isExisting ? (
            <Button variant="danger" disabled={busy === 'save' || !!status.training} onClick={() => setDeleting(true)}>
              <Icon name="trash" size={16} />Delete
            </Button>
          ) : undefined}
        >
          {!draft ? (
            <EmptyState
              icon="code"
              title="Build a single chained Lua script"
              description="Chain steps like a quick-stop script followed by an assisted shot trigger, or hit Record input to capture controller input directly into Lua."
              action={
                <div className="row">
                  <Button variant="primary" onClick={createNew}><Icon name="plus" size={16} />New macro</Button>
                  <Button onClick={() => setRecordOpen(true)}><Icon name="radio" size={16} />Record input</Button>
                </div>
              }
            />
          ) : (
            <div className="stack">
              <Field label="Macro name">
                <Input value={draft.name} maxLength={80} disabled={busy === 'save'} onChange={event => { setDraft({ ...draft, name: event.target.value }); setMessage(''); }} />
              </Field>

              <div className="script-builder-palette">
                <p className="script-builder-section-title">Installed add-ons</p>
                {pluginGroups.length === 0 ? (
                  <p className="subtle">No add-on actions are currently exposed.</p>
                ) : (
                  pluginGroups.map(([pluginName, actions]) => (
                    <div key={pluginName} className="script-builder-palette-group">
                      <span className="script-builder-palette-label">{pluginName}</span>
                      <div className="script-builder-palette-actions">
                        {actions.map((action: any) => (
                          <Button
                            key={action.pluginId + ':' + action.id}
                            variant="secondary"
                            aria-label={`Add ${action.label}`}
                            onClick={() => addPluginAction(action)}
                          >
                            <Icon name="plus" size={15} />{action.label}
                          </Button>
                        ))}
                      </div>
                    </div>
                  ))
                )}

                <p className="script-builder-section-title">Soundboard</p>
                <p className="subtle">{sounds.length
                  ? `Clips play in order through the output selected in ${audioPageName} → Soundboard. No shortcut is required.`
                  : `Save a clip in ${audioPageName} → Soundboard to use it here.`}</p>
                {soundGroups.map(group => (
                  <div key={group.id} className="script-builder-palette-group" role="group" aria-label={group.name}>
                    {(group.id || soundGroups.length > 1) && <span className="script-builder-palette-label">{group.name}</span>}
                    <div className="script-builder-palette-actions">
                      {group.clips.map(sound => (
                        <Button key={sound.id} variant="secondary" aria-label={`Add sound ${sound.name}`}
                          onClick={() => {
                            setDraft({ ...draft, steps: [...draft.steps, { kind: 'sound', soundId: sound.id, label: sound.name, waitAfterMs: 0 }] });
                            setMessage('');
                          }}>
                          <Icon name="plus" size={15} />{sound.name}
                        </Button>
                      ))}
                    </div>
                  </div>
                ))}

                {reusableScripts.length > 0 && (
                  <div className="script-builder-palette-group">
                    <span className="script-builder-palette-label">Saved &amp; recorded scripts</span>
                    <div className="script-builder-palette-actions">
                      {reusableScripts.map(script => (
                        <Button
                          key={script.id}
                          variant="secondary"
                          disabled={busy === 'snippet'}
                          aria-label={`Add ${script.name}`}
                          onClick={() => void addSavedScript(script.id)}
                        >
                          <Icon name="plus" size={15} />{script.name}
                        </Button>
                      ))}
                    </div>
                  </div>
                )}

                <div className="script-builder-palette-group">
                  <span className="script-builder-palette-label">Timing</span>
                  <div className="script-builder-palette-actions">
                    <Button variant="secondary" onClick={addDelay}><Icon name="plus" size={15} />Wait 50 ms</Button>
                  </div>
                </div>
              </div>

              {draft.steps.length === 0 ? (
                <StatusText>No steps added yet. Choose an action above to start your macro chain.</StatusText>
              ) : (
                <ol className="script-builder-steps" aria-label="Macro chain steps">
                  {draft.steps.map((step, index) => {
                    const badge = stepBadge(step.kind);
                    const label = step.kind === 'delay' ? `Wait ${step.durationMs} ms`
                      : step.kind === 'sound' ? sounds.find(sound => sound.id === step.soundId)?.name ?? `${step.label} (unavailable)`
                      : step.label;
                    return (
                      <li key={index} className="script-builder-step">
                        <div className="script-builder-step-head">
                          <div className="script-builder-step-title">
                            <span className="script-builder-step-num" aria-hidden="true">{index + 1}</span>
                            <strong>{label}</strong>
                            <Badge tone={badge.tone}>{badge.label}</Badge>
                          </div>
                          <div className="script-builder-step-actions">
                            <Button variant="secondary" disabled={index === 0} aria-label={`Move step ${index + 1} up`} onClick={() => moveStep(index, index - 1)}>Up</Button>
                            <Button variant="secondary" disabled={index === draft.steps.length - 1} aria-label={`Move step ${index + 1} down`} onClick={() => moveStep(index, index + 1)}>Down</Button>
                            <Button variant="ghost" aria-label={`Remove step ${index + 1}`} onClick={() => removeStep(index)}>
                              <Icon name="x" size={16} />Remove
                            </Button>
                          </div>
                        </div>

                        <div className="script-builder-step-controls">
                          {step.kind === 'delay' && (
                            <Field label={`Step ${index + 1} delay (ms)`}>
                              <Input
                                type="number"
                                min={1}
                                max={10000}
                                step={5}
                                value={step.durationMs}
                                onChange={event => updateStep(index, { durationMs: Number(event.target.value) || 0 })}
                              />
                            </Field>
                          )}
                          {step.kind === 'pluginTrigger' && (
                            <>
                              <Field label={`Step ${index + 1} hold mode`}>
                                <Select
                                  value={step.holdMode}
                                  onValueChange={value => updateStep(index, { holdMode: value === 'pulse' ? 'pulse' : 'whileHeld' })}
                                >
                                  <SelectOption value="whileHeld">Hold while button is pressed</SelectOption>
                                  <SelectOption value="pulse">Fixed pulse duration</SelectOption>
                                </Select>
                              </Field>
                              <Field label={`Step ${index + 1} min hold (ms)`}>
                                <Input
                                  type="number"
                                  min={10}
                                  max={4000}
                                  step={10}
                                  value={step.minHoldMs}
                                  onChange={event => updateStep(index, { minHoldMs: Number(event.target.value) || 0 })}
                                />
                              </Field>
                              <Field label={`Step ${index + 1} wait after (ms)`}>
                                <Input
                                  type="number"
                                  min={0}
                                  max={5000}
                                  step={5}
                                  value={step.waitAfterMs}
                                  onChange={event => updateStep(index, { waitAfterMs: Number(event.target.value) || 0 })}
                                />
                              </Field>
                            </>
                          )}
                          {(step.kind === 'sound' || step.kind === 'pluginLua' || step.kind === 'luaSnippet') && (
                            <Field label={`Step ${index + 1} wait after (ms)`}>
                              <Input
                                type="number"
                                min={0}
                                max={5000}
                                step={5}
                                value={step.waitAfterMs}
                                onChange={event => updateStep(index, { waitAfterMs: Number(event.target.value) || 0 })}
                              />
                            </Field>
                          )}
                        </div>
                      </li>
                    );
                  })}
                </ol>
              )}

              {generated && (
                <Disclosure title="Generated Lua script" meta={`${generated.source.split('\n').length} lines`}>
                  <div className="stack">
                    <pre className="script-builder-code"><code>{generated.source}</code></pre>
                    {isExisting && draft.id && (
                      <div className="row">
                        <Button onClick={() => guard(() => { setCodeScriptId(draft.id); setTab('lua'); })}>
                          <Icon name="code" size={16} />Open in Lua Editor
                        </Button>
                      </div>
                    )}
                  </div>
                </Disclosure>
              )}

              <DirtyFormFooter
                dirty={dirty}
                busy={busy === 'save'}
                disabled={!!status.training || draft.steps.length === 0 || !draft.name.trim()}
                saveLabel="Save macro"
                discardLabel="Discard edits"
                error={error}
                message={message}
                onDiscard={() => {
                  if (isExisting && draft.id) void openScript(draft.id);
                  else createNew();
                }}
                onSave={() => void saveDraft()}
              />
            </div>
          )}
        </Card>
      </div>
    )}

    <Modal open={recordOpen} title="Record controller input" wide onClose={() => { if (recordingBusy) setDiscardRecording(true); else setRecordOpen(false); }}>
      <RecordPanel state={state} status={status} command={command} onSaved={script => {
        setRecordOpen(false);
        setCodeScriptId(script.id);
        setTab('lua');
        setMessage(`Recorded “${script.name}” as a Lua script.`);
      }} />
    </Modal>

    <ConfirmDialog
      open={deleting}
      onClose={() => setDeleting(false)}
      title="Delete this macro?"
      description={`“${draft?.name}” and its Controller button assignments will be removed.`}
      confirmLabel="Delete macro"
      onConfirm={() => void deleteDraft()}
    />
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
    <DiscardDialog open={pendingAction !== null} onKeep={() => setPendingAction(null)} onDiscard={() => {
      const next = pendingAction;
      setPendingAction(null);
      next?.();
    }} />
  </div>;
}
