import { StreamStatistics } from '../components/StreamStatistics';
import { CaptureSourceControls } from '../components/CaptureSourceControls';
import { useState } from 'react';
import { GameRecordingCard } from '../components/GameRecordingCard';
import { GameplayPreview, type GameplayWindowControls } from '../components/GameplayPreview';
import {
  Button, Card, DiscardDialog, Icon, Notice, SectionHeader,
  hasUnsavedChanges, type PageProps,
} from '../ui';

export type { VisionMode, VisionWorkspaceProps } from '../game-plugins/api';

export function VisionPage({ state = {}, status, command, captureWindow, openRecordingSettings }: PageProps & {
  captureWindow?: GameplayWindowControls; openRecordingSettings?: () => void;
}) {
  const [busy, setBusy] = useState('');
  const [error, setError] = useState('');
  const [pending, setPending] = useState<{ action: string; id: string } | null>(null);
  const live = status ?? state.status ?? {};
  const session = live.session ?? {};
  const sources = live.sources ?? state.sources ?? [];
  const sourceId = live.selectedSourceId ?? state.selectedSourceId ?? '';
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
    <SectionHeader title="Capture" />
    {error && <Notice tone="danger">{error}</Notice>}
    {(state.pluginErrors ?? []).map((message: string) => <Notice key={message} tone="danger">{message}</Notice>)}

    <Card title="Capture settings">
      <div className="stack">
        <CaptureSourceControls xbox={live.xbox ?? state.xbox} sources={sources} sourceId={sourceId}
          locked={locked} working={working} busy={busy} choose={choose} run={run}
          refresh={() => { if (!locked && !working) command('sourceRefresh').catch(e => setError(e instanceof Error ? e.message : String(e))); }} />
      </div>
    </Card>

    <GameplayPreview status={live} window={captureWindow} onError={setError} actions={session.running || live.stopping
      ? <Button active={true} aria-pressed={undefined} disabled={!!live.stopping} onClick={() => void run('stop')}><Icon name="stop" size={17} />Stop capture</Button>
      : <Button active={false} aria-pressed={undefined} disabled={!sourceId || working} busy={busy === 'start'} onClick={() => void run('start', { loadModel: false })}><Icon name="play" size={17} />Start capture</Button>} />
    <StreamStatistics key={state.settingsProfileId} profileId={state.settingsProfileId}
      saved={state.settings?.streamTelemetry} live={live} direct={(live.xbox ?? state.xbox)?.direct === true}
      locked={locked || working} command={command} />
    {live.gameRecording && <GameRecordingCard status={live.gameRecording} command={command} openSettings={openRecordingSettings} />}

    <DiscardDialog open={pending !== null} onKeep={() => setPending(null)} onDiscard={() => {
      const next = pending; setPending(null);
      if (next) void run(next.action, { id: next.id });
    }} />
  </div>;
}
