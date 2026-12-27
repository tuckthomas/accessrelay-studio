import { useMemo, useState, type CSSProperties } from 'react';
import type { NotificationDelivery, NotificationOverlay, NotificationPosition, NotificationState } from '../../api';
import { builtInColors } from '../../built-in-themes';
import { useDraftSettings } from '../../hooks/useDraftSettings';
import { Button, Card, DirtyFormFooter, Field, Input, Select, SelectableCard, SelectOption, Slider, Toggle } from '../../ui';

const defaults: NotificationOverlay = {
  fontSize: 14, transparency: 0, textColor: null, backgroundColor: null, position: 'bottomCenter',
};
const positions: Record<NotificationPosition, string> = {
  topLeft: 'Top left', topCenter: 'Top center', topRight: 'Top right',
  middleLeft: 'Middle left', center: 'Center', middleRight: 'Middle right',
  bottomLeft: 'Bottom left', bottomCenter: 'Bottom center', bottomRight: 'Bottom right',
};
const anchors = Object.keys(positions) as NotificationPosition[];

function alignment(anchor: NotificationPosition): CSSProperties {
  const axis = ['start', 'center', 'end'];
  const index = anchors.indexOf(anchor);
  return { justifyContent: axis[index % 3], alignItems: axis[Math.floor(index / 3)] };
}

const hints: Record<NotificationDelivery, string> = {
  player: 'Shown over the game while Studio streams or captures it.',
  windows: 'Windows may hide these while an app is full screen. Check Do not disturb in Windows settings.',
  studioOnly: 'Shown in Studio and kept under the bell.'
};

export function NotificationSettings({ notifications, command }: { notifications: NotificationState; command: (action: string, args?: any) => Promise<any> }) {
  const [busy, setBusy] = useState(false);
  const saved = useMemo(() => ({ ...defaults, ...notifications.overlay }), [notifications.overlay]);
  const { draft, setDraft, dirty, markSaved, reset } = useDraftSettings(saved);
  const edit = (patch: Partial<NotificationOverlay>) => setDraft(value => ({ ...value, ...patch }));
  const save = async (action: string, args: object) => {
    setBusy(true);
    try {
      await command('notifications.' + action, args);
      if (action === 'overlay') markSaved(draft);
    } catch { /* The shared command handler reports host errors. */ } finally { setBusy(false); }
  };
  const text = draft.textColor ?? builtInColors.dark.ink;
  const background = draft.backgroundColor ?? builtInColors.dark['surface-elevated'];
  const sample: CSSProperties = {
    color: text, fontSize: draft.fontSize,
    backgroundColor: background + Math.round((100 - draft.transparency) * 255 / 100).toString(16).padStart(2, '0'),
  };
  return <>
    <Card title="Game overlay" description={notifications.delivery === 'player'
      ? 'Applies to notifications over streamed and captured games.'
      : 'Choose “Over the game” under Delivery to use these settings.'}>
      <div className="overlay-editor">
        <div className="stack">
          <Field label="Text size" valueText={draft.fontSize + ' px'}>
            <Slider min={14} max={36} step={1} value={draft.fontSize} disabled={busy}
              aria-valuetext={draft.fontSize + ' pixels'} onChange={event => edit({ fontSize: event.currentTarget.valueAsNumber })} />
          </Field>
          <div className="overlay-colors">
            <Field label="Text color" valueText={text.toUpperCase()}>
              <Input type="color" value={text} disabled={busy} onChange={event => edit({ textColor: event.currentTarget.value })} />
            </Field>
            <Field label="Background color" valueText={background.toUpperCase()}>
              <Input type="color" value={background} disabled={busy} onChange={event => edit({ backgroundColor: event.currentTarget.value })} />
            </Field>
          </div>
          <Field label="Background transparency" valueText={draft.transparency + '%'} hint="At 100%, only the text appears.">
            <Slider min={0} max={100} step={1} value={draft.transparency} disabled={busy}
              aria-valuetext={draft.transparency + '% transparent'} onChange={event => edit({ transparency: event.currentTarget.valueAsNumber })} />
          </Field>
          <div className="overlay-placement">
            <div><strong>Position</strong><div className="subtle">{positions[draft.position]}</div></div>
            <div role="group" aria-label="Notification position" className="overlay-anchors">
              {anchors.map(anchor => <SelectableCard key={anchor} disabled={busy} selected={draft.position === anchor}
                aria-pressed={draft.position === anchor} aria-label={positions[anchor]} title={positions[anchor]}
                style={alignment(anchor)} onClick={() => edit({ position: anchor })}>
                <span aria-hidden="true" />
              </SelectableCard>)}
            </div>
          </div>
        </div>
        <div className="overlay-example">
          <strong>Live preview</strong>
          <div className="overlay-viewport" style={alignment(draft.position)}>
            <span className="overlay-sample" style={sample}>Recording saved</span>
          </div>
        </div>
      </div>
      <DirtyFormFooter dirty={dirty} busy={busy} saveLabel="Save overlay" onSave={() => void save('overlay', draft)} onDiscard={reset}
        extraActions={<Button disabled={busy} onClick={() => setDraft(defaults)}>Restore defaults</Button>} />
    </Card>
    <Card title="Delivery" description="Choose how Studio and your add-ons reach you while you play.">
      <div className="stack">
        <Field label="Show notifications" hint={hints[notifications.delivery]}>
          <Select value={notifications.delivery} disabled={busy} onValueChange={delivery => void save('delivery', { delivery })}>
            <SelectOption value="player">Over the game</SelectOption>
            <SelectOption value="windows">As Windows notifications</SelectOption>
            <SelectOption value="studioOnly">Only in Studio</SelectOption>
          </Select>
        </Field>
        {notifications.sources.map(source => <Toggle key={source.id} label={`Pop-ups from ${source.name}`}
          description="When off, messages from this source stay under the bell." checked={!source.muted} disabled={busy}
          onChange={shown => void save('mute', { source: source.id, muted: !shown })} />)}
      </div>
    </Card>
  </>;
}
