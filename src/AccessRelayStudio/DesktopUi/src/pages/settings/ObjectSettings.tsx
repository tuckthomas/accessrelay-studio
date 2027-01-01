import { useCallback, useEffect, useState } from 'react';
import { Button, Card, ConfirmDialog, DataTable, Disclosure, Field, KeyValueList, Select, SelectOption, StatusText, type PageProps } from '../../ui';

type Timing = { count: number; medianMs: number; p95Ms: number };
type Times = { count: number; p50Ms: number; p95Ms: number; p99Ms: number };
type Mode = 'heuristics' | 'compare' | 'auto';
type Model = {
  id: string; license: string; classes: string[]; width: number; height: number;
  imported: boolean; cpuBudgetMs: number; cuda?: Timing; cpu?: Timing;
};
type Comparison = { compared: number; agreed: number; detectorOnly: number; fallbackOnly: number };
type Addon = { pluginId: string; name: string; selected: string; effective: Mode; comparison?: Comparison };
type Game = { key: string; name: string; selected: string; model?: Model; addons: Addon[] };
type Live = {
  state: string; modelId?: string; provider?: string; reason?: string; consumers: number; admitted: number; completed: number;
  queueDrops: number; staleDrops: number; outOfOrder: number; reads: number; lateReads: number;
  metricsAvailable?: boolean; thumbnailDrops?: number | null; inferenceDrops?: number | null; historyGaps?: number;
  inference?: Times; captureToUse?: Times; copy?: Times;
};
type ObjectState = { provider: string; capturing: boolean; busy: boolean; progress: string; selected: Mode; live: Live; games: Game[] };

const modes: Record<Mode, string> = { heuristics: 'Heuristics only', compare: 'Shadow compare', auto: 'Auto' };
const states: Record<string, string> = {
  off: 'Off', missing: 'No detector imported', loading: 'Loading', late: 'Waiting for a result', failed: 'Stopped', current: 'Running'
};
const time = (ms?: number) => ms == null ? '—' : ms.toFixed(1) + ' ms';
const times = (value?: Times) => value?.count ? time(value.p50Ms) + ' median · ' + time(value.p95Ms) + ' P95 · ' + time(value.p99Ms) + ' P99' : '—';

