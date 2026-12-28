import { Button, Checkbox, Field, Icon, MetricGrid, MetricTile, Notice, Select, SelectOption, StatusText } from '../ui';

export function CaptureSourceControls({ xbox = {}, sources, sourceId, locked, working, busy, choose, run, refresh }: {
  xbox?: any; sources: { id: string; title: string }[]; sourceId: string; locked: boolean; working: boolean; busy: string;
  choose: (action: string, id: string) => void; run: (action: string, args?: any) => Promise<void>; refresh: () => void;
}) {
  const stats = xbox.statistics;
  const changing = working || locked || xbox.closing;
  const checking = xbox.discovering || busy === 'xboxRefresh';
  const canCancel = !!xbox.signInCode || busy === 'xboxRefresh' || busy === 'xboxConnect';
  const cancel = canCancel ? <Button variant="ghost" className="console-cancel"
    onClick={() => void run('xboxCancel')}>Cancel</Button> : null;
  const value = (n: number | undefined | null, unit: string) => typeof n === 'number' ? n.toFixed(1) + unit : '—';
  const loss = stats?.packetLossPercent;
  const lossText = typeof loss !== 'number' ? '-' : loss > 0 && loss < 0.01 ? '<0.01%' : loss.toFixed(2) + '%';
  return <div className="stack-sm">
    <div className="row remote-play-source">
      <Field label="Capture source">
        <Select value={xbox.direct ? 'xbox' : sourceId} disabled={working || locked}
          onFocus={refresh} onValueChange={id => choose(id === 'xbox' ? 'captureMode' : 'sourceSelect', id)}>
          <SelectOption value="">Choose a source</SelectOption>
          <SelectOption value="xbox">Direct Xbox Remote Play</SelectOption>
          {sources.map(source => <SelectOption key={source.id} value={source.id}>{source.title}</SelectOption>)}
        </Select>
      </Field>
      <Button variant="ghost" className="icon-button" aria-label="Refresh capture windows" title="Refresh capture windows" disabled={locked || working} onClick={() => void run('sourceRefresh')}>
        <Icon name="refresh" size={18} />
      </Button>
    </div>
    {!xbox.direct && sourceId && (
      <label className="check-row" title="Shows the add-on menu, boundary boxes, pose overlay and notifications while capture is on">
        <Checkbox checked={!!xbox.windowOverlays} disabled={busy === 'windowOverlaysSet'}
          onChange={event => void run('windowOverlaysSet', { enabled: event.target.checked })} />
        Show player overlays on this window
      </label>
    )}
    {xbox.direct && (
      <div className="row remote-play-source">
        {xbox.signedIn ? <>
          <Field label="Xbox console" className="remote-console" valueText={cancel}>
            <Select value={xbox.consoles?.length ? xbox.consoleId ?? '' : ''} aria-busy={!!checking}
              disabled={changing || xbox.connected || !xbox.consoles?.length}
              onValueChange={id => choose('xboxConsole', id)}>
              <SelectOption value="" disabled>{checking ? 'Checking consoles…' : 'Choose a console'}</SelectOption>
              {(xbox.consoles ?? []).map((s: any) => <SelectOption key={s.id} value={s.id}>{s.name} · {s.powerState}</SelectOption>)}
            </Select>
          </Field>
          <Button disabled={changing || xbox.connected || xbox.discovering} onClick={() => void run('xboxRefresh')}
            title={xbox.lastDiscovery ? `Consoles last checked ${xbox.lastDiscovery}.` : undefined}>Refresh consoles</Button>
          <Button active={!!xbox.connected} aria-pressed={undefined} disabled={changing || (!xbox.connected && (xbox.discovering || !xbox.consoleId))}
            onClick={() => void run(xbox.connected ? 'xboxDisconnect' : 'xboxConnect')}>
            {xbox.connected ? 'Disconnect Xbox' : 'Connect Xbox'}
          </Button>
          <Button disabled={changing} onClick={() => void run('xboxSignOut')}>Sign out</Button>
        </> : (
          <Button variant="primary" disabled={working || locked} onClick={() => void run('xboxSignIn')}>Sign in to Xbox</Button>
        )}
        {!xbox.signedIn && cancel}
      </div>
    )}
    {xbox.direct && xbox.connected && (
      <div className="row">
        <Button onClick={() => void run('xboxShowPlayer')} disabled={working}>Show Xbox player</Button>
        <Button active={!!xbox.controllerConnected} aria-pressed={undefined} disabled={working}
          onClick={() => void run(xbox.controllerConnected ? 'xboxControllerDisconnect' : 'connectOutput')}>
          {xbox.controllerConnected ? 'Disconnect controller' : 'Connect controller'}
        </Button>
        <span className="sr-only" role="status">Xbox controller output is {xbox.controllerConnected ? 'on' : 'off'}.</span>
      </div>
    )}
    {xbox.direct && xbox.signInCode && <Notice>Enter <strong>{xbox.signInCode}</strong> at {xbox.verificationPage} in your browser.</Notice>}
    {xbox.direct && xbox.signedIn && <span className="sr-only" role="status">
      {checking ? 'Looking for Xbox consoles.' : xbox.consoleId ? 'Xbox console selected.' : ''}
    </span>}
    {xbox.direct && !checking && xbox.message && <StatusText live>{xbox.message}</StatusText>}
    {xbox.direct && xbox.connected && stats && (
      <MetricGrid columns={4}>
        <MetricTile label="Resolution" value={`${stats.width} × ${stats.height}`} detail={stats.colorConversion ? `${stats.colorConversion} conversion` : undefined} />
        <MetricTile label="Stream FPS" value={value(stats.decodedFps, ' FPS')} detail={`Decode ${value(stats.decodeMs, ' ms')}`} />
        <MetricTile label={stats.rttSource === 'ICMP to selected LAN peer' ? 'LAN ping' : 'ICE RTT'} value={value(stats.rttMs, ' ms')} detail={`Jitter ${value(stats.jitterMs, ' ms')}`} />
        <MetricTile label="Packet loss" value={lossText}
          detail={typeof stats.recentLost === 'number' ? `${stats.recentLost} lost in last interval` : undefined} />
      </MetricGrid>
    )}
  </div>;
}
