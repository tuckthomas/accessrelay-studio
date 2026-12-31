import { cloneElement, isValidElement, useContext, useEffect, useId, useRef, useState } from 'react';
import type { ButtonHTMLAttributes, ReactNode } from 'react';
import * as DropdownMenu from '@radix-ui/react-dropdown-menu';
import { Input, Slider, Checkbox, Textarea, Select, SelectOption, SelectGroup, RangeHandle } from './components/ui/form-controls';
export { Input, Slider, Checkbox, Textarea, Select, SelectOption, SelectGroup, RangeHandle };
import { AnnouncementContext, LiveAnnouncements } from './announcements';
import {
  Activity, ArrowDown, ArrowLeft, ArrowRight, ArrowUpRight, AudioLines, Bell, BookOpen, Camera, Captions, Check,
  ChevronDown, ChevronLeft, ChevronRight, Circle, CircleHelp, CirclePause, CirclePlay, CircleUserRound, Copy,
  Download, Eye, FileCode2, FilePlus2, FolderOpen, Gamepad2, Gauge, Headphones,
  Info, LayoutDashboard, LibraryBig, List, LoaderCircle, Mic, Monitor, MonitorPlay, Moon, MoreHorizontal, Palette, Pencil, Plus,
  Power, Puzzle, Radio, RefreshCw, Save, Search, Settings2, ShieldCheck, SlidersHorizontal, Square,
  Sun, Trash2, Undo2, Upload, Volume2, VolumeX, Waves, X, Zap, ShoppingBag
} from 'lucide-react';

export interface PageProps { state: any; status: any; command: (action: string, args?: any, files?: File[]) => Promise<any> }
const unsavedDrafts = new Set<symbol>();
const openModals = new Set<HTMLDialogElement>();
const modalOpeners = new WeakMap<Element, HTMLElement>();
export function activeModal() { return [...openModals].at(-1) ?? null; }
let originalBodyOverflow = '';
function syncModalAnnouncements() {
  const active = [...openModals].at(-1);
  // Explicitly hide inactive live regions as well as relying on native inertness,
  // so assistive technology never receives duplicate background announcements.
  document.querySelectorAll<HTMLElement>('[data-status-announcer]').forEach(region => {
    const hidden = !!active && !active.contains(region);
    region.inert = hidden;
    if (hidden) region.setAttribute('aria-hidden', 'true'); else region.removeAttribute('aria-hidden');
  });
}
const draftListeners = new Set<(dirty: boolean) => void>();
let lastDirty = false;
function publishDraftState() {
  const dirty = hasUnsavedChanges();
  if (dirty === lastDirty) return;
  lastDirty = dirty; draftListeners.forEach(listener => listener(dirty));
}
export function hasUnsavedChanges() { return unsavedDrafts.size > 0; }
export function subscribeUnsavedChanges(listener: (dirty: boolean) => void) {
  draftListeners.add(listener); listener(hasUnsavedChanges());
  return () => { draftListeners.delete(listener); };
}
export function useUnsavedChanges(dirty: boolean) {
  const token = useRef(Symbol('local-draft'));
  useEffect(() => {
    if (dirty) unsavedDrafts.add(token.current); else unsavedDrafts.delete(token.current);
    publishDraftState();
    return () => { unsavedDrafts.delete(token.current); publishDraftState(); };
  }, [dirty]);
}
// Platform marks from Simple Icons 9 (CC0).
const platformIcon = (path: string) => ({ size, className }: { size?: number; className?: string }) =>
  <svg width={size} height={size} viewBox="0 0 24 24" fill="currentColor" aria-hidden="true" className={className}><path d={path} /></svg>;
