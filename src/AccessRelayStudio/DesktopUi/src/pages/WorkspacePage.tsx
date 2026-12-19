import { useEffect, useRef, useState, type Ref } from 'react';
import { Button, Card, Icon, Meter, MetricGrid, MetricTile, Notice, SectionHeader, SelectableCard } from '../ui';
import type { SystemStatus } from '../api';

type Feature = 'controller' | 'vision' | 'voice';
type Pending = 'start' | 'stop' | null;
export function WorkspacePage({ state, status, command, navigate, onStopAll }: {
  state: any; status: any; command: (method: string, args?: any) => Promise<any>; navigate: (page: any) => void; onStopAll?: () => void;
}) {
  const controller = status.controller || {}, voice = status.voice || {}, vision = status.vision || {};
  const profile = state.controller?.activeProfile;
  const [pending, setPending] = useState<Record<Feature, Pending>>({ controller: null, vision: null, voice: null });
  const operations = useRef({ controller: 0, vision: 0, voice: 0 });
  const [monitorBusy, setMonitorBusy] = useState(false);
  const monitorEnabled = state.settings?.resourceMonitoringEnabled !== false;
  const resources = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const panel = resources.current;
    if (!panel || !monitorEnabled || !window.chrome?.webview) return;
    // Viewing the counters is separate from the user's saved On/Off choice.
    // A keyboard user can tab to the switch before the charts scroll into view.
    const card = panel.closest('section');
    let inView = typeof IntersectionObserver !== 'function';
    let active = false, disposed = false;
    const update = () => {
      const visible = inView || !!card?.contains(document.activeElement);
      if (disposed || visible === active) return;
      active = visible;
      void command('app.resourceVisibility', { visible }).catch(() => {});
    };
    const onBlur = () => queueMicrotask(update);
    card?.addEventListener('focusin', update);
    card?.addEventListener('focusout', onBlur);
    const observer = inView ? null : new IntersectionObserver(entries => {
      const last = entries[entries.length - 1];
      inView = !!last?.isIntersecting && last.intersectionRatio > 0;
      update();
    }, { threshold: [0, 0.001] });
    observer?.observe(panel);
    update();
    return () => {
      disposed = true;
      observer?.disconnect();
      card?.removeEventListener('focusin', update);
      card?.removeEventListener('focusout', onBlur);
      if (active) void command('app.resourceVisibility', { visible: false }).catch(() => {});
    };
  }, [command, monitorEnabled]);
  const recording = vision.training?.isRecording || vision.recording?.isRecording;
  const visionRunning = vision.session?.running || vision.running || recording;
  const commandListening = voice.commands?.recognition?.running || voice.commands?.output?.enabled;
  const runningState = {
    controller: !!controller.outputActive,
    vision: !!visionRunning,
    voice: !!(voice.isRunning || commandListening),
  };
  const startingState = {
    controller: !!(pending.controller === 'start' || controller.isStarting),
    vision: pending.vision === 'start',
    voice: !!(pending.voice === 'start' || voice.isStarting),
  };
  const engaged = {
    controller: runningState.controller || startingState.controller,
    vision: runningState.vision || startingState.vision,
    voice: runningState.voice || startingState.voice,
  };
  const sourceId = vision.selectedSourceId ?? state.vision?.selectedSourceId;
  const savingClip = vision.training?.hasTake && !vision.training?.isRecording && !vision.training?.isFinalized;
  const voiceModel = state.voice?.models?.find((model: any) => model.id === state.voice?.selectedModelId);
  const microphoneReady = state.voice?.devices?.microphones?.some((device: any) => device.id === state.voice?.microphoneId);
  const xbox = vision.xbox ?? state.vision?.xbox;
  const unavailable = {
    controller: controller.training ? 'Finish the training clip before connecting output.'
      : !controller.connected ? 'Connect a gamepad in Controller.' : xbox?.direct ? (xbox.connected ? '' : 'Connect your Xbox in Live Gameplay.') : !state.controller?.driverAvailable ? 'Install the output driver in Settings.' : '',
    vision: vision.stopping || savingClip ? 'Waiting for capture and clip saving to finish.' : vision.busy ? 'Live Gameplay setup is busy.'
      : !sourceId ? (xbox?.direct ? 'Connect your Xbox in Live Gameplay.' : 'Choose a gameplay window in Live Gameplay.') : '',
    voice: voice.busy && !voice.isStarting ? 'Finish the current Voice operation.' : state.voice?.prepared === false ? '' : !microphoneReady ? 'Choose a microphone in Voice.'
      : voiceModel?.isAvailable === false ? 'Choose an installed voice model in Voice.'
      : voiceModel?.usesReference && !state.voice?.selectedProfileId ? 'Choose a reference voice in Voice.'
      : state.voice?.destination === 'virtual' && state.voice?.virtualMicIssue ? state.voice.virtualMicIssue
      : state.voice?.destination === 'headphones' && !state.voice?.devices?.outputs?.some((device: any) => device.id === state.voice?.outputId) ? 'Choose headphones in Voice.' : '',
  };

  async function toggle(feature: Feature) {
    const start = !engaged[feature], operation = ++operations.current[feature];
    setPending(value => ({ ...value, [feature]: start ? 'start' : 'stop' }));
    try {
      const method = feature === 'controller' ? 'controller.' + (start ? 'scriptsSet' : 'outputStop')
        : feature + '.' + (start ? 'start' : 'stop');
      await command(method, feature === 'controller' && start ? { enabled: true } : feature === 'vision' && start ? { loadModel: !!state.vision?.selectedModelId } : undefined);
    } catch { /* The shared command handler presents the native error. */ }
    finally {
      if (operations.current[feature] === operation) setPending(value => ({ ...value, [feature]: null }));
    }
  }
  async function toggleMonitor() {
    setMonitorBusy(true);
    try { await command('app.resourceMonitoringSet', { enabled: !monitorEnabled }); }
    catch { /* Keep the saved state if changing the native preference failed. */ }
    finally { setMonitorBusy(false); }
  }
  const stopAll = () => {
    if (onStopAll) { onStopAll(); return; }
    window.dispatchEvent(new Event('accessrelay-stop-all'));
    void command('app.stopAll').catch(() => {});
  };

  const rows: { id: Feature; label: string; icon: string; detail: string }[] = [
    { id: 'controller', label: 'Controller output', icon: 'gamepad', detail: runningState.controller
      ? controller.deviceName || 'Virtual controller connected' : engaged.controller ? 'Connecting output…' : unavailable.controller || 'Output is off' },
    { id: 'vision', label: 'Live Gameplay', icon: 'camera', detail: recording ? 'Recording a training clip'
      : runningState.vision ? 'Capture is running' : engaged.vision ? 'Starting capture…' : unavailable.vision || 'Capture is off' },
    { id: 'voice', label: 'Voice', icon: 'mic', detail: voice.isRunning ? (voice.destination === 'headphones' ? 'Headphone preview' : 'Virtual microphone')
      : commandListening ? 'Voice commands are listening' : engaged.voice ? 'Starting voice…' : unavailable.voice || (state.voice?.prepared === false ? 'Checks your microphone when you turn Voice on.' : 'Voice processing is off') },
  ];
  return <div className="page-stack">
    <SectionHeader title="Your workspace" />
    {state.settings?.startupError && <Notice tone="danger">{state.settings.startupError}</Notice>}
    <div className="workspace-grid">
      <section className="workspace-hero">
        <div>
          <h2 className="hero-title">{controller.connected ? 'Controller settings' : 'Set up your controller'}</h2>
          <p className="hero-text">Choose a profile, remap buttons, or adjust stick sensitivity.</p>
        </div>
        <div className="hero-actions">
          <Button variant="primary" onClick={() => navigate('controller')}>
            <Icon name="gamepad" size={18} />{controller.connected ? 'Open controller' : 'Set up controller'}<Icon name="arrowRight" size={16} />
          </Button>
          {state.settings?.nativeHome && <Button onClick={() => { void command('app.nativeHome').catch(() => {}); }}>Player Home</Button>}
        </div>
      </section>
      <Card title="Controls" actions={<Button variant="danger" aria-keyshortcuts="F9" title="Stop all (F9)" onClick={stopAll}>Stop all</Button>}>
        <div className="session-list">{rows.map(row => {
          const blocked = !engaged[row.id] && !!unavailable[row.id];
          const actionLabel = pending[row.id] === 'stop' ? 'Stopping…' : startingState[row.id] ? 'Cancel' : runningState[row.id] ? 'On' : blocked ? 'Unavailable' : 'Off';
          const controlName = row.id === 'vision' ? 'Live Gameplay capture' : row.id === 'voice' ? 'Voice processing' : row.label;
          return <div className="session-item" key={row.id}>
          <span className="session-item-icon"><Icon name={row.icon} /></span>
          <div className="session-item-copy"><strong>{row.label}</strong><p id={'dashboard-' + row.id + '-detail'}>{row.detail}</p></div>
          <Button className="session-power" active={runningState[row.id]} aria-pressed={runningState[row.id]}
            aria-label={`${controlName}: ${actionLabel}`}
            aria-describedby={'dashboard-' + row.id + '-detail'}
            disabled={pending[row.id] === 'stop' || blocked} onClick={() => void toggle(row.id)}>
            {pending[row.id] ? <Icon name="loader" size={16} className="spin" /> : !blocked && <Icon name="power" size={16} />}
            {actionLabel}
          </Button>
        </div>;
        })}</div>
      </Card>
    </div>
    <h2>Pick up where you need to</h2>
    <div className="workspace-tools">
      <SelectableCard className="tool-card" onClick={() => navigate('controller')}>
        <div className="tool-card-top"><span className="tool-card-icon"><Icon name="sliders" size={24} /></span><Icon name="arrowUpRight" size={20} /></div>
        <div><span className="tool-card-title">Make the controls yours</span><p>Map a button, write a Lua script, or record controller input.</p></div>
        <span className="tool-card-link">{profile?.name || 'Open controller profiles'}</span>
      </SelectableCard>
      <SelectableCard className="tool-card" onClick={() => navigate('vision')}>
        <div className="tool-card-top"><span className="tool-card-icon"><Icon name="camera" size={24} /></span><Icon name="arrowUpRight" size={20} /></div>
        <div><span className="tool-card-title">Bring gameplay into view</span><p>Capture your game window and inspect live gameplay.</p></div>
        <span className="tool-card-link">Open Live Gameplay</span>
      </SelectableCard>
      <SelectableCard className="tool-card" onClick={() => navigate('voice')}>
        <div className="tool-card-top"><span className="tool-card-icon"><Icon name="audio" size={24} /></span><Icon name="arrowUpRight" size={20} /></div>
        <div><span className="tool-card-title">Find your sound</span><p>Shape your microphone, try a saved voice, or create a voice from a clip.</p></div>
        <span className="tool-card-link">Open your voice workspace</span>
      </SelectableCard>
    </div>
    <ResourceUse panelRef={resources} metrics={status.system || state.system || {}} enabled={monitorEnabled} busy={monitorBusy} onToggle={() => void toggleMonitor()} />
  </div>;
}

