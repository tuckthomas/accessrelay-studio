import { useState } from 'react';
import { Button, Card, Disclosure, Field, Input, MetricGrid, MetricTile, Notice, StatusText, Toggle, useUnsavedChanges, type PageProps } from '../ui';

const defaults = { enabled: true, region: { left: 0.45, top: 0, width: 0.55, height: 0.22 } };
type Options = typeof defaults;

export function StreamStatistics({ profileId, saved = defaults, live, direct, locked, command }: {
  profileId?: string; saved?: Options; live: any; direct: boolean; locked: boolean; command: PageProps['command'];
}) {
  const [draft, setDraft] = useState<Options | null>(null);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const options = draft ?? saved;
  const { left, top, width, height } = options.region;
  const valid = left >= 0 && top >= 0 && width > 0 && height > 0 && left + width <= 1 && top + height <= 1;
  const dirty = !!draft && (options.enabled !== saved.enabled ||
    Object.keys(options.region).some(key => options.region[key as keyof Options['region']] !== saved.region[key as keyof Options['region']]));
  useUnsavedChanges(dirty);
  const nativeStats = live.streamTelemetry?.direct;
  const streamStats = nativeStats ?? live.streamTelemetry?.latest;

  async function save() {
    setSaving(true);
    setError('');
    try {
      await command('streamTelemetrySet', { profileId, streamTelemetry: options });
      setDraft(null);
    } catch (reason) { setError(reason instanceof Error ? reason.message : String(reason)); }
    finally { setSaving(false); }
  }

  return (
    <Card
      title="Xbox stream statistics"
      description={direct ? 'Studio reads network and decoder statistics from the active Xbox stream.' : 'Enable the statistics overlay in the Xbox app so Studio can read it during window capture.'}
    >
      <div className="stack">
        <StatusText>{live.streamTelemetry?.message || 'Statistics will appear when gameplay capture starts.'}</StatusText>
        {live.streamTelemetryReader && <StatusText>{live.streamTelemetryReader}</StatusText>}
        <MetricGrid columns={4}>
          {([
            [nativeStats?.rttSource === 'ICMP to selected LAN peer' ? 'LAN ping' : nativeStats ? 'ICE RTT' : 'Ping', nativeStats ? nativeStats.rttMs : streamStats?.pingMs, 'ms'],
            ['Jitter', streamStats?.jitterMs, 'ms'],
            ['Decode', streamStats?.decodeMs, 'ms'],
            ['Stream FPS', streamStats?.fps, 'FPS'],
          ] as const).map(([label, value, unit]) => (
            <MetricTile key={label} label={label} value={typeof value !== 'number' ? '—' : `${value.toFixed(1)} ${unit}`} />
          ))}
        </MetricGrid>
        {profileId && <Disclosure title="Monitoring settings">
          {locked && <StatusText>Stop capture before changing monitoring settings.</StatusText>}
          <Toggle label="Monitor Xbox stream statistics" checked={options.enabled} disabled={locked || saving}
            onChange={enabled => setDraft({ ...options, enabled })} />
          {!direct && <div className="form-grid">
            {(['left', 'top', 'width', 'height'] as const).map(key => (
              <Field key={key} label={`Statistics region ${key} (%)`}>
                <Input type="number" min={0} max={100} step={1} disabled={locked || saving}
                  value={Math.round(options.region[key] * 100)}
                  onChange={event => setDraft({ ...options, region: { ...options.region, [key]: Number(event.target.value) / 100 } })} />
              </Field>
            ))}
          </div>}
          {!valid && <Notice tone="warning">Keep the statistics region inside the picture with a positive width and height.</Notice>}
          {error && <Notice tone="danger">{error}</Notice>}
          {dirty && <div className="button-group">
            <Button variant="primary" disabled={locked || !valid || saving} busy={saving} onClick={() => void save()}>Save monitoring settings</Button>
            <Button disabled={saving} onClick={() => { setDraft(null); setError(''); }}>Discard changes</Button>
          </div>}
        </Disclosure>}
      </div>
    </Card>
  );
}