const icons: Record<string, any> = {
  xbox: platformIcon('M4.102 21.033C6.211 22.881 8.977 24 12 24c3.026 0 5.789-1.119 7.902-2.967 1.877-1.912-4.316-8.709-7.902-11.417-3.582 2.708-9.779 9.505-7.898 11.417zm11.16-14.406c2.5 2.961 7.484 10.313 6.076 12.912C23.002 17.48 24 14.861 24 12.004c0-3.34-1.365-6.362-3.57-8.536 0 0-.027-.022-.082-.042-.063-.022-.152-.045-.281-.045-.592 0-1.985.434-4.805 3.246zM3.654 3.426c-.057.02-.082.041-.086.042C1.365 5.642 0 8.664 0 12.004c0 2.854.998 5.473 2.661 7.533-1.401-2.605 3.579-9.951 6.08-12.91-2.82-2.813-4.216-3.245-4.806-3.245-.131 0-.223.021-.281.046v-.002zM12 3.551S9.055 1.828 6.755 1.746c-.903-.033-1.454.295-1.521.339C7.379.646 9.659 0 11.984 0H12c2.334 0 4.605.646 6.766 2.085-.068-.046-.615-.372-1.52-.339C14.946 1.828 12 3.545 12 3.545v.006z'),
  windows: platformIcon('M0 0h11.377v11.372H0zM12.623 0H24v11.372H12.623zM0 12.623h11.377V24H0zm12.623 0H24V24H12.623z'),
  activity: Activity, arrowDown: ArrowDown, arrowLeft: ArrowLeft, arrowRight: ArrowRight,
  arrowUpRight: ArrowUpRight, audio: AudioLines, bell: Bell, book: BookOpen, camera: Camera, captions: Captions, check: Check,
  chevronDown: ChevronDown, chevronLeft: ChevronLeft, chevronRight: ChevronRight, circle: Circle,
  help: CircleHelp, pause: CirclePause, play: CirclePlay, copy: Copy, download: Download,
  more: MoreHorizontal, eye: Eye, code: FileCode2, filePlus: FilePlus2, folder: FolderOpen,
  gamepad: Gamepad2, gauge: Gauge, headphones: Headphones, info: Info, dashboard: LayoutDashboard,
  library: LibraryBig, list: List, loader: LoaderCircle, mic: Mic, monitor: Monitor, player: MonitorPlay, moon: Moon, palette: Palette, sun: Sun, pencil: Pencil, plus: Plus,
  undo: Undo2, power: Power, plugins: Puzzle, radio: Radio, refresh: RefreshCw, save: Save, search: Search, settings: Settings2,
  shield: ShieldCheck, sliders: SlidersHorizontal, stop: Square, trash: Trash2, user: CircleUserRound, upload: Upload,
  volume: Volume2, muted: VolumeX, waves: Waves, x: X, zap: Zap, store: ShoppingBag
};
export function Icon({ name, size = 20, className = '' }: { name: string; size?: number; className?: string }) {
  const Component = icons[name] || Circle;
  return <Component size={size} strokeWidth={1.75} aria-hidden="true" className={className} />;
}
export function DeleteIcon({ label, tooltip, disabled, onActivate }: {
  label: string; tooltip: string; disabled?: boolean; onActivate: () => void;
}) {
  return <Trash2 className="delete-icon" size={20} role="button" tabIndex={disabled ? -1 : 0}
    aria-label={label} aria-disabled={!!disabled}
    onClick={() => { if (!disabled) onActivate(); }}
    onKeyDown={event => {
      if (event.key !== 'Enter' && event.key !== ' ') return;
      event.preventDefault();
      if (!disabled && !event.repeat) onActivate();
    }}>
    <title>{tooltip}</title>
  </Trash2>;
}

