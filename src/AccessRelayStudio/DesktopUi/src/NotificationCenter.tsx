import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { desktop } from './api';
import type { NotificationState, NotificationTone } from './api';
import { Button, EmptyState, Icon, Toast } from './ui';

/** Something that stays true until the user acts, such as a waiting update. It leaves the list by itself. */
export type StandingNotice = { id: string; message: string; tone?: NotificationTone; hideToast?: boolean; busy?: boolean;
  action: { label: string; primary?: boolean; run: () => void } | null };
type Entry = { id: string; source: string; sourceName: string; tone: NotificationTone; title?: string | null; message: string; atUtc?: string;
  read: boolean; standing: boolean; hideToast?: boolean; busy?: boolean; action?: StandingNotice['action'] };

const empty: NotificationState = { items: [], sources: [], delivery: 'player' };
const maximumToasts = 3, toastMs = 10_000;
const send = (action: string, args: object = {}) => { void desktop.command('app.notifications.' + action, args).catch(() => {}); };
/** Keep an error that is already on screen, so it can be read again later. */
export const recordError = (message: string) => send('post', { tone: 'danger', message, quiet: true });
/** Post a notification to Studio's global notification center and pop-up toast queue. */
export const postNotification = (
  message: string,
  options: { tone?: NotificationTone; title?: string; key?: string; quiet?: boolean } = {},
) => send('post', {
  tone: options.tone ?? 'info',
  message,
  ...(options.title ? { title: options.title } : {}),
  ...(options.key ? { key: options.key } : {}),
  ...(options.quiet ? { quiet: true } : {}),
});

const add = (id: string) => (ids: ReadonlySet<string>) => new Set(ids).add(id);
const none: ReadonlySet<string> = new Set();

export function useNotifications(ready: boolean, standing: StandingNotice[], openAddOn: (source: string) => void) {
  const [state, setState] = useState(empty);
  const [toastIds, setToastIds] = useState<string[]>([]);
  const [read, setRead] = useState(none), [hidden, setHidden] = useState(none), [removed, setRemoved] = useState(none);
  const known = useRef<Set<string> | null>(null);
  useEffect(() => {
    if (!ready) return;
    let current = true;
    const receive = (next: NotificationState | null | undefined) => {
      if (!current || !next || !Array.isArray(next.items)) return;
      // Whatever arrived before this window opened is waiting under the bell. Only new messages pop up.
      const before = known.current;
      known.current = new Set(next.items.map(item => item.id));
      if (before) {
        const added = next.items.filter(item => !before.has(item.id) && !item.quiet && !item.read).map(item => item.id);
        if (added.length) setToastIds(ids => [...added, ...ids].slice(0, maximumToasts));
      }
      setState({ ...empty, ...next });
    };
    const unsubscribe = desktop.subscribe(message => { if (message.type === 'notifications') receive(message.notifications); });
    desktop.command('app.notifications.load').then(receive).catch(() => {});
    return () => { current = false; unsubscribe(); };
  }, [ready]);

  const entries = useMemo<Entry[]>(() => [
    ...standing.filter(item => !removed.has(item.id)).map(item => ({ ...item, source: 'studio', sourceName: 'Studio', tone: item.tone ?? 'info',
      read: read.has(item.id), standing: true })),
    ...state.items.map(item => ({ ...item, standing: false,
      action: item.offersPage ? { label: 'Open ' + item.sourceName, run: () => openAddOn(item.source) } : null }))
  ], [standing, state.items, read, removed, openAddOn]);
  const toasts = entries.filter(item => item.standing ? !item.hideToast && !hidden.has(item.id) : toastIds.includes(item.id) && !item.read);

  const hideToast = useCallback((id: string) => { setToastIds(ids => ids.filter(item => item !== id)); setHidden(add(id)); }, []);
  const markRead = useCallback((entry: Entry) => {
    if (entry.standing) setRead(add(entry.id)); else send('read', { id: entry.id });
  }, []);
  const markAllRead = () => {
    setToastIds(ids => ids.length ? [] : ids);
    const ids = standing.map(item => item.id);
    if (ids.some(id => !read.has(id))) setRead(current => new Set([...current, ...ids]));
    if (ids.some(id => !hidden.has(id))) setHidden(current => new Set([...current, ...ids]));
    if (state.items.some(item => !item.read)) send('read');
  };
  const remove = (entry: Entry) => {
    if (entry.standing) setRemoved(add(entry.id)); else send('dismiss', { id: entry.id });
  };
  const clear = () => { setRemoved(current => new Set([...current, ...standing.map(item => item.id)])); if (state.items.length) send('clear'); };
  return { state, entries, toasts, unread: entries.filter(item => !item.read).length, hideToast, markRead, markAllRead, remove, clear };
}
type Notifications = ReturnType<typeof useNotifications>;

function ActionButton({ entry, onRun }: { entry: Entry; onRun?: () => void }) {
  if (!entry.action) return null;
  const { label, primary, run } = entry.action;
  return <Button variant={primary ? 'primary' : 'secondary'} busy={entry.busy} onClick={() => { onRun?.(); run(); }}>{label}</Button>;
}

