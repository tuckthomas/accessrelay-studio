import { useCallback, useEffect, useState } from 'react';
import { VoiceCommands } from '../VoiceCommands';
import { VoiceEffectsPanel } from '../VoiceEffectsPanel';
import { useLiveVoiceSettings } from '../useLiveVoiceSettings';
import { audioPageName } from '../pageNames';
import {
  Button, Card, ConfirmDialog, DiscardDialog, Field, Icon, Input, Meter, Modal, Notice,
  SectionHeader, Select, SelectOption, SelectableCard, StatusText, Tabs, Toggle,
  hasUnsavedChanges, useUnsavedChanges, type PageProps,
} from '../ui';
import { VoiceLibraryTab } from './voice/VoiceLibraryTab';
import { SpeechTab, emptySpeech } from './voice/SpeechTab';
import { SoundboardTab } from './voice/SoundboardTab';
import { CaptionsTab } from './voice/CaptionsTab';
import { VoiceWordsModal } from './voice/VoiceWordsModal';
import { VoiceClipModal } from './voice/VoiceClipModal';
import { clipAdvice } from './voice/clipLength';
import { TrainingNotice, VoiceTrainModal } from './voice/VoiceTrainModal';
import { VoiceRecordingsModal } from './voice/VoiceRecordingsModal';

const presetLabels: Record<string, string> = { clean: 'Natural', warm: 'Warm', bright: 'Bright', deep: 'Deep', radio: 'Radio' };
const level = (peak: number = 0) => peak > 0 ? Math.min(100, Math.max(0, (20 * Math.log10(peak) + 60) / 60 * 100)) : 0;
const clock = (ms: number = 0) => `${Math.floor(ms / 60_000)}:${String(Math.floor(ms / 1000) % 60).padStart(2, '0')}`;