export function Button({ variant = 'secondary', busy = false, active, children, className = '', disabled, ...props }:
  ButtonHTMLAttributes<HTMLButtonElement> & { variant?: 'primary' | 'secondary' | 'ghost' | 'dismiss' | 'danger'; busy?: boolean; active?: boolean }) {
  const pressed = 'aria-pressed' in props ? props['aria-pressed'] : active;
  return <button type="button" {...props} data-slot="button" data-state={active === undefined ? undefined : active ? 'on' : 'off'}
    aria-pressed={pressed} className={('button button-' + variant + ' ' + className).trim()}
    disabled={disabled || busy} aria-busy={busy || undefined}>{busy ? <Icon name="loader" size={17} className="spin" />
      : active !== undefined && <span className="button-light" aria-hidden="true" />}{children}</button>;
}
export function NavItem({ label, icon, active, collapsed, onClick }: {
  label: string; icon: string; active: boolean; collapsed: boolean; onClick: () => void;
}) {
  return <button type="button" data-slot="nav-item" className={'button nav-item' + (active ? ' active' : '')} onClick={onClick}
    aria-label={label} aria-current={active ? 'page' : undefined} title={collapsed ? label : undefined}>
    <span className="button-light" aria-hidden="true" /><Icon name={icon} size={21} /><span>{label}</span>
  </button>;
}
export function SelectableCard({ selected = false, disabled = false, role, className = '', onClick, children, ...props }:
  ButtonHTMLAttributes<HTMLButtonElement> & { selected?: boolean; role?: 'radio' }) {
  const stateProps = role === 'radio'
    ? { role: 'radio' as const, 'aria-checked': props['aria-checked'] ?? selected }
    : { 'aria-pressed': props['aria-pressed'] };
  return <button type="button" {...props} {...stateProps} data-slot="selectable-card"
    className={('ui-selectable-card ' + (selected ? 'selected ' : '') + className).trim()}
    disabled={disabled} onClick={onClick}>{children}</button>;
}
export function ListRow({ selected = false, disabled = false, icon, trailing, className = '', onClick, children, ...props }:
  ButtonHTMLAttributes<HTMLButtonElement> & { selected?: boolean; icon?: string; trailing?: ReactNode }) {
  return <button type="button" {...props} data-slot="list-row" aria-current={selected ? 'true' : undefined}
    className={('ui-list-row ' + (selected ? 'selected ' : '') + className).trim()}
    disabled={disabled} onClick={onClick}>
    {icon && <Icon name={icon} size={18} />}
    <span className="ui-list-row-label">{children}</span>
    {selected ? <Icon name="check" size={16} /> : trailing}
  </button>;
}
export function Disclosure({ title, meta, defaultOpen = false, open, onToggle, className = '', children }: {
  title: ReactNode; meta?: ReactNode; defaultOpen?: boolean; open?: boolean; onToggle?: (open: boolean) => void; className?: string; children: ReactNode;
}) {
  return <details className={('ui-disclosure ' + className).trim()}
    {...(open !== undefined ? { open } : defaultOpen ? { open: true } : {})}
    onToggle={onToggle ? event => onToggle((event.currentTarget as HTMLDetailsElement).open) : undefined}>
    <summary className="ui-disclosure-summary">
      <Icon name="chevronRight" size={16} className="ui-disclosure-chevron" />
      <span className="ui-disclosure-title">{title}</span>
      {meta && <span className="ui-disclosure-meta">{meta}</span>}
    </summary>
    <div className="ui-disclosure-body">{children}</div>
  </details>;
}
export function ActionMenu({ label, children, trigger: content, heading, triggerClassName = '' }: {
  label: string; children: ReactNode; trigger?: ReactNode; heading?: ReactNode; triggerClassName?: string;
}) {
  const trigger = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const [container, setContainer] = useState<HTMLDialogElement | undefined>();
  const [boundary, setBoundary] = useState<Element | null>(null);
  const changeOpen = (next: boolean) => {
    if (next) {
      setContainer(trigger.current?.closest('dialog') ?? undefined);
      setBoundary(trigger.current?.closest('.modal, .app-main') ?? null);
    }
    setOpen(next);
  };
  return <DropdownMenu.Root modal={false} open={open} onOpenChange={changeOpen}>
    <DropdownMenu.Trigger ref={trigger} className={('button button-ghost icon-button action-menu-trigger ' + triggerClassName).trim()} aria-label={label} title={content ? label : undefined}
      // A switch or accessibility Invoke can supply a click without a preceding pointer or key event.
      onClick={event => { if (event.detail === 0 && !open) changeOpen(true); }}>
      {content ?? <Icon name="more" />}
    </DropdownMenu.Trigger>
    <DropdownMenu.Portal container={container}><DropdownMenu.Content className="action-menu-content" aria-label={label}
      align="end" sideOffset={6} collisionPadding={10} collisionBoundary={boundary} avoidCollisions hideWhenDetached loop
      onCloseAutoFocus={event => {
        // An action may open a dialog. Let that dialog own focus instead of returning
        // to the menu button behind it; Escape still returns focus to the trigger.
        const dialogs = document.querySelectorAll('[role="dialog"][aria-modal="true"]');
        const dialog = dialogs[dialogs.length - 1];
        if (dialog && trigger.current && !dialog.contains(trigger.current)) {
          modalOpeners.set(dialog, trigger.current);
          event.preventDefault();
        }
      }}>
        {heading && <DropdownMenu.Label className="action-menu-heading">{heading}</DropdownMenu.Label>}
        {children}
        {open && document.querySelector('.scan-toolbar') &&
          <DropdownMenu.Item className="action-menu-item" onSelect={() => changeOpen(false)}>Close menu</DropdownMenu.Item>}
      </DropdownMenu.Content></DropdownMenu.Portal>
  </DropdownMenu.Root>;
}
export function ActionMenuItem({ children, disabled, onSelect }: { children: ReactNode; disabled?: boolean; onSelect: () => void }) {
  return <DropdownMenu.Item className="action-menu-item" disabled={disabled} onSelect={onSelect}>{children}</DropdownMenu.Item>;
}
export function Card({ title, description, actions, children, className = '' }:
  { title?: ReactNode; description?: ReactNode; actions?: ReactNode; children?: ReactNode; className?: string }) {
  return <section className={('card ' + className).trim()}>
    {(title || description || actions) && <div className="card-heading"><div>{title && <h2>{title}</h2>}
      {description && <p className="subtle">{description}</p>}</div>{actions}</div>}{children}
  </section>;
}
/** One thing in Marketplace or Add-ons: a game, add-on, script, controller pack or voice model. */
export function MarketplaceCard({ title, icon, cover, corner, badge, actions, children, ...details }: {
  title: string; icon?: string; cover?: ReactNode; corner?: ReactNode; badge?: ReactNode; actions?: ReactNode; children?: ReactNode;
} & Omit<Parameters<typeof MarketplaceDetails>[0], 'title' | 'actions'>) {
  return <Card className="marketplace-card">
    {cover && <div className="marketplace-card-cover">{cover}
      {corner && <div className="marketplace-card-corner">{corner}</div>}
    </div>}
    <div className="marketplace-card-body">
      <div className="marketplace-card-head">
        {icon && <Icon name={icon} size={20} />}
        <h3>{title}</h3>
        {(!corner || cover) && badge}
        {!cover && corner}
      </div>
      {!cover && corner && badge && <div>{badge}</div>}
      {children ?? <MarketplaceDetails {...details} />}
      {actions && <div className="marketplace-card-actions">{actions}</div>}
    </div>
  </Card>;
}
/** The text of a Marketplace card. A card that holds several packages uses one for each. */
export function MarketplaceDetails({ title, description, meta, source, status, actions }: {
  title?: string; description?: ReactNode; meta?: ReactNode; source?: { label?: string; open: () => void }; status?: ReactNode; actions?: ReactNode;
}) {
  return <div className="marketplace-card-details">
    {title && <h4>{title}</h4>}
    {description && <p className="subtle marketplace-card-description">{description}</p>}
    {(meta || source) && <div className="marketplace-card-meta">
      <span className="subtle">{meta}</span>
      {source && <Button variant="ghost" className="marketplace-card-source" aria-label={source.label} onClick={source.open}>
        Source<Icon name="arrowUpRight" size={15} /></Button>}
    </div>}
    {status}
    {actions}
  </div>;
}
function InfoTip({ info, title }: { info: ReactNode; title?: string }) {
  const [open, setOpen] = useState(false);
  const tipId = useId();
  return <span className="info-tip" onMouseEnter={() => setOpen(true)} onMouseLeave={() => setOpen(false)}>
    <button type="button" className="info-tip-trigger" aria-label={title ? `About ${title}` : 'More information'}
      aria-describedby={open ? tipId : undefined} aria-expanded={open}
      onFocus={() => setOpen(true)} onBlur={() => setOpen(false)}
      onClick={() => setOpen(value => !value)}
      onKeyDown={event => { if (event.key === 'Escape') setOpen(false); }}>
      <Icon name="info" size={16} />
    </button>
    {open && <span id={tipId} role="tooltip" className="info-tip-popover">{info}</span>}
  </span>;
}

