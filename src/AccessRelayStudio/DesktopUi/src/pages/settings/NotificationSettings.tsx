import { useState } from 'react';
import type { NotificationDelivery, NotificationState } from '../../api';
import { Card, Field, Select, SelectOption, Toggle } from '../../ui';

const hints: Record<NotificationDelivery, string> = {
  player: 'Shown over the game while Studio streams or captures it.',
  windows: 'Windows may hide these while an app is full screen. Check Do not disturb in Windows settings.',
  studioOnly: 'Shown in Studio and kept under the bell.'
};

export function NotificationSettings({ notifications, command }: { notifications: NotificationState; command: (action: string, args?: any) => Promise<any> }) {
  const [busy, setBusy] = useState(false);
  const save = async (action: string, args: object) => {
    setBusy(true);
    try { await command('notifications.' + action, args); } catch { /* The shared command handler reports host errors. */ } finally { setBusy(false); }
  };
  return <Card title="Notifications" description="Choose how Studio and your add-ons reach you while you play. Everything is also kept under the bell.">
    <div className="stack">
      <Field label="Show notifications" hint={hints[notifications.delivery]}>
        <Select value={notifications.delivery} disabled={busy} onValueChange={delivery => void save('delivery', { delivery })}>
          <SelectOption value="player">Over the game</SelectOption>
          <SelectOption value="windows">As Windows notifications</SelectOption>
          <SelectOption value="studioOnly">Only in Studio</SelectOption>
        </Select>
      </Field>
      {notifications.sources.map(source => <Toggle key={source.id} label={`Pop-ups from ${source.name}`}
        description="When off, its messages are only kept under the bell." checked={!source.muted} disabled={busy}
        onChange={shown => void save('mute', { source: source.id, muted: !shown })} />)}
    </div>
  </Card>;
}
