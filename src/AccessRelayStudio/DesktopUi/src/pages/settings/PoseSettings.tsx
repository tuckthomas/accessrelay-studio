import { useEffect, useState } from 'react';
import { Button, Card, DataTable, Field, Select, SelectOption, StatusText, type PageProps } from '../../ui';

type Timing = { count: number; medianMs: number; p95Ms: number };
type Model = { id: string; size: number; bytes: number; installed: boolean; timing?: Timing };
type Choice = { ms: number; id: string; pluginId: string; pluginName: string; selected: string };
type Game = { key: string; name: string; selected: string; choices: Choice[] };
type PoseState = {
  provider: string; selected: string; active?: string; movement?: string; capturing: boolean;
  models: Model[]; games: Game[]; measuredAt?: string; source?: string; busy: boolean; progress: string;
};
const modelName = (id: string) => id.replace('rtmo-', 'RTMO-');
const megabytes = (bytes: number) => Math.ceil(bytes / 1_000_000) + ' MB';
const time = (ms?: number) => ms == null ? '—' : ms.toFixed(1) + ' ms';

function usePoseSettings(command: PageProps['command']) {
  const [data, setData] = useState<PoseState | null>(null);
  const [working, setWorking] = useState('');
  const [failed, setFailed] = useState(false);
  const busy = !!working || !!data?.busy;

  useEffect(() => {
    let disposed = false;
    let timer: number;
    async function refresh() {
      try {
        const next = await command('poseSettings');
        if (disposed) return;
        if (next?.models) setData(next);
        setFailed(!next?.models);
        if (working || next?.busy) timer = window.setTimeout(refresh, 900);
      } catch { if (!disposed) setFailed(true); }
    }
    void refresh();
    return () => { disposed = true; window.clearTimeout(timer); };
  }, [command, working]);

  async function run(action: string, args?: { game: string; model: string; pluginId?: string }) {
    setWorking(action);
    try { setData(await command(action, args)); }
    catch { /* The desktop reports command errors through the notification center. */ }
    finally { setWorking(''); }
  }

  const choices = (game: string, value: string, pluginId?: string) => data && <Select value={value} disabled={busy}
    onValueChange={model => void run('poseSelectionSet', pluginId ? { game, pluginId, model } : { game, model })}>
    {game && <SelectOption value="inherit">{pluginId ? 'Use game setting' : 'Use default'}</SelectOption>}
    <SelectOption value="auto">Automatic</SelectOption>
    {data.models.map(model => <SelectOption key={model.id} value={model.id}>
      {modelName(model.id)} · {model.size} × {model.size}{model.installed ? '' : ' · Download ' + megabytes(model.bytes)}
    </SelectOption>)}
  </Select>;
  const loading = <StatusText live>{failed ? 'Pose settings are unavailable.' : 'Reading pose settings…'}</StatusText>;
  return { data, working, busy, run, choices, loading };
}

function budget(choice: Choice, models: Model[]) {
  const p95 = models.find(m => m.id === choice.id)?.timing?.p95Ms;
  const measured = p95 == null ? '' : ' · ' + time(p95) + ' P95' + (p95 > choice.ms ? ' (over budget)' : '');
  return choice.ms + ' ms budget · ' + modelName(choice.id) + measured;
}

export function AddonPoseModel({ pluginId, label, command }: Pick<PageProps, 'command'> & { pluginId: string; label: string }) {
  const { data, busy, choices, loading } = usePoseSettings(command);
  if (!data) return loading;
  const game = data.games.find(g => g.choices.some(c => c.pluginId === pluginId));
  const choice = game?.choices.find(c => c.pluginId === pluginId);
  if (!game || !choice) return null;
  return <Field label={label} hint={busy ? data.progress || 'Preparing models.' :
    budget(choice, data.models) + '. Saves immediately for this add-on across all profiles. Applies when capture next starts.'}>
    {choices(game.key, choice.selected, pluginId)}
  </Field>;
}

export function PoseSettings({ command }: Pick<PageProps, 'command'>) {
  const { data, working, busy, run, choices, loading } = usePoseSettings(command);
  if (!data) return loading;
  const missing = data.models.filter(model => !model.installed).reduce((sum, model) => sum + model.bytes, 0);
  return <>
    <div className="split-grid">
      <Card title="Default pose model" description="All games share one copy of each model. Changes apply when capture next starts.">
        <div className="stack">
          <Field label="Pose model" hint="Automatic uses the highest quality model with a measured 95th percentile inside the active add-on’s time budget. RTMO-t is the fallback.">
            {choices('', data.selected)}
          </Field>
          {data.active && <StatusText>Active model · {modelName(data.active)} on {data.provider}</StatusText>}
          {data.movement && <StatusText>Movement model · {modelName(data.movement)} on {data.provider}</StatusText>}
          {!data.measuredAt && <StatusText>Run the benchmark to enable automatic upgrades on {data.provider}.</StatusText>}
        </div>
      </Card>
      <Card title="Game overrides" description="Each choice applies to the game unless an add-on has its own selection.">
        <div className="stack">
          {data.games.length === 0 && <StatusText>Install a game add-on with pose detection to set an override.</StatusText>}
          {data.games.map(game => <Field key={game.key} label={game.name}
            hint={[...new Set(game.choices.map(c => (c.selected === 'inherit' ? '' : c.pluginName + ' override · ') + budget(c, data.models)))].join(' / ')}>
            {choices(game.key, game.selected)}
          </Field>)}
        </div>
      </Card>
    </div>
    <Card title="Pose benchmark" description={'Test all four models on ' + data.provider + '. ' +
      (data.capturing ? 'Uses the current capture. Gameplay frames stay in memory.' : 'Uses a synthetic frame. Start capture for a gameplay test.')}>
      <div className="stack">
        <DataTable caption="Pose model performance" headers={['Model', 'Input', 'Storage', 'Samples', 'Median', '95th percentile']}
          rows={data.models.map(m => ({ key: m.id, cells: [modelName(m.id), m.size + ' × ' + m.size,
            m.installed ? megabytes(m.bytes) : 'Available', m.timing?.count ?? '—', time(m.timing?.medianMs), time(m.timing?.p95Ms)] }))} />
        {data.measuredAt && <StatusText>{data.source} · {new Date(data.measuredAt).toLocaleString()}</StatusText>}
        <div className="card-footer-bar">
          <StatusText live>{busy ? data.progress || 'Preparing models…' : missing
            ? 'Downloads up to ' + megabytes(missing) + ' of missing models from OpenMMLab.'
            : 'All models are installed. A new test replaces these timings.'}</StatusText>
          <div className="row">
            {busy && <Button onClick={() => void command('poseCancel').catch(() => {})}>Cancel</Button>}
            <Button variant="primary" disabled={busy} busy={working === 'poseBenchmark'}
              onClick={() => void run('poseBenchmark')}>Benchmark all models</Button>
          </div>
        </div>
      </div>
    </Card>
  </>;
}
