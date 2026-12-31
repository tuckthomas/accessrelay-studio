import { useState } from 'react';
import { Card, Checkbox, Toggle, type PageProps } from '../../ui';

const groups = [
  { title: 'Network', fields: [
    ['roundTrip', 'Round-trip time', 'RTT ', '18.0', ' ms', '888.8'],
    ['jitter', 'Jitter', 'Jitter ', '1.2', ' ms', '888.8'],
    ['packetLoss', 'Packet loss (%)', 'Loss ', '0.10', '%', '888.88'],
    ['packetsLost', 'Packets lost', 'Lost ', '12', ' packets', '88888'],
    ['jitterBuffer', 'Jitter buffer', 'Buffer ', '8.0', ' ms', '888.8'],
  ] },
  { title: 'Video stream', fields: [
    ['resolution', 'Resolution', '', '1920×1080', '', '8888×8888'],
    ['fps', 'Frame rate', '', '60.0', ' FPS', '888.8'],
    ['bitrate', 'Video bitrate', '', '24.5', ' Mbps', '888.8'],
    ['decode', 'Decode latency', 'Decode ', '3.2', ' ms', '888.8'],
    ['framesDropped', 'Dropped frames', 'Dropped ', '2', ' frames', '88888'],
    ['codec', 'Codec', '', 'H.264 High Profile 4.2', '', 'H.264 High Profile 8.8'],
    ['decoder', 'Decoder', '', 'D3D12 hardware', '', 'OpenH264 software'],
  ] },
] as const;

type Reading = typeof groups[number]['fields'][number][0];
type Options = Record<Reading | 'enabled', boolean>;

export function StreamOverlaySettings({ value: saved, command }: { value?: Options; command: PageProps['command'] }) {
  const [pending, setPending] = useState<Options>();
  const value = pending ?? saved;
  if (!value) return null;
  const selected = groups.flatMap(group => group.fields.map(field => field)).filter(([key]) => value[key]);
  async function change(key: keyof Options, checked: boolean) {
    if (!value) return;
    const next = { ...value, [key]: checked };
    // Keep focus on the checkbox and include earlier clicks while the host is saving.
    setPending(next);
    try { await command('streamOverlaySet', next); }
    catch { /* The shared command handler reports save errors and keeps the last snapshot. */ }
    finally { setPending(latest => latest === next ? undefined : latest); }
  }
  return <Card title="Media player statistics">
    <div className="stack" aria-busy={!!pending}>
      <Toggle label="Show network and stream statistics" checked={value.enabled}
        description="Show live readings in the top right of the Xbox Remote Play window. Changes apply immediately."
        onChange={enabled => void change('enabled', enabled)} />
      <div className="split-grid">
        {groups.map(group => <div key={group.title} role="group" aria-label={group.title}>
          <strong>{group.title}</strong>
          <div className="stream-stat-options">
            {group.fields.map(([key, label]) => <label key={key} className="check-row">
              <Checkbox checked={value[key]}
                onChange={event => void change(key, event.currentTarget.checked)} />
              {label}
            </label>)}
          </div>
        </div>)}
      </div>
      {!selected.length ? <p className="subtle">Select a statistic to display the overlay.</p> :
        value.enabled && <div className="overlay-example">
          <strong>Preview with sample readings</strong>
          <div className="overlay-viewport stream-stat-preview">
            <div className="stream-stat-strip">
              {selected.map(([key, , prefix, sample, suffix, template]) =>
                <span key={key}>{prefix}<b data-template={template}>{sample}</b>{suffix}</span>)}
            </div>
          </div>
        </div>}
    </div>
  </Card>;
}
