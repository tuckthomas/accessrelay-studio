import { CaptureSourceControls } from '../components/CaptureSourceControls';
import { useState } from 'react';
import { getGameMeta } from '../games';
import { useGamePluginRetry, useGamePluginError, useGameVisionWorkspace } from '../game-plugins/registry';
import type { GameControllerHost } from '../game-plugins/api';
import type { GameplayWindowControls } from '../components/GameplayPreview';
import { Button, Card, DiscardDialog, Icon, Notice, hasUnsavedChanges } from '../ui';

export interface GameAddonDescriptor {
  gameId: string;
  pluginId: string;
  title?: string;
  coverUrl?: string | null;
}

export function GameAddonPage({
  state = {},
  status,
  command,
  controller,
  addon,
  gameDescriptors = [],
  captureWindow,
  onBack,
  openTraining,
}: {
  state?: any;
  status?: any;
  command: (action: string, args?: any) => Promise<any>;
  controller?: GameControllerHost;
  addon: GameAddonDescriptor;
  gameDescriptors?: { id: string; coverUrl?: string | null; replayPracticeAvailable?: boolean | null }[];
  captureWindow?: GameplayWindowControls;
  onBack: () => void;
  openTraining?: (pluginId: string) => Promise<any>;
}) {
  const [busy, setBusy] = useState(''), [error, setError] = useState('');
  const [pending, setPending] = useState<{ action: string; id: string } | null>(null), [draftEpoch, setDraftEpoch] = useState(0);
  const live = status ?? state.status ?? {}, session = live.session ?? {};
  const sources = live.sources ?? state.sources ?? [], sourceId = live.selectedSourceId ?? state.selectedSourceId ?? '';
  const plugins = state.plugins ?? [];
  const pluginId = addon.pluginId, installed = plugins.some((plugin: any) => plugin.id === pluginId);
  const Workspace = useGameVisionWorkspace(pluginId), Plugin = installed ? Workspace : undefined;
  const pluginError = useGamePluginError(pluginId), retryPlugin = useGamePluginRetry(pluginId);
  const meta = getGameMeta(addon.gameId || pluginId, addon.title);
  const title = meta.title;
  const descriptor = gameDescriptors.find(d => d.id === pluginId);
  const coverUrl = addon.coverUrl || descriptor?.coverUrl || null;
  const saving = (!!live.training?.hasTake && !live.training?.isFinalized)
    || (!!live.diagnosticRecording && !live.diagnosticRecording.isFinalized);
  const locked = !!session.running || !!live.stopping || saving, working = !!busy || !!live.busy || live.trainingJob?.state === 'running';

  async function run(action: string, args?: any) {
    setError(''); setBusy(action);
    try { await command(action, args); }
    catch (e) { setError(e instanceof Error ? e.message : String(e)); }
    finally { setBusy(''); }
  }
  const choose = (action: string, id: string) => { if (hasUnsavedChanges()) setPending({ action, id }); else void run(action, { id }); };

  return <div className="page-stack game-addon-page">
    <div className="game-addon-nav">
      <Button variant="ghost" onClick={onBack}><Icon name="arrowLeft" size={17} />Back to Add-Ons</Button>
      <div className="button-group">
        {installed && openTraining && <Button disabled={locked || working} onClick={() => void openTraining(pluginId)}>
          <Icon name="book" size={17} />Model Training</Button>}
      </div>
    </div>

    <section className="game-addon-hero">
      <div className="game-addon-cover">
        {coverUrl
          ? <img src={coverUrl} alt={`${title} cover art`} />
          : <div className="game-cover-fallback" style={{ ['--game-accent' as any]: meta.accent }} />}
        <div className="game-addon-cover-scrim" />
      </div>
      <div className="game-addon-hero-body">
        <h1>{title}</h1>
        {session.running && <p role="status">Capture live</p>}
      </div>
    </section>

    {installed && descriptor?.replayPracticeAvailable === false && <Notice>
      This version supports saved recordings without guided replay practice. Check Add-Ons for an update.
    </Notice>}
    {error && <Notice tone="danger">{error}</Notice>}
    {(state.pluginErrors ?? []).map((message: string) => <Notice key={message} tone="danger">{message}</Notice>)}

    <Card title="Capture settings"><CaptureSourceControls xbox={live.xbox ?? state.xbox} sources={sources} sourceId={sourceId}
      locked={locked} working={working} busy={busy} choose={choose} run={run}
      refresh={() => { if (!locked && !working) command('sourceRefresh').catch(e => setError(e instanceof Error ? e.message : String(e))); }} /></Card>

    {Plugin
      ? <Plugin key={pluginId + draftEpoch} state={state} status={status} command={command} controller={controller} mode="live" captureWindow={captureWindow} />
      : installed
        ? <Card>{pluginError ? <Notice tone="danger">{pluginError} <Button onClick={retryPlugin}>Try loading the add-on again</Button></Notice> : <p role="status">Loading {title} add-on…</p>}</Card>
        : <Card title={`${title} is not installed`}>
          <p className="subtle">Install this game add-on from Add-Ons before opening its workspace.</p>
          <Button variant="primary" onClick={onBack}><Icon name="store" size={17} />Go to Add-Ons</Button>
        </Card>}

    <DiscardDialog open={pending !== null} onKeep={() => setPending(null)} onDiscard={() => {
      const next = pending; setPending(null); setDraftEpoch(value => value + 1);
      if (next) void run(next.action, { id: next.id });
    }} />
  </div>;
}