export function ObjectSettings({ command }: Pick<PageProps, 'command'>) {
  const [data, setData] = useState<ObjectState | null>(null);
  const [failed, setFailed] = useState(false);
  const [working, setWorking] = useState('');
  const [removing, setRemoving] = useState<Game | null>(null);
  const busy = !!working || !!data?.busy;

  const refresh = useCallback(async () => {
    try {
      const next = await command('objectSettings');
      if (next?.games) setData(next);
      setFailed(!next?.games);
      return next as ObjectState | null;
    } catch { setFailed(true); return null; }
  }, [command]);

  // Only a capture or a running operation changes this page by itself.
  useEffect(() => {
    let disposed = false, timer = 0;
    async function poll() {
      const next = await refresh();
      if (!disposed && next && (working || next.busy || next.capturing)) timer = window.setTimeout(poll, 1500);
    }
    void poll();
    return () => { disposed = true; window.clearTimeout(timer); };
  }, [refresh, working]);

  async function run(action: string, args?: Record<string, string>) {
    setWorking(action + (args?.game ?? ''));
    try { setData(await command(action, args)); }
    catch { /* The desktop reports command errors through the notification center. */ }
    finally { setWorking(''); }
  }

  if (!data) return <StatusText live>{failed ? 'Object detection settings are unavailable.' : 'Reading object detection settings…'}</StatusText>;
  const picker = (value: string, args: { game: string; pluginId?: string }, inherit: string) =>
    <Select value={value} onValueChange={mode => void run('objectModeSet', { ...args, mode })}>
      <SelectOption value="inherit">{inherit}</SelectOption>
      {(Object.keys(modes) as Mode[]).map(mode => <SelectOption key={mode} value={mode}>{modes[mode]}</SelectOption>)}
    </Select>;

  return <>
    <Card title="Object detection" description="A trained model can find objects such as the ball once per frame and share them with every active add-on. Off until you turn it on."
      actions={<Button disabled={busy || data.games.length === 0} busy={working === 'objectImport'} onClick={() => void run('objectImport')}>Import detector</Button>}>
      <div className="stack">
        <KeyValueList items={[
          { label: 'Heuristics only', value: 'Add-ons use their own detection.' },
          { label: 'Shadow compare', value: 'The detector runs for comparison. It never changes what add-ons do.' },
          { label: 'Auto', value: 'Add-ons use the detector, and return to their own detection whenever it is late or unavailable.' }
        ]} />
        {data.games.length === 0 && <StatusText>Install an add-on that uses object detection to choose a mode.</StatusText>}
        {busy && <StatusText live>{data.progress || 'Saving…'}</StatusText>}
      </div>
    </Card>
    {data.games.map(game => <Card key={game.key} title={game.name}
      description={game.model ? game.model.id + ' · ' + game.model.width + ' × ' + game.model.height + ' · Finds ' + game.model.classes.join(', ') + ' · ' + game.model.license
        : 'No detector imported. Add-ons use their own detection in every mode.'}
      actions={game.model && <div className="row">
        {game.model.imported && <Button variant="danger" disabled={busy} onClick={() => setRemoving(game)}>Remove detector</Button>}
        <Button disabled={busy} busy={working === 'objectBenchmark' + game.key} onClick={() => void run('objectBenchmark', { game: game.key })}>Benchmark</Button>
      </div>}>
      <div className="stack">
        <Field label={game.name + ' detection'} hint="Changes apply to the next frame.">
          {picker(game.selected, { game: game.key }, 'Use default (' + modes[data.selected] + ')')}
        </Field>
        {game.addons.map(addon => <Field key={addon.pluginId} label={addon.name} hint={'Now · ' + modes[addon.effective]}>
          {picker(addon.selected, { game: game.key, pluginId: addon.pluginId }, 'Use game setting')}
        </Field>)}
        {game.addons.some(addon => addon.comparison) && <>
          <DataTable caption={game.name + ' shadow comparison'} headers={['Add-on', 'Compared', 'Same answer', 'Detector only', 'Own detection only']}
            rows={game.addons.flatMap(({ pluginId, name, comparison }) => comparison ? [{ key: pluginId, cells: [
              name, comparison.compared, (100 * comparison.agreed / comparison.compared).toFixed(1) + '%', comparison.detectorOnly, comparison.fallbackOnly
            ] }] : [])} />
          <StatusText>These counts show agreement, not accuracy. Either side can be wrong. They restart with Studio.</StatusText>
        </>}
        {game.model && <DataTable caption={game.name + ' detector performance'} headers={['Provider', 'Samples', 'Median', '95th percentile', 'Use']}
          rows={([['CUDA', game.model.cuda], ['CPU', game.model.cpu]] as const).map(([name, timing]) => ({ key: name, cells: [
            name, timing?.count ?? '—', time(timing?.medianMs), time(timing?.p95Ms),
            name === 'CUDA' ? 'Main' : !timing ? 'Benchmark to allow the CPU'
              : timing.p95Ms <= game.model!.cpuBudgetMs ? 'Fallback' : 'Too slow (limit ' + time(game.model!.cpuBudgetMs) + ')'
          ] }))} />}
      </div>
    </Card>)}
    {data.capturing && data.live.consumers > 0 && <Disclosure title="Live detector" meta={states[data.live.state] ?? data.live.state}>
      <KeyValueList items={[
        { label: 'Model', value: data.live.modelId ? [data.live.modelId, data.live.provider].filter(Boolean).join(' on ') : '—' },
        ...(data.live.reason ? [{ label: 'Reason', value: data.live.reason }] : []),
        { label: 'Add-ons served', value: data.live.consumers }
      ]} />
      {data.live.metricsAvailable === false ? <StatusText>Detector measurements unavailable.</StatusText> : <KeyValueList items={[
        { label: 'Inference', value: times(data.live.inference) },
        { label: 'Capture to use', value: times(data.live.captureToUse) },
        { label: 'Thumbnail preparation', value: times(data.live.copy) },
        { label: 'Frames completed', value: data.live.completed + ' of ' + data.live.admitted },
        ...(data.live.thumbnailDrops != null && data.live.inferenceDrops != null ? [
          { label: 'Thumbnail queue drops', value: data.live.thumbnailDrops },
          { label: 'Inference queue drops', value: data.live.inferenceDrops }
        ] : [{ label: 'Replaced by a newer frame', value: data.live.queueDrops }]),
        { label: 'Stale frames', value: data.live.staleDrops },
        { label: 'Out-of-order frames', value: data.live.outOfOrder },
        { label: 'Missing frame history', value: data.live.historyGaps ?? '—' },
        { label: 'Late results', value: data.live.lateReads + ' of ' + data.live.reads }
      ]} />}
    </Disclosure>}
    <ConfirmDialog open={!!removing} title="Remove this detector?" confirmLabel="Remove detector" onClose={() => setRemoving(null)}
      description={'Add-ons for ' + (removing?.name ?? 'this game') + ' return to their own detection. You can import the detector again from its folder.'}
      onConfirm={() => run('objectRemove', { game: removing!.key })} />
  </>;
}