function TimedToast({ entry, onHide, onRead }: { entry: Entry; onHide: (id: string) => void; onRead: (entry: Entry) => void }) {
  const [held, setHeld] = useState(false);
  const stays = held || entry.busy || entry.tone === 'danger';
  useEffect(() => {
    if (stays) return;
    const timer = window.setTimeout(() => onHide(entry.id), toastMs);
    return () => window.clearTimeout(timer);
  }, [stays, entry.id, onHide]);
  return <div onMouseEnter={() => setHeld(true)} onMouseLeave={() => setHeld(false)} onFocus={() => setHeld(true)} onBlur={() => setHeld(false)}>
    <Toast title={entry.title ?? (entry.source === 'studio' ? undefined : entry.sourceName)} message={entry.message} tone={entry.tone} dismissLabel="Dismiss notification"
      action={<ActionButton entry={entry} onRun={() => onRead(entry)} />} onDismiss={() => { onRead(entry); onHide(entry.id); }} />
  </div>;
}

/** Every pop-up in Studio. `error` is the last failed action, shown even if the notification service is unavailable. */
export function NotificationToasts({ notifications, error, onDismissError }: { notifications: Notifications; error: string; onDismissError: () => void }) {
  if (!error && notifications.toasts.length === 0) return null;
  return <div className="toast">
    {notifications.toasts.slice(0, maximumToasts).map(entry =>
      <TimedToast key={entry.id} entry={entry} onHide={notifications.hideToast} onRead={notifications.markRead} />)}
    {error && <Toast message={error} tone="danger" onDismiss={onDismissError} />}
  </div>;
}

function age(atUtc: string) {
  const minutes = Math.floor((Date.now() - Date.parse(atUtc)) / 60_000);
  if (!(minutes >= 1)) return 'Just now';
  if (minutes < 60) return `${minutes} min ago`;
  if (minutes < 24 * 60) return `${Math.floor(minutes / 60)} hr ago`;
  return new Date(atUtc).toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
}

export function NotificationCenter({ notifications, openSettings }: { notifications: Notifications; openSettings: () => void }) {
  const [open, setOpen] = useState(false);
  const root = useRef<HTMLDivElement>(null), panel = useRef<HTMLDivElement>(null);
  const { entries, unread } = notifications;
  // Whatever was unread keeps its highlight until the panel closes.
  const [fresh, setFresh] = useState(none);
  const show = () => {
    setFresh(new Set(entries.filter(item => !item.read).map(item => item.id)));
    setOpen(true);
  };
  const close = (restoreFocus = true) => { setOpen(false); if (restoreFocus) root.current?.querySelector<HTMLButtonElement>('.notification-trigger')?.focus(); };
  // Runs again only for a message that arrives while the panel is open.
  useEffect(() => { if (open && unread > 0) notifications.markAllRead(); }, [open, unread]);
  useEffect(() => {
    if (!open) return;
    panel.current?.focus();
    const outside = (event: PointerEvent) => { if (!root.current?.contains(event.target as Node)) setOpen(false); };
    document.addEventListener('pointerdown', outside, true);
    return () => document.removeEventListener('pointerdown', outside, true);
  }, [open]);
  const label = unread ? `Notifications, ${unread} unread` : 'Notifications';
  return <div className="notification-center" ref={root} onKeyDown={event => { if (open && event.key === 'Escape') { event.stopPropagation(); close(); } }}>
    <Button variant="ghost" className="icon-button notification-trigger" aria-label={label} title={label}
      aria-haspopup="dialog" aria-expanded={open} onClick={() => { if (open) close(); else show(); }}>
      <Icon name="bell" size={18} />
      {unread > 0 && <span className="notification-count" aria-hidden="true">{unread > 9 ? '9+' : unread}</span>}
    </Button>
    {open && <div className="notification-panel" role="dialog" aria-label="Notifications" tabIndex={-1} ref={panel}>
      <div className="notification-panel-heading"><h2>Notifications</h2>
        {entries.length > 0 && <Button variant="ghost" onClick={() => { notifications.clear(); panel.current?.focus(); }}>Clear all</Button>}</div>
      {entries.length === 0 ? <EmptyState icon="bell" title="No notifications" description="Messages from Studio and your add-ons appear here." />
        : <ul className="notification-list">{entries.map(entry =>
          <li key={entry.id} className={`notification-item tone-${entry.tone}${fresh.has(entry.id) ? ' unread' : ''}`}>
            <Icon name={entry.tone === 'success' ? 'check' : 'info'} size={19} />
            <div className="notification-body">
              {entry.title && <strong>{entry.title}</strong>}
              <span>{entry.message}</span>
              <small>{entry.sourceName}{entry.atUtc && ` · ${age(entry.atUtc)}`}</small>
              <ActionButton entry={entry} onRun={() => { if (!entry.busy) close(false); }} />
            </div>
            <Button variant="dismiss" className="icon-button" aria-label={`Remove notification: ${entry.title || entry.message}`}
              onClick={() => { notifications.remove(entry); panel.current?.focus(); }}><Icon name="x" size={16} /></Button>
          </li>)}</ul>}
      <div className="notification-panel-footer"><Button variant="ghost" onClick={() => { close(false); openSettings(); }}><Icon name="settings" size={17} />Notification settings</Button></div>
    </div>}
  </div>;
}
