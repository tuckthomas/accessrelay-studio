import { CaptureSourceControls } from '../components/CaptureSourceControls';
import { useState } from 'react';
import { useGamePluginRetry, useGameVisionWorkspace, useGamePluginError } from '../game-plugins/registry';
import { GameRecordingCard } from '../components/GameRecordingCard';
import { GameplayPreview, type GameplayWindowControls } from '../components/GameplayPreview';
import {
  Button, Card, DiscardDialog, Disclosure, Field, Icon, Notice, SectionHeader,
  Select, SelectOption, StatusText, hasUnsavedChanges, type PageProps,
} from '../ui';

import type { VisionMode } from '../game-plugins/api';
export type { VisionMode, VisionWorkspaceProps } from '../game-plugins/api';

export function VisionPage({ state = {}, status, command, mode = 'live', captureWindow, openMarketplace, openRecordingSettings }: PageProps & {
  mode?: VisionMode; captureWindow?: GameplayWindowControls; openMarketplace?: () => void; openRecordingSettings?: () => void;
}) {
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const [pending, setPending] = useState<{ action: string; id: string } | null>(null);
  const [draftEpoch, setDraftEpoch] = useState(0);
  const live = status ?? state.status ?? {};
  const session = live.session ?? {};
  const sources = live.sources ?? state.sources ?? [];
  const sourceId = live.selectedSourceId ?? state.selectedSourceId ?? '';
  const plugins = state.plugins ?? [];
  const pluginId = mode === 'training' ? (state.selectedPluginId ?? '') : '';
  const installed = mode === 'training' && plugins.some((plugin: any) => plugin.id === pluginId);
  const Workspace = useGameVisionWorkspace(pluginId);
  const Plugin = installed ? Workspace : undefined;
  const pluginError = useGamePluginError(pluginId);
  const retryPlugin = useGamePluginRetry(pluginId);
  const saving = (!!live.training?.hasTake && !live.training?.isFinalized)
    || (!!live.diagnosticRecording && !live.diagnosticRecording.isFinalized);
  const locked = !!session.running || !!live.stopping || saving;
  const working = !!busy || !!live.busy || live.trainingJob?.state === 'running';

  async function run(action: string, args?: any) {
    setError(''); setBusy(action);
    try { await command(action, args); }
    catch (e) { setError(e instanceof Error ? e.message : String(e)); }
    finally { setBusy(''); }
  }
  const choose = (action: string, id: string) => {
    if (hasUnsavedChanges()) setPending({ action, id }); else void run(action, { id });
  };

  return <div className="page-stack remote-play-page">
    <SectionHeader
      title={mode === 'training' ? 'Model Training' : 'Capture'}
      actions={mode === 'training' ? (
        <Field label="Training plugin">
          <Select disabled={locked || working} value={pluginId} onValueChange={selectionValue => choose('pluginSelect', selectionValue)}>
            <SelectOption value="">None</SelectOption>
            {plugins.map((plugin: any) => <SelectOption key={plugin.id} value={plugin.id}>{plugin.name}</SelectOption>)}
          </Select>
        </Field>
      ) : undefined}
    />
    {error && <Notice tone="danger">{error}</Notice>}
    {(state.pluginErrors ?? []).map((message: string) => <Notice key={message} tone="danger">{message}</Notice>)}

    <Card title="Capture settings">
      <div className="stack">
        <CaptureSourceControls xbox={live.xbox ?? state.xbox} sources={sources} sourceId={sourceId}
          locked={locked} working={working} busy={busy} choose={choose} run={run}
          refresh={() => { if (!locked && !working) command('sourceRefresh').catch(e => setError(e instanceof Error ? e.message : String(e))); }} />
        {mode === 'training' && (
          <>
            <div className="form-grid training-folder-settings">
              {([
                ['dataset', 'Training data folder', state.trainingSetup?.datasetRoot],
                ['workspace', 'Model output folder', state.trainingSetup?.workspaceRoot],
              ] as const).map(([kind, label, path]) => (
                <Field key={kind} label={label}>
                  <div className="row">
                    <Button disabled={locked || working} onClick={() => void run('trainingConfigure', { kind })}>
                      {path ? 'Change…' : 'Choose folder…'}
                    </Button>
                  </div>
                  {path && <span className="subtle training-folder-path" title={path}>{path}</span>}
                </Field>
              ))}
            </div>
            <Disclosure title="Training environment" className="training-folder-settings">
              <Field label="Python interpreter">
                <div className="row">
                  <Button disabled={locked || working} onClick={() => void run('trainingConfigure', { kind: 'python' })}>
                    {state.trainingSetup?.python ? 'Change interpreter…' : 'Choose interpreter…'}
                  </Button>
                </div>
                {state.trainingSetup?.python && <span className="subtle training-folder-path" title={state.trainingSetup.python}>{state.trainingSetup.python}</span>}
              </Field>
            </Disclosure>
          </>
        )}
      </div>
    </Card>

    {mode === 'training' ? (
      Plugin ? <Plugin key={pluginId + mode + draftEpoch} state={state} status={status} command={command} mode={mode} captureWindow={captureWindow} />
        : installed ? <Card>{pluginError ? <Notice tone="danger"><p>{pluginError}</p><div className="row"><Button variant="primary" onClick={retryPlugin}>Try loading the add-on again</Button></div></Notice> : <StatusText live>Loading plugin…</StatusText>}</Card>
        : <Card title={plugins.length ? 'Choose a training plugin' : 'No training plugins installed'}>
            <div className="stack">
              <p className="subtle">{plugins.length ? 'Select an installed plugin above.' : 'Install a game plugin from Marketplace.'}</p>
              {openMarketplace && <Button variant="primary" onClick={openMarketplace}><Icon name="store" size={17} />Browse Marketplace</Button>}
            </div>
          </Card>
    ) : (
      <GameplayPreview status={live} window={captureWindow} onError={setError} actions={session.running || live.stopping
        ? <Button active={true} aria-pressed={undefined} disabled={!!live.stopping} onClick={() => void run('stop')}><Icon name="stop" size={17} />Stop capture</Button>
        : <Button active={false} aria-pressed={undefined} disabled={!sourceId || working} busy={busy === 'start'} onClick={() => void run('start', { loadModel: false })}><Icon name="play" size={17} />Start capture</Button>} />
    )}
    {mode === 'live' && live.gameRecording && <GameRecordingCard status={live.gameRecording} command={command} openSettings={openRecordingSettings} />}

    <DiscardDialog open={pending !== null} onKeep={() => setPending(null)} onDiscard={() => {
      const next = pending; setPending(null); setDraftEpoch(value => value + 1);
      if (next) void run(next.action, { id: next.id });
    }} />
  </div>;
}