export function Field({ label, valueText, hint, info, children, className = '' }: {
  label: ReactNode; valueText?: ReactNode; hint?: ReactNode; info?: ReactNode; children: ReactNode; className?: string;
}) {
  const id = useId(), wrapper = useRef<HTMLDivElement>(null);
  const direct = isValidElement(children) && ((typeof children.type === 'string' && ['input', 'select', 'textarea'].includes(children.type))
    || [Input, Slider, Checkbox, Textarea, Select].includes(children.type as any));
  const inputId = direct ? ((children.props as any).id || id) : id;
  useEffect(() => {
    if (direct) return;
    const input = wrapper.current?.querySelector<HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement>('[data-slot="select-trigger"],input:not([type="hidden"]),select,textarea');
    const fieldLabel = wrapper.current?.querySelector<HTMLLabelElement>('label');
    if (!input || !fieldLabel) return;
    if (!input.id) input.id = id + '-input';
    fieldLabel.htmlFor = input.id;
    if (hint && !input.hasAttribute('aria-describedby')) input.setAttribute('aria-describedby', id + '-hint');
  }, [children, direct, hint, id]);
  const hasHeaderExtras = Boolean(info || valueText !== undefined);
  return <div className={('field ' + className).trim()} ref={wrapper}>
    {hasHeaderExtras
      ? <div className="field-label-row">
          <div className="field-label-main">
            <label id={id + '-label'} htmlFor={inputId}>{label}</label>
            {info && <InfoTip info={info} title={typeof label === 'string' ? label : undefined} />}
          </div>
          {valueText !== undefined && <span className="field-value">{valueText}</span>}
        </div>
      : <label id={id + '-label'} htmlFor={inputId}>{label}</label>}
    {direct ? cloneElement(children as any, { id: inputId, 'aria-describedby':
      [(children.props as any)['aria-describedby'], hint && id + '-hint'].filter(Boolean).join(' ') || undefined })
      : <div aria-labelledby={id + '-label'}>{children}</div>}
    {hint && <p id={id + '-hint'} className="field-hint">{hint}</p>}</div>;
}
export function Toggle({ label, description, info, checked, onChange, disabled = false }: {
  label: ReactNode; description?: ReactNode; info?: ReactNode; checked: boolean; onChange: (value: boolean) => void; disabled?: boolean;
}) {
  const id = useId();
  const row = 'toggle-row' + (disabled ? ' is-disabled' : '');
  const content = <><span>{info
    ? <span className="field-label-main"><label htmlFor={id} id={id + '-label'} className="toggle-label">{label}</label>
        <InfoTip info={info} title={typeof label === 'string' ? label : undefined} /></span>
    : <span id={id + '-label'} className="toggle-label">{label}</span>}
    {description && <span id={id + '-description'} className="field-hint">{description}</span>}</span>
    <span className="switch"><input id={id} type="checkbox" aria-labelledby={id + '-label'} aria-describedby={description ? id + '-description' : undefined}
      checked={checked} onChange={event => onChange(event.target.checked)} disabled={disabled} />
      <span className="switch-track" aria-hidden="true" /></span></>;
  return info ? <div className={row}>{content}</div> : <label className={row}>{content}</label>;
}
/** A labelled On/Off button. The label names it and aria-pressed carries the state. */
export function OnOffButton({ label, checked, onChange, disabled = false }: {
  label: string; checked: boolean; onChange: (value: boolean) => void; disabled?: boolean;
}) {
  const id = useId();
  return <div className="on-off-row"><label id={id + '-label'} htmlFor={id} className="on-off-label">{label}</label>
    <Button id={id} active={checked} aria-labelledby={id + '-label'} disabled={disabled} onClick={event => {
      onChange(!checked);
      // Narration reads the new state on change, as it does for checkboxes.
      event.currentTarget.dispatchEvent(new Event('change', { bubbles: true }));
    }}>{checked ? 'On' : 'Off'}</Button></div>;
}
export function Badge({ tone = 'neutral', children }: { tone?: 'success' | 'warning' | 'neutral' | 'danger' | 'mint'; children: ReactNode }) {
  return <span className={'badge badge-' + tone}>{children}</span>;
}
export function StatusText({ tone = 'muted', live = false, id, className = '', children }: {
  tone?: 'muted' | 'ink' | 'success' | 'warning' | 'danger'; live?: boolean; id?: string; className?: string; children: ReactNode;
}) {
  return <p id={id} className={('ui-status-text ui-status-' + tone + ' ' + className).trim()}
    role={live ? 'status' : undefined} data-status-announcer={live ? '' : undefined}>{children}</p>;
}
export function EmptyState({ title, description, icon = 'folder', action, headingLevel = 3 }: {
  title: string; description: ReactNode; icon?: string; action?: ReactNode; headingLevel?: 2 | 3;
}) {
  const Heading = headingLevel === 2 ? 'h2' : 'h3';
  return <div className="empty-state"><span className="empty-icon"><Icon name={icon} size={28} /></span>
    <Heading>{title}</Heading><p>{description}</p>{action}</div>;
}
export function SectionHeader({ title, description, eyebrow, actions }: { title: string; description?: ReactNode; eyebrow?: string; actions?: ReactNode }) {
  return <div className="section-header"><div>{eyebrow && <p className="eyebrow">{eyebrow}</p>}<h1>{title}</h1>{description && <p>{description}</p>}</div>
    {actions && <div className="header-actions">{actions}</div>}</div>;
}
export function ProfilePicker({ label, value, options, onSelect, onCreate, disabled = false, actions }: {
  label: string; value: string; options: { id: string; name: string; disabled?: boolean }[]; onSelect: (id: string) => void; onCreate: () => void; disabled?: boolean; actions?: ReactNode;
}) {
  return <Field label={label} className="profile-picker"><div className="profile-picker-controls">
    <Select aria-label={label} value={value} disabled={disabled} onValueChange={onSelect}>
      {options.map(option => <SelectOption key={option.id} value={option.id} disabled={option.disabled}>{option.name}</SelectOption>)}
    </Select>
    <Button className="icon-button" disabled={disabled} aria-label={'Create ' + label.toLowerCase()} title={'Create ' + label.toLowerCase()} onClick={onCreate}><Icon name="plus" /></Button>
    {actions}
  </div></Field>;
}
export function Tabs({ items, value, onChange, ariaLabel = 'Section' }: {
  items: { id: string; label: string; count?: number; icon?: string }[]; value: string; onChange: (value: string) => void; ariaLabel?: string;
}) {
  return <div className="tabs" role="tablist" aria-label={ariaLabel}>{items.map((item, index) =>
    <button type="button" key={item.id} role="tab" tabIndex={value === item.id ? 0 : -1}
      aria-selected={value === item.id} className={value === item.id ? 'active' : ''}
      onClick={() => onChange(item.id)} onKeyDown={event => {
        if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
        event.preventDefault();
        const next = event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1
          : (index + (event.key === 'ArrowRight' ? 1 : -1) + items.length) % items.length;
        onChange(items[next].id); (event.currentTarget.parentElement?.children[next] as HTMLElement)?.focus();
      }}>{item.icon && <Icon name={item.icon} size={18} />}<span data-tab-label={item.label}>{item.label}</span>{item.count !== undefined && <span className="tab-count">{item.count}</span>}</button>)}</div>;
}
export function Notice({ tone = 'info', title, children, announce = true }: { tone?: 'info' | 'success' | 'warning' | 'danger'; title?: ReactNode; children: ReactNode; announce?: boolean }) {
  const announcement = useContext(AnnouncementContext);
  const duplicateError = tone === 'danger' && typeof children === 'string' && children === announcement.commandError;
  const shouldAnnounce = announce && !duplicateError;
  return <div className={'notice notice-' + tone} role={shouldAnnounce ? (tone === 'danger' ? 'alert' : 'status') : undefined}
    data-status-announcer={shouldAnnounce ? '' : undefined}>
    <Icon name={tone === 'success' ? 'check' : 'info'} size={19} />
    <div className="notice-body">{title && <strong>{title}</strong>}<div>{children}</div></div></div>;
}
export function Toast({ title, message, tone = 'danger', action, onDismiss, dismissLabel = 'Dismiss message' }: {
  title?: ReactNode; message: ReactNode; tone?: 'danger' | 'info' | 'success' | 'warning'; action?: ReactNode; onDismiss?: () => void; dismissLabel?: string;
}) {
  return <div className={'ui-toast ui-toast-' + tone} role={tone === 'danger' ? 'alert' : 'status'} data-status-announcer="">
    <Icon name={tone === 'success' ? 'check' : 'info'} size={19} className="ui-toast-icon" />
    {title || action ? <div className="ui-toast-message">{title && <strong>{title}</strong>}<span>{message}</span>{action}</div>
      : <span className="ui-toast-message">{message}</span>}
    {onDismiss && <Button variant="dismiss" className="icon-button ui-toast-close" aria-label={dismissLabel} onClick={onDismiss}><Icon name="x" size={16} /></Button>}
  </div>;
}
export function MetricGrid({ columns = 4, className = '', children }: { columns?: 2 | 3 | 4; className?: string; children: ReactNode }) {
  return <div className={('ui-metric-grid ui-metric-cols-' + columns + ' ' + className).trim()}>{children}</div>;
}
export function MetricTile({ label, value, unit, detail, className = '', children }: {
  label: ReactNode; value: ReactNode; unit?: string; detail?: ReactNode; className?: string; children?: ReactNode;
}) {
  return <div className={('ui-metric-tile ' + className).trim()}>
    <span className="stat-label">{label}</span>
    <strong className="stat-value">{value}{unit && <span className="ui-metric-unit"> {unit}</span>}</strong>
    {detail && <span className="subtle">{detail}</span>}
    {children}
  </div>;
}
export function KeyValueList({ items, className = '' }: { items: { label: ReactNode; value: ReactNode; mono?: boolean }[]; className?: string }) {
  return <div className={('detail-list ' + className).trim()}>{items.map((item, index) =>
    <div className="detail-line" key={index}><span>{item.label}</span>{item.mono ? <code>{item.value}</code> : <strong>{item.value}</strong>}</div>)}</div>;
}
export function DataTable({ caption, headers, rows, className = '' }: {
  caption?: string; headers: ReactNode[]; rows: { key: string; cells: ReactNode[]; selected?: boolean }[]; className?: string;
}) {
  return <div className={('ui-data-table-wrap ' + className).trim()}>
    <table className="ui-data-table">
      {caption && <caption className="sr-only">{caption}</caption>}
      <thead><tr>{headers.map((header, index) => <th scope="col" key={index}>{header}</th>)}</tr></thead>
      <tbody>{rows.map(row => <tr key={row.key} className={row.selected ? 'selected' : undefined}>
        {row.cells.map((cell, index) => index === 0 ? <th scope="row" key={index}>{cell}</th> : <td key={index}>{cell}</td>)}
      </tr>)}</tbody>
    </table>
  </div>;
}
export function DirtyFormFooter({
  dirty, busy = false, disabled = false, saveLabel, discardLabel = 'Discard edits',
  savedText = 'All changes saved', unsavedText = 'Unsaved changes',
  error, message, messageTone = 'success', extraActions, onSave, onDiscard,
}: {
  dirty: boolean; busy?: boolean; disabled?: boolean; saveLabel: string; discardLabel?: string;
  savedText?: string; unsavedText?: string; error?: string; message?: string; messageTone?: 'success' | 'info' | 'warning';
  extraActions?: ReactNode; onSave: () => void; onDiscard: () => void;
}) {
  return <div className="ui-dirty-footer">
    {error && <Notice tone="danger">{error}</Notice>}
    {message && <Notice tone={messageTone}>{message}</Notice>}
    <div className="ui-dirty-footer-bar">
      <span className="saved-note">{dirty ? unsavedText : savedText}</span>
      <div className="row">
        {extraActions}
        <Button disabled={!dirty || disabled || busy} onClick={onDiscard}>{discardLabel}</Button>
        <Button variant="primary" busy={busy} disabled={!dirty || disabled} onClick={onSave}>{saveLabel}</Button>
      </div>
    </div>
  </div>;
}
export function Meter({ value = 0, label, max = 100, tone = 'mint' }: { value?: number; label?: string; max?: number; tone?: string }) {
  const percentage = Math.min(100, Math.max(0, (Number.isFinite(value) ? value : 0) / max * 100));
  return <div className="meter-group">{label && <div className="meter-label"><span>{label}</span><span>{Math.round(percentage)}%</span></div>}
    <div className={'meter meter-' + tone} role="meter" aria-label={label || 'Level'} aria-valuemin={0} aria-valuemax={max} aria-valuenow={value}>
      <span style={{ width: percentage + '%' }} /></div></div>;
}
export function Modal({ open, onClose, title, description, children, footer, wide = false, onFiles, dropLabel = 'Drop the file to add it' }: {
  open: boolean; onClose: () => void; title: string; description?: ReactNode; children?: ReactNode; footer?: ReactNode; wide?: boolean;
  /** Accepts files dropped anywhere in the dialog. */
  onFiles?: (files: File[]) => void; dropLabel?: string;
}) {
  const [dropping, setDropping] = useState(false);
  const ref = useRef<HTMLDialogElement>(null); const titleId = useId(), descriptionId = useId();
  useEffect(() => {
    if (!open) return;
    const dialog = ref.current!;
    const previous = document.activeElement as HTMLElement | null;
    // The browser's top layer makes the rest of the document inert, also when a
    // second dialog opens. React can remove the node before effect cleanup, so
    // explicitly restore the opener after close() as well.
    dialog.showModal();
    if (!openModals.size) { originalBodyOverflow = document.body.style.overflow; document.body.style.overflow = 'hidden'; }
    openModals.add(dialog);
    syncModalAnnouncements();
    return () => {
      dialog.close(); openModals.delete(dialog);
      syncModalAnnouncements();
      if (!openModals.size) document.body.style.overflow = originalBodyOverflow;
      const opener = modalOpeners.get(dialog) ?? previous;
      modalOpeners.delete(dialog);
      if (opener?.isConnected) opener.focus({ preventScroll: true });
    };
  }, [open]);
  if (!open) return null;
  return <dialog className="modal-backdrop" role="dialog" aria-modal="true" aria-labelledby={titleId}
    aria-describedby={description ? descriptionId : undefined} ref={ref} tabIndex={-1}
    onCancel={event => { event.preventDefault(); onClose(); }}
    onMouseDown={event => { if (event.target === event.currentTarget) onClose(); }}
    onKeyDown={event => {
      if (event.key !== 'Tab' || event.defaultPrevented || (event.target as Element).closest('dialog') !== ref.current) return;
      const elements = [...event.currentTarget.querySelectorAll<HTMLElement>('a[href],button,input,select,textarea,summary,[tabindex],[contenteditable="true"]')]
        .filter(item => item.tabIndex >= 0 && !item.matches(':disabled') && !item.closest('[inert]') && item.getClientRects().length > 0);
      const first = elements[0], last = elements[elements.length - 1];
      if (!first) { event.preventDefault(); ref.current?.focus(); }
      else if (event.shiftKey && (document.activeElement === first || document.activeElement === ref.current)) { event.preventDefault(); last.focus(); }
      else if (!event.shiftKey && (document.activeElement === last || document.activeElement === ref.current)) { event.preventDefault(); first.focus(); }
    }}>
    <div className={'modal ' + (wide ? 'modal-wide' : '')}
      onDragOver={event => {
        if (!onFiles || !event.dataTransfer.types.includes('Files')) return;
        event.preventDefault(); event.dataTransfer.dropEffect = 'copy'; setDropping(true);
      }}
      onDragLeave={event => { if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setDropping(false); }}
      onDrop={event => {
        setDropping(false);
        if (!onFiles || !event.dataTransfer.files.length) return;
        event.preventDefault(); onFiles([...event.dataTransfer.files]);
      }}>
      {dropping && onFiles && <div className="modal-drop"><Icon name="download" size={28} />{dropLabel}</div>}
      <LiveAnnouncements />
      <div className="modal-heading"><div><h2 id={titleId}>{title}</h2>{description && <p id={descriptionId}>{description}</p>}</div>
        <Button variant="dismiss" className="icon-button" aria-label="Close dialog" onClick={onClose}><Icon name="x" /></Button></div>
      <div className="modal-body">{children}</div>{footer && <div className="modal-footer">{footer}</div>}
    </div></dialog>;
}
export function ConfirmDialog({ open, title, description, onClose, onConfirm, confirmLabel = 'Delete' }: {
  open: boolean; title: string; description: ReactNode; onClose: () => void; onConfirm: () => void | Promise<void>; confirmLabel?: string;
}) {
  const [busy, setBusy] = useState(false); const [error, setError] = useState('');
  return <Modal open={open} onClose={() => { if (!busy) { setError(''); onClose(); } }} title={title}
    footer={<><Button onClick={onClose} disabled={busy}>Cancel</Button><Button variant="danger" busy={busy} onClick={async () => {
      setBusy(true); setError(''); try { await onConfirm(); onClose(); } catch (e) { setError(String(e instanceof Error ? e.message : e)); } finally { setBusy(false); }
    }}>{confirmLabel}</Button></>}><p>{description}</p>{error && <Notice tone="danger">{error}</Notice>}</Modal>;
}
export function DiscardDialog({ open, onKeep, onDiscard }: { open: boolean; onKeep: () => void; onDiscard: () => void }) {
  return <Modal open={open} onClose={onKeep} title="Discard unsaved changes?"
    description="You have edits that have not been saved. Keep editing, or discard them to continue."
    footer={<><Button variant="danger" onClick={onDiscard}>Discard changes</Button><Button variant="primary" onClick={onKeep}>Keep editing</Button></>} />;
}
export function humanize(value: string = '') {
  return String(value).replace(/([A-Z])/g, ' $1').replace(/[_-]/g, ' ').replace(/^./, letter => letter.toUpperCase());
}
export function formatMs(value: any) { return typeof value === 'number' && Number.isFinite(value) ? value.toFixed(value < 10 ? 2 : 1) + ' ms' : '—'; }
export function formatDuration(value: number = 0) { return value < 1000 ? value + ' ms' : (value / 1000).toFixed(2) + ' s'; }