const valid = (value: any): value is number => typeof value === 'number' && Number.isFinite(value) && value >= 0;
const percent = (value: any) => valid(value) ? value.toFixed(1) + '%' : '—';
const bytes = (value: any) => valid(value) ? value >= 1024 ** 3 ? (value / 1024 ** 3).toFixed(2) + ' GiB' : (value / 1024 ** 2).toFixed(0) + ' MiB' : '—';
const ratio = (used: any, total: any) => valid(used) && valid(total) && total > 0 ? Math.min(100, used / total * 100) : null;

function UsageChart({ values, label }: { values: (number | null | undefined)[]; label: string }) {
  const readings = values.filter(valid);
  const segments: string[] = []; let segment = '';
  values.forEach((value, index) => {
    if (!valid(value)) { if (segment) segments.push(segment); segment = ''; return; }
    segment += (segment ? ' L' : 'M') + (index / 59 * 300).toFixed(1) + ',' + (46 - Math.min(100, value) / 100 * 44).toFixed(1);
  });
  if (segment) segments.push(segment);
  return <><svg className="resource-chart" viewBox="0 0 300 48" preserveAspectRatio="none" aria-hidden="true">
    <path d="M0,46 H300 M0,24 H300 M0,2 H300" className="resource-chart-grid" />
    {segments.map((path, index) => <path d={path} key={index} className="resource-chart-line" />)}</svg>
    <span className="subtle" aria-label={label + ' recent average and peak'}>Average {readings.length ? percent(readings.reduce((sum, value) => sum + value, 0) / readings.length) : '—'} · Peak {readings.length ? percent(Math.max(...readings)) : '—'}</span></>;
}