export function VoicePage({ initialTab = 'live', state = {}, status: liveStatus, command, captionsCommand, openModels, openSpeechModels, openTranscriptionModels }: PageProps & { initialTab?: 'live' | 'soundboard'; captionsCommand?: (method: string, args?: any) => Promise<any>; openModels?: () => void; openSpeechModels?: () => void; openTranscriptionModels?: () => void }) {
  const status = liveStatus || state.status || {};
  const [tab, setTab] = useState<string>(initialTab);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState('');
  const [route, setRoute] = useState({ microphoneId: state.microphoneId || '', outputId: state.outputId || '', destination: state.destination || 'xbox' });
  const live = useLiveVoiceSettings(state.settings, command, setError);
  const { settings } = live;
  const [editorOpen, setEditorOpen] = useState(false);
  const [editorName, setEditorName] = useState('');
  const [isolate, setIsolate] = useState(false);
  const isolateDialogue = !!state.musicRemovalAvailable && !state.clip?.fromSpeaker && isolate;
  const [recordingsOpen, setRecordingsOpen] = useState(false);
  const [trainId, setTrainId] = useState('');
  const [wordsId, setWordsId] = useState('');
  const [effectsOpen, setEffectsOpen] = useState(false);
  const [effectsName, setEffectsName] = useState('');
  const [replaceEffects, setReplaceEffects] = useState(false);
  const [effectsBaseline, setEffectsBaseline] = useState({ name: '', replace: false });
  const [nameAction, setNameAction] = useState<{ action: string; id: string; name: string; originalName: string } | null>(null);
  const [clipBaseline, setClipBaseline] = useState<{ id: string; startMs: number; endMs: number; name: string } | null>(null);
  const [nextAction, setNextAction] = useState<(() => void) | null>(null);
  const [deleteProfile, setDeleteProfile] = useState<any>(null);
  const [trim, setTrim] = useState({ startMs: 0, endMs: 0 });
  const [playhead, setPlayhead] = useState(0);
  const [speech, setSpeech] = useState(emptySpeech);

  const profiles: any[] = state.profiles || [];
  const models: any[] = state.models || [];
  const selected = profiles.find(profile => profile.id === state.selectedProfileId);
  const model = models.find(item => item.id === state.selectedModelId);
  const training = status.training;
  const neural = model?.usesReference === true;
  const clip = state.clip;
  const isRunning = status.isRunning === true;
  const isRecording = isRunning && status.isRecording === true;
  const blocked = !!busy || status.busy === true;
  const routeLocked = blocked || isRunning;
  const clipDuration = Math.max(0, Number(clip?.durationMs) || 0);
  const selectionMs = trim.endMs - trim.startMs;
  const clipCanSave = selectionMs >= 1000 && selectionMs <= 30_000 && !!editorName.trim();
  const microphones: any[] = state.devices?.microphones || [];
  const outputs: any[] = state.devices?.outputs || [];
  const clipDirty = !!clip && !!clipBaseline && clipBaseline.id === clip.id && (trim.startMs !== clipBaseline.startMs || trim.endMs !== clipBaseline.endMs || editorName !== clipBaseline.name);
  const effectsNameDirty = effectsOpen && (effectsName !== effectsBaseline.name || replaceEffects !== effectsBaseline.replace);
  const profileNameDirty = !!nameAction && nameAction.name !== nameAction.originalName;
  useUnsavedChanges(clipDirty || effectsNameDirty || profileNameDirty);

  useEffect(() => {
    setRoute({ microphoneId: state.microphoneId || '', outputId: state.outputId || '', destination: state.destination || 'xbox' });
  }, [state.microphoneId, state.outputId, state.destination]);

  useEffect(() => {
    if (!clip) { setClipBaseline(null); setEditorName(''); setTrim({ startMs: 0, endMs: 0 }); return; }
    setTrim({ startMs: clip.startMs || 0, endMs: clip.endMs || 0 });
    setPlayhead(clip.startMs || 0);
    const name = clip.name || 'My reference voice';
    setEditorName(name);
    setClipBaseline({ id: clip.id, startMs: clip.startMs || 0, endMs: clip.endMs || 0, name });
  }, [clip?.id]);

  type DraftScope = 'effects' | 'clip' | 'effectsName' | 'profileName';
  function transition(action: () => void, scopes: DraftScope[]) {
    const dirty = { effects: false, clip: clipDirty, effectsName: effectsNameDirty, profileName: profileNameDirty };
    if (!scopes.some(scope => dirty[scope])) { action(); return; }
    setNextAction(() => () => {
      if (scopes.includes('clip') && clipBaseline) {
        setTrim({ startMs: clipBaseline.startMs, endMs: clipBaseline.endMs });
        setEditorName(clipBaseline.name);
        setPlayhead(clipBaseline.startMs);
      }
      if (scopes.includes('effectsName')) { setEffectsName(effectsBaseline.name); setReplaceEffects(effectsBaseline.replace); }
      if (scopes.includes('profileName')) setNameAction(value => value ? { ...value, name: value.originalName } : value);
      action();
    });
  }

  const changeTab = (next: string) => {
    if (next !== tab) {
      if (tab === 'commands' && hasUnsavedChanges()) setNextAction(() => () => setTab(next));
      else transition(() => setTab(next), ['effects', 'clip']);
    }
  };
  const closeEditor = () => { if (!blocked) transition(() => { setEditorOpen(false); void run('clipClear'); }, ['clip']); };
  const closeEffects = () => { if (!blocked) transition(() => setEffectsOpen(false), ['effectsName']); };
  const closeName = () => { if (!blocked) transition(() => setNameAction(null), ['profileName']); };
  const closeDelete = useCallback(() => setDeleteProfile(null), []);

  async function execute(key: string, action: () => Promise<any>) {
    setBusy(key); setError('');
    try { await live.flush(); return await action(); }
    catch (e) { setError(e instanceof Error ? e.message : String(e)); return undefined; }
    finally { setBusy(''); }
  }
  const run = (action: string, args?: any, files?: File[]) => execute(action, () => files ? command(action, args, files) : command(action, args));
  const saveTrim = () => command('clipTrim', trim);
  const importReference = () => { setError(''); setIsolate(false); setEditorOpen(true); };
  function openEffects(update = false) {
    const name = update && selected?.kind === 'effects' ? selected.name : (presetLabels[settings.preset] || 'My') + ' voice';
    const replace = update && selected?.kind === 'effects';
    setEffectsName(name); setReplaceEffects(replace); setEffectsBaseline({ name, replace }); setEffectsOpen(true);
  }

  const getTranscriptionModels = openTranscriptionModels && (() => transition(openTranscriptionModels, ['effects', 'clip']));
  const showPageNotices = !editorOpen && !recordingsOpen && !trainId && !wordsId;

  return <div className="page-stack voice-page">
    <SectionHeader
      title={audioPageName}
      actions={<Button onClick={() => void run('refreshDevices')} disabled={blocked}><Icon name="refresh" size={17} />Refresh devices</Button>}
    />
    <Tabs
      ariaLabel={audioPageName}
      value={tab}
      onChange={changeTab}
      items={[
        { id: 'live', label: 'Live Voice' },
        { id: 'speech', label: 'Text to Speech' },
        { id: 'soundboard', label: 'Soundboard' },
        { id: 'library', label: 'Your Voices', count: profiles.length },
        { id: 'commands', label: 'Voice Commands' },
        { id: 'captions', label: 'Live Captions' },
      ]}
    />
    {showPageNotices && error && <Notice tone="danger">{error}</Notice>}
    {showPageNotices && status.busy && (
      <Notice title={status.message}>
        {status.operation === 'start' && neural ? 'Large reference models can take a moment to load.' : 'You can cancel this operation at any time.'}
        <Button variant="ghost" onClick={() => { void command('cancel').catch(e => setError(String(e))); }}>Cancel</Button>
      </Notice>
    )}

    {tab !== 'commands' && <TrainingNotice job={training} onCancel={() => void run('trainCancel')} onDismiss={() => void run('trainDismiss')} />}

    {tab === 'captions' && captionsCommand && <CaptionsTab command={captionsCommand} openModels={openTranscriptionModels} openSpeakers={openModels} />}
    {tab === 'commands' && <VoiceCommands state={state} status={status} command={command} />}
    {tab === 'soundboard' && <SoundboardTab sources={state.audioSources} busy={busy} board={state.soundboard} status={status.soundboard}
      run={run} command={command} blocked={blocked} />}

    {tab === 'live' && <>
      <div className="voice-workbench">
        <Card className="voice-route-card" title="Input & voice" description="Choose your microphone and saved voice.">
          <Field label="Microphone">
            <Select value={route.microphoneId} disabled={routeLocked} onValueChange={selectionValue => setRoute({ ...route, microphoneId: selectionValue })}>
              {!microphones.length && <SelectOption value="">No microphone found</SelectOption>}
              {microphones.map(device => <SelectOption key={device.id} value={device.id}>{device.name}{device.isDefault ? ' · Default' : ''}</SelectOption>)}
            </Select>
          </Field>
          <Field label="Saved voice">
            <Select value={state.selectedProfileId || ''} disabled={blocked || isRecording} onValueChange={id => {
              transition(() => { void run(id ? 'profileSelect' : 'profileClear', id ? { id } : {}); }, ['effects']);
            }}>
              <SelectOption value="">Custom built-in effects</SelectOption>
              {profiles.map(profile => <SelectOption key={profile.id} value={profile.id}>{profile.name}{profile.trained ? ' · Trained' : profile.kind === 'reference' ? ' · Reference' : ''}</SelectOption>)}
            </Select>
          </Field>
          {neural && (
            <Field label="Reference model" hint={[model.description, selected?.kind === 'reference' && clipAdvice(model.clip, selected.durationMs)].filter(Boolean).join(' ')}>
              <Select value={state.selectedModelId || ''} disabled={blocked || isRecording || (isRunning && route.destination !== 'headphones')}
                onValueChange={id => { transition(() => { void run('modelSelect', { id }); }, ['effects']); }}>
                {models.filter(item => item.usesReference && (!item.trained || selected?.trained)).map(item => <SelectOption key={item.id} value={item.id}>{item.name}</SelectOption>)}
              </Select>
            </Field>
          )}
          <div className="row">
            <Button onClick={() => changeTab('library')}><Icon name="audio" size={17} />Browse your voices</Button>
            {openModels && <Button onClick={() => transition(openModels, ['effects', 'clip'])}><Icon name="store" size={17} />Get voice models</Button>}
          </div>
        </Card>

        <Card
          className="voice-output-card"
          title={selected?.name || 'Your natural voice, refined'}
          description={neural ? 'A local reference model shapes your speech using the voice you saved.' : 'Use a little warmth, clarity, or character.'}
        >
          <div className="voice-meter-pair">
            <Meter label="Microphone input" value={level(status.inputPeak)} />
            <Meter label="Processed output" value={level(status.outputPeak)} />
          </div>
          <div className="stack-sm">
            <h3>Output destination</h3>
            <div className="voice-destinations" role="radiogroup" aria-label="Voice destination">
              <SelectableCard role="radio" selected={route.destination === 'xbox'} className="voice-destination" disabled={routeLocked}
                onClick={() => setRoute({ ...route, destination: 'xbox' })}>
                <Icon name="gamepad" />
                <span><strong>Xbox player</strong><small>Talk in games and parties on your Xbox</small></span>
                {route.destination === 'xbox' && <Icon name="check" size={17} />}
              </SelectableCard>
              <SelectableCard role="radio" selected={route.destination === 'headphones'} className="voice-destination" disabled={routeLocked}
                onClick={() => setRoute({ ...route, destination: 'headphones' })}>
                <Icon name="headphones" />
                <span><strong>Headphones or speakers</strong><small>Hear it live or record a test</small></span>
                {route.destination === 'headphones' && <Icon name="check" size={17} />}
              </SelectableCard>
              <SelectableCard role="radio" selected={route.destination === 'virtual'} className="voice-destination" disabled={routeLocked}
                onClick={() => setRoute({ ...route, destination: 'virtual' })}>
                <Icon name="mic" />
                <span><strong>Virtual microphone</strong><small>Use in other apps</small></span>
                {route.destination === 'virtual' && <Icon name="check" size={17} />}
              </SelectableCard>
            </div>
          </div>
          {route.destination === 'headphones' ? (
            <Field label="Playback device">
              <Select value={route.outputId} disabled={routeLocked} onValueChange={selectionValue => setRoute({ ...route, outputId: selectionValue })}>
                {!outputs.length && <SelectOption value="">No playback device found</SelectOption>}
                {outputs.map(device => <SelectOption key={device.id} value={device.id}>{device.name}{device.isDefault ? ' · Default' : ''}</SelectOption>)}
              </Select>
            </Field>
          ) : route.destination === 'xbox' ? (
            <p className="field-hint">{status.xboxPlayerConnected
              ? 'Sends your processed voice through Studio’s Xbox player. No virtual microphone is needed.'
              : 'Connect Studio’s Xbox player in Capture. You can start voice before or after.'}</p>
          ) : (
            <p className="field-hint">After starting, select <strong>AccessRelay Virtual Microphone</strong> in Discord, the Xbox app, or another Windows app. Studio’s own Xbox player does not use it, so choose <strong>Xbox player</strong> for that.</p>
          )}
          {route.destination === 'virtual' && state.virtualMicIssue && (
            <Notice tone="warning">{state.virtualMicIssue} Check Settings for virtual-device setup.</Notice>
          )}
          <div className="voice-start-row">
            {status.isStarting ? (
              <Button variant="secondary" onClick={() => void command('stop').catch(e => setError(String(e)))}>
                <Icon name="stop" size={18} />Cancel start
              </Button>
            ) : isRunning && !isRecording ? (
              <Button active={true} aria-pressed={undefined} onClick={() => void command('stop').catch(e => setError(String(e)))}>
                <Icon name="stop" size={18} />Stop voice
              </Button>
            ) : (
              <Button active={false} aria-pressed={undefined} busy={busy === 'start'}
                disabled={blocked || isRecording || !route.microphoneId || (route.destination === 'headphones' && !route.outputId)}
                onClick={() => void execute('start', async () => { await command('routeSave', route); await command('start'); })}>
                <Icon name={route.destination === 'headphones' ? 'play' : 'mic'} size={18} />
                {route.destination === 'headphones' ? 'Try this voice' : route.destination === 'xbox' ? 'Send voice to Xbox' : 'Start virtual microphone'}
              </Button>
            )}
            {route.destination === 'headphones' && (
              <Button active={isRecording} aria-pressed={undefined} busy={busy === 'recordStart' || busy === 'recordStop'}
                disabled={blocked || (!isRecording && (isRunning || !route.microphoneId || !route.outputId))}
                onClick={() => void (isRecording ? run('recordStop')
                  : execute('recordStart', async () => { await command('routeSave', route); await command('recordStart'); }))}>
                <Icon name={isRecording ? 'stop' : 'circle'} size={18} />{isRecording ? 'Stop recording' : 'Record'}
              </Button>
            )}
            {route.destination === 'headphones' && status.hasRecording && !isRunning && (
              <Button disabled={blocked || !route.outputId}
                onClick={() => void (status.recordingPlaying ? run('recordPause')
                  : execute('recordPlay', async () => { await command('routeSave', route); await command('recordPlay'); }))}>
                <Icon name={status.recordingPlaying ? 'pause' : 'play'} size={18} />{status.recordingPlaying ? 'Stop playback' : 'Play recording'}
              </Button>
            )}
            <Button variant={settings.muted ? 'danger' : 'secondary'} aria-pressed={!!settings.muted} disabled={blocked}
              onClick={() => live.update({ muted: !settings.muted })}>
              <Icon name="volume" size={18} />{settings.muted ? 'Unmute' : 'Mute'}
            </Button>
          </div>
          {route.destination === 'headphones' && (
            <p className="field-hint">{isRecording ? `Recorded ${clock(status.recordedMs)}.`
              : 'Using speakers? Record stays silent while you talk, then plays your processed voice when you stop.'}</p>
          )}
          {(!error || status.message !== error) && (
            <StatusText className="voice-session-message">{status.message || 'Voice processing is off.'}</StatusText>
          )}
        </Card>
      </div>

      <Card title="Voice effects" actions={
        <Button onClick={() => neural ? void run('profileSaveProcessing') : openEffects(selected?.kind === 'effects')} disabled={blocked || (neural && !selected)}>
          <Icon name="save" size={17} />Save voice settings
        </Button>
      }>
        <VoiceEffectsPanel settings={settings} disabled={blocked} recordingPlaying={status.recordingPlaying} update={live.update} />
      </Card>
    </>}

    {tab === 'speech' && <SpeechTab
      speech={state.speech}
      boardProfiles={state.soundboard?.profiles}
      status={status.speech}
      profiles={profiles}
      outputName={outputs.find(device => device.id === state.outputId)?.name}
      xboxConnected={status.xboxPlayerConnected === true}
      draft={speech}
      setDraft={setSpeech}
      blocked={blocked}
      run={run}
      openModels={openSpeechModels && (() => transition(openSpeechModels, ['effects', 'clip']))}
      openTranscriptionModels={getTranscriptionModels}
      openLibrary={() => changeTab('library')}
    />}

    {tab === 'library' && (
      <VoiceLibraryTab
        profiles={profiles}
        models={models}
        selectedProfileId={state.selectedProfileId}
        blocked={blocked}
        routeLocked={routeLocked}
        onCreateReference={importReference}
        onBuildFromRecordings={() => { setError(''); setRecordingsOpen(true); }}
        onSaveEffects={() => openEffects(false)}
        onUseVoice={profile => transition(() => { void execute('profileSelect', async () => { await command('profileSelect', { id: profile.id }); setTab('live'); }); }, ['effects'])}
        onRename={profile => setNameAction({ action: 'profileRename', id: profile.id, name: profile.name, originalName: profile.name })}
        onDuplicate={profile => setNameAction({ action: 'profileDuplicate', id: profile.id, name: profile.name + ' copy', originalName: profile.name + ' copy' })}
        onAdjustEffects={profile => transition(() => { void execute('profileSelect', async () => { await command('profileSelect', { id: profile.id }); setTab('live'); }); }, ['effects'])}
        onTrimCopy={profile => transition(() => { setIsolate(false); setEditorOpen(true); void run('clipOpenProfile', { id: profile.id }); }, ['clip'])}
        onTrain={state.training ? profile => { setError(''); setTrainId(profile.id); void run('trainPrepare'); } : undefined}
        trainingId={training?.running ? training.profileId : undefined}
        onDelete={setDeleteProfile}
        transcripts={state.speech?.transcripts}
        openTranscriptionModels={state.speech?.canTranscribe ? undefined : getTranscriptionModels}
        onWords={profile => { setError(''); setWordsId(profile.id); }}
      />
    )}

    <Modal
      open={effectsOpen}
      onClose={closeEffects}
      title="Save your voice settings"
      description="Give this mix a name so you can come back to it."
      footer={<>
        <Button onClick={closeEffects} disabled={blocked}>Cancel</Button>
        <Button variant="primary" busy={busy === 'profileSaveEffects'} disabled={blocked || !effectsName.trim()} onClick={() => void execute('profileSaveEffects', async () => {
          await command('profileSaveEffects', {
            name: effectsName,
            settings: { ...settings, muted: state.settings?.muted === true },
            ...(replaceEffects && selected?.kind === 'effects' ? { id: selected.id } : {}),
          });
          setEffectsOpen(false);
        })}>{replaceEffects ? 'Save changes' : 'Save voice'}</Button>
      </>}
    >
      <Field label="Voice name">
        <Input value={effectsName} maxLength={80} onChange={event => setEffectsName(event.target.value)} />
      </Field>
      {selected?.kind === 'effects' && (
        <Toggle label={`Update “${selected.name}”`} description="Turn off to save a separate voice." checked={replaceEffects} onChange={setReplaceEffects} />
      )}
    </Modal>

    <Modal
      open={!!nameAction}
      onClose={closeName}
      title={nameAction?.action === 'profileDuplicate' ? 'Duplicate voice' : 'Rename voice'}
      footer={<>
        <Button onClick={closeName} disabled={blocked}>Cancel</Button>
        <Button variant="primary" disabled={blocked || !nameAction?.name.trim()} onClick={() => void execute(nameAction!.action, async () => {
          await command(nameAction!.action, { id: nameAction!.id, name: nameAction!.name });
          setNameAction(null);
        })}>Save</Button>
      </>}
    >
      <Field label="Voice name">
        <Input value={nameAction?.name || ''} maxLength={80} onChange={event => setNameAction(action => action ? { ...action, name: event.target.value } : null)} />
      </Field>
    </Modal>

    <ConfirmDialog
      open={!!deleteProfile}
      title="Delete this voice?"
      description={`“${deleteProfile?.name || ''}” will be removed from the local voice library. The original imported file is kept.`}
      onClose={closeDelete}
      onConfirm={async () => { await command('profileDelete', { id: deleteProfile.id }); }}
    />

    <VoiceWordsModal
      profile={profiles.find(profile => profile.id === wordsId)}
      saved={state.speech?.transcripts?.find((item: any) => item.id === wordsId)?.text ?? ''}
      canTranscribe={state.speech?.canTranscribe === true}
      busy={busy}
      blocked={blocked}
      error={error}
      run={run}
      onCancel={() => { void command('cancel').catch(e => setError(String(e))); }}
      onClose={() => setWordsId('')}
      openModels={openTranscriptionModels && (() => { setWordsId(''); getTranscriptionModels!(); })}
    />

    <VoiceClipModal
      open={editorOpen && !!clip}
      onClose={closeEditor}
      error={error}
      status={status}
      blocked={blocked}
      clip={clip}
      clipDuration={clipDuration}
      trim={trim}
      setTrim={setTrim}
      selectionMs={selectionMs}
      wanted={[...models, ...(state.speech?.models || [])].filter(item => item.clip && (item.clip.min || item.clip.max || item.clip.uses))}
      clipCanSave={clipCanSave}
      editorName={editorName}
      setEditorName={setEditorName}
      playhead={playhead}
      setPlayhead={setPlayhead}
      busy={busy}
      musicRemovalAvailable={!!state.musicRemovalAvailable}
      onClear={() => transition(() => {
        if (status.busy) void command('cancel').catch(() => {});
        else { setIsolate(false); void run('clipClear'); }
      }, ['clip'])}
      onSave={() => void execute('clipSave', async () => {
        await saveTrim();
        if (!await command('clipSave', { name: editorName, isolateDialogue })) return;
        setClipBaseline({ id: clip.id, ...trim, name: editorName });
        setEditorOpen(false);
        setTab('library');
      })}
      onPlayPause={() => void execute('clipPlay', async () => {
        if (status.clipPlaying) { setPlayhead(status.clipPositionMs || trim.startMs); await command('clipPause'); }
        else { await saveTrim(); await command('clipPlay', { isolateDialogue, positionMs: Math.max(trim.startMs, Math.min(trim.endMs, playhead)) }); }
      })}
      isolateDialogue={isolateDialogue}
      onIsolate={enabled => {
        if (status.clipPlaying) void run('clipPause');
        setIsolate(enabled);
      }}
    />

    {state.training && <VoiceTrainModal
      profile={profiles.find(profile => profile.id === trainId)}
      onClose={() => setTrainId('')}
      training={state.training}
      job={training}
      error={error}
      blocked={blocked}
      running={isRunning}
      busy={busy}
      run={run}
      openModels={openModels && (() => { setTrainId(''); transition(openModels, ['effects', 'clip']); })}
    />}

    {state.dataset && <VoiceRecordingsModal
      open={recordingsOpen || (editorOpen && !clip)}
      reference={editorOpen}
      onClose={() => { if (!blocked) { setRecordingsOpen(false); setEditorOpen(false); void command('datasetPause').catch(() => {}); } }}
      onSaved={() => { setRecordingsOpen(false); setTab('library'); }}
      dataset={state.dataset}
      musicRemovalAvailable={!!state.musicRemovalAvailable}
      audioSources={state.audioSources}
      status={status}
      error={error}
      busy={busy}
      blocked={blocked}
      run={run}
      onCancel={() => { void command('cancel').catch(e => setError(String(e))); }}
    />}

    <DiscardDialog open={nextAction !== null} onKeep={() => setNextAction(null)} onDiscard={() => {
      const action = nextAction; setNextAction(null); action?.();
    }} />
  </div>;
}