function ResourceUse({ panelRef, metrics, enabled, busy, onToggle }: { panelRef: Ref<HTMLDivElement>; metrics: SystemStatus; enabled: boolean; busy: boolean; onToggle: () => void }) {
  const history = metrics.history || [];
  const ramPercent = ratio(metrics.memoryUsedBytes, metrics.memoryTotalBytes), vramPercent = ratio(metrics.vramUsedBytes, metrics.vramTotalBytes);
  return <Card className="workspace-resources" title="Resource use" actions={<Button active={enabled}
    aria-label="Resource monitoring" aria-pressed={enabled} busy={busy} onClick={onToggle}><Icon name="power" size={16} />{enabled ? 'On' : 'Off'}</Button>}>
    {!enabled ? <p className="subtle">Monitoring is off. Resource polling and GPU counters are stopped.</p> : <div ref={panelRef}>
      <div className="resource-status"><span>Whole PC</span><span className="subtle">{metrics.sampledAtUtc
        ? 'Updated ' + new Date(metrics.sampledAtUtc).toLocaleTimeString() + ' · 1-second sampling · ' + history.length + '/60 recent samples'
        : metrics.error ? 'Counters unavailable' : 'Waiting for the first sample…'}</span></div>
      {metrics.error && <Notice tone="warning">{metrics.error}</Notice>}
      <MetricGrid columns={4}>
        <MetricTile className="resource-tile" label="CPU" value={percent(metrics.cpuPercent)}
          detail={metrics.logicalProcessors ? metrics.logicalProcessors + ' logical processors' : 'Total processor usage'}>
          <UsageChart label="CPU" values={history.map(sample => sample.cpuPercent)} />
        </MetricTile>
        <MetricTile className="resource-tile" label="System RAM" value={bytes(metrics.memoryUsedBytes)}
          detail={`of ${bytes(metrics.memoryTotalBytes)} · ${percent(ramPercent)}`}>
          {ramPercent !== null && <Meter value={ramPercent} label="System RAM used" />}
          <span className="subtle">Available {valid(metrics.memoryTotalBytes) && valid(metrics.memoryUsedBytes) ? bytes(Math.max(0, metrics.memoryTotalBytes - metrics.memoryUsedBytes)) : '—'}</span>
        </MetricTile>
        <MetricTile className="resource-tile" label="GPU" value={percent(metrics.gpuPercent)}
          detail={metrics.gpuName || 'GPU information unavailable'}>
          <UsageChart label="GPU" values={history.map(sample => sample.gpuPercent)} />
        </MetricTile>
        <MetricTile className="resource-tile" label="GPU Memory" value={bytes(metrics.vramUsedBytes)}
          detail={`of ${bytes(metrics.vramTotalBytes)} · ${percent(vramPercent)}`}>
          {vramPercent !== null && <Meter value={vramPercent} label="Video memory used" />}
          <span className="subtle">{valid(metrics.vramTotalBytes) ? 'Selected GPU' : 'Dedicated capacity not reported'}</span>
        </MetricTile>
      </MetricGrid>
      <div className="resource-host"><div className="resource-status"><strong>Studio host process</strong></div>
        <dl className="resource-host-values"><div><dt>CPU · share of PC</dt><dd>{percent(metrics.appCpuPercent)}</dd></div>
          <div><dt>RAM in use</dt><dd>{bytes(metrics.appMemoryBytes)}</dd></div><div><dt>App memory allocated</dt><dd>{bytes(metrics.appPrivateBytes)}</dd></div>
          <div><dt>Threads (every 10 s)</dt><dd>{metrics.appThreadCount ?? '—'}</dd></div></dl></div>
    </div>}
  </Card>;
}
