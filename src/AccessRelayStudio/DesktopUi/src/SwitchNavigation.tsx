import { useCallback, useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { Select, SelectOption, Input, Button, Field, Modal, Notice, Toast, activeModal } from './ui';
import { SwitchScanner, navigationEvents, type NavigationCursor, type NavigationSnapshot, type ScanEditable } from './switch-scanner';

type Settings = { mode: 'automatic' | 'step'; source: 'keyboard' | 'controller'; intervalMs: number; debounceMs: number;
  stepKey: string; activateKey: string; step: string; activate: string };
const defaults: Settings = { mode: 'automatic', source: 'keyboard', intervalMs: 1500, debounceMs: 150,
  stepKey: 'Enter', activateKey: 'Space', step: 'dPadRight', activate: 'a' };
const keys = ['Space', 'Enter', 'NumpadEnter', 'Tab', ...Array.from({ length: 12 }, (_, i) => 'F' + (13 + i))];
const keyName = (code: string) => code === 'NumpadEnter' ? 'Number pad Enter' : code;
function load(): Settings {
  try {
    const value = JSON.parse(localStorage.getItem('accessrelay-switch-navigation-v1') || 'null');
    if (value && ['automatic', 'step'].includes(value.mode) && ['keyboard', 'controller'].includes(value.source)
      && keys.includes(value.stepKey) && keys.includes(value.activateKey)
      && (value.source !== 'keyboard' || value.mode === 'automatic' || value.stepKey !== value.activateKey)
      && typeof value.intervalMs === 'number' && value.intervalMs >= 300 && value.intervalMs <= 5000
      && Number.isInteger(value.debounceMs) && value.debounceMs >= 50 && value.debounceMs <= 1000
      && typeof value.step === 'string' && typeof value.activate === 'string') return value;
  } catch { /* Storage may be unavailable; defaults remain usable. */ }
  return defaults;
}

// While editing, focus stays on the adjustment buttons. Read back the actual
// value after React applies the change, including units or a choice's label.
function ScanValue({ field }: { field: ScanEditable }) {
  const [description, setDescription] = useState('');
  useEffect(() => {
    const read = () => {
      const name = field.getAttribute('aria-label') || field.labels?.[0]?.textContent?.trim() || 'Selected control';
      const value = field.getAttribute('aria-valuetext') || (field instanceof HTMLButtonElement
        ? field.textContent?.trim() : field instanceof HTMLSelectElement ? field.selectedOptions[0]?.text : field.value);
      setDescription([name, value].filter(Boolean).join(', '));
    };
    const observer = new MutationObserver(read);
    observer.observe(field, { childList: true, subtree: true, characterData: true, attributes: true,
      attributeFilter: ['value', 'aria-valuetext', 'aria-label', 'selected'] });
    field.addEventListener('input', read);
    field.addEventListener('change', read);
    read();
    return () => {
      observer.disconnect();
      field.removeEventListener('input', read);
      field.removeEventListener('change', read);
    };
  }, [field]);
  return <span role="status" aria-atomic="true">{description}</span>;
}

export function SwitchNavigation({ controller, status, command, showLauncher = true, openRequest = 0, onError }: {
  controller: any; status: any; command: (action: string, args?: any) => Promise<any>; showLauncher?: boolean; openRequest?: number;
  /** Studio shows errors with its other notifications. */ onError?: (message: string) => void;
}) {
  const [settings, setSettings] = useState<Settings>(load), [open, setOpen] = useState(false), [active, setActive] = useState(false);
  const [busy, setBusy] = useState(false), [message, setMessage] = useState(''), [error, setError] = useState('');
  const [editing, setEditing] = useState<ScanEditable | null>(null);
  const [container, setContainer] = useState<Element>(document.body);
  const scanner = useRef<SwitchScanner | null>(null), nativeActive = useRef(false), mounted = useRef(true);
  const cursor = useRef<NavigationCursor>({ generation: -1, sequence: 0 });
  const anchor = useRef({ native: 0, browser: 0 });
  useEffect(() => { if (openRequest > 0) setOpen(true); }, [openRequest]);
  useEffect(() => { if (!open && error && onError) { onError(error); setError(''); } }, [open, error, onError]);
  const settingsRef = useRef(settings); settingsRef.current = settings;
  useEffect(() => {
    // A late import must never rebind a running scanner or replace an open settings draft.
    const imported = () => { if (!open && !active && !busy) setSettings(load()); };
    window.addEventListener('accessrelay-switch-navigation-v1-imported', imported);
    return () => window.removeEventListener('accessrelay-switch-navigation-v1-imported', imported);
  }, [open, active, busy]);
  const args = (enabled: boolean) => ({ enabled, automatic: settingsRef.current.mode === 'automatic',
    step: settingsRef.current.step, activate: settingsRef.current.activate, debounceMs: settingsRef.current.debounceMs });
  const stop = useCallback((reason = 'Switch navigation stopped.') => {
    setActive(false); setEditing(null); setMessage(reason);
    if (nativeActive.current) {
      nativeActive.current = false;
      void command('navigationSet', args(false)).catch(e => setError(String(e instanceof Error ? e.message : e)));
    }
  }, [command]);
  const start = useCallback(async () => {
    if (busy || active) return;
    setBusy(true); setError('');
    cursor.current = { generation: -1, sequence: 0 };
    try {
      const config = settingsRef.current;
      if (config.mode === 'step' && (config.source === 'controller' ? config.step === config.activate
          : config.stepKey === config.activateKey))
        throw new Error('Choose different step and select switches.');
      if (config.source === 'controller') {
        const snapshot = await command('navigationSet', args(true)) as NavigationSnapshot;
        nativeActive.current = true;
        if (!mounted.current) { await command('navigationSet', args(false)); nativeActive.current = false; return; }
        if (!snapshot || !snapshot.enabled || !Number.isFinite(snapshot.nowMs)) throw new Error('The controller navigation connection is unavailable.');
        anchor.current = { native: snapshot.nowMs, browser: performance.now() };
        cursor.current = { generation: snapshot.generation, sequence: 0 };
      }
      if (document.hidden || !document.hasFocus()) throw new Error('Bring Studio into focus before starting switch navigation.');
      try { localStorage.setItem('accessrelay-switch-navigation-v1', JSON.stringify(config)); } catch { /* Preferences are optional. */ }
      setOpen(false); setActive(true); setMessage('Switch navigation started. Escape or F8 stops it.');
    } catch (e) { stop('Switch navigation could not start.'); setError(String(e instanceof Error ? e.message : e)); }
    finally { if (mounted.current) setBusy(false); }
  }, [active, busy, command, stop]);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
      if (nativeActive.current) { nativeActive.current = false; void command('navigationSet', args(false)).catch(() => {}); }
    };
  }, [command]);
  useEffect(() => {
    if (!active) return;
    const scope = () => {
      const modal = activeModal();
      const menu = document.querySelector('[role="menu"][data-state="open"]');
      return menu && (!modal || modal.contains(menu)) ? menu : modal || document.querySelector('.app-shell') || document.body;
    };
    // A selection near the end of the interval must still leave time to hear
    // the next control. Start a full interval after activation or focus changes.
    let timer: number | undefined;
    const schedule = () => {
      if (settings.mode !== 'automatic') return;
      window.clearTimeout(timer);
      timer = window.setTimeout(() => {
        if (document.hasFocus() && !document.hidden) current.step();
        schedule();
      }, settings.intervalMs);
    };
    const current = new SwitchScanner(scope, setEditing, schedule); scanner.current = current;
    schedule();
    const destination = () => activeModal() || document.querySelector('.app-content') || document.body;
    setContainer(destination());
    const observer = new MutationObserver(() => setContainer(destination()));
    observer.observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ['open'] });
    const blur = () => stop('Switch navigation stopped because Studio lost focus.');
    const stopAll = () => stop();
    const visibility = () => { if (document.hidden) blur(); };
    window.addEventListener('blur', blur); document.addEventListener('visibilitychange', visibility);
    window.addEventListener('accessrelay-stop-all', stopAll);
    return () => {
      window.clearTimeout(timer); observer.disconnect(); current.dispose(); scanner.current = null;
      window.removeEventListener('blur', blur); document.removeEventListener('visibilitychange', visibility);
      window.removeEventListener('accessrelay-stop-all', stopAll);
    };
  }, [active, settings.mode, settings.intervalMs, stop]);
  useEffect(() => {
    const last = new Map<string, number>();
    const keydown = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.isComposing || event.ctrlKey || event.altKey || event.metaKey || event.shiftKey) return;
      const code = event.code && event.code !== 'Unidentified' ? event.code : event.key === ' ' ? 'Space' : event.key;
      if (code === 'F8' && !event.repeat) { event.preventDefault(); event.stopImmediatePropagation(); if (active) stop(); else void start(); return; }
      if (!active) return;
      if (code === 'Escape') { event.preventDefault(); event.stopImmediatePropagation(); stop(); return; }
      if (settings.source !== 'keyboard' || (code !== settings.activateKey && (settings.mode !== 'step' || code !== settings.stepKey))) return;
      event.preventDefault(); event.stopImmediatePropagation();
      if (event.repeat || performance.now() - (last.get(code) ?? -Infinity) < settings.debounceMs) return;
      last.set(code, performance.now());
      if (code === settings.activateKey) scanner.current?.activate();
      else if (settings.mode === 'step') scanner.current?.step();
    };
    window.addEventListener('keydown', keydown, true);
    return () => window.removeEventListener('keydown', keydown, true);
  }, [active, settings, start, stop]);
  useEffect(() => {
    if (!active || settings.source !== 'controller' || !status.navigation) return;
    const snapshot = status.navigation as NavigationSnapshot;
    // The command acknowledgement can precede a periodic status update. Ignore
    // snapshots from before activation, including their old disabled/connection state.
    if (snapshot.generation < cursor.current.generation) return;
    if (!snapshot.enabled) { nativeActive.current = false; stop('Controller navigation ended.'); return; }
    if ((snapshot.sourceConnected ?? status.connected) === false) { stop('Controller disconnected. Switch navigation stopped.'); return; }
    try {
      const now = anchor.current.native + performance.now() - anchor.current.browser;
      const actions = navigationEvents(snapshot, cursor.current, now);
      for (const action of actions) {
        if (action === 'activate') scanner.current?.activate(); else if (settings.mode === 'step') scanner.current?.step();
      }
    } catch (e) { stop(); setError(String(e instanceof Error ? e.message : e)); }
  }, [active, settings.source, settings.mode, status.navigation, status.connected, stop]);
  const toolbar = active && <div className="scan-toolbar" role="group" aria-label="Switch navigation controls">
    {editing ? <div data-scan-editor="" className="row"><ScanValue field={editing} /><Button onClick={() => scanner.current?.adjust(-1)}>Decrease / previous</Button>
      <Button onClick={() => scanner.current?.adjust(1)}>Increase / next</Button><Button onClick={() => scanner.current?.finishEditing()}>Finish editing</Button>
      <Button active={true} aria-pressed={undefined} onClick={() => stop()}>Stop scanning</Button></div>
      : <><span>{settings.mode === 'automatic' ? 'Automatic scanning' : 'Step scanning'} · {settings.source === 'keyboard' ? `${keyName(settings.activateKey)} selects` : 'Controller switches select'}</span>
        <Button active={true} aria-pressed={undefined} onClick={() => stop()}>Stop scanning</Button></>}
  </div>;
  return <>
    {showLauncher && <Button variant="ghost" onClick={() => setOpen(true)}>Switch navigation</Button>}
    <Modal open={open} onClose={() => { if (!busy) setOpen(false); }} title="Switch navigation" description="Use one switch to select as focus moves, or two switches to step and select. F8 starts or stops; Escape stops scanning."
      footer={<><Button disabled={busy} onClick={() => setOpen(false)}>Close</Button>{active ? <Button active={true} aria-pressed={undefined} onClick={() => stop()}>Stop scanning</Button> : <Button active={false} aria-pressed={undefined} busy={busy} onClick={() => void start()}>Start scanning</Button>}</>}>
      <Field label="Scan mode"><Select disabled={active || busy} value={settings.mode} onValueChange={selectionValue => setSettings(value => ({ ...value, mode: selectionValue as Settings['mode'] }))}>
        <SelectOption value="automatic">One switch · automatic scanning</SelectOption><SelectOption value="step">Two switches · step and select</SelectOption></Select></Field>
      <Field label="Switch source"><Select disabled={active || busy} value={settings.source} onValueChange={selectionValue => setSettings(value => ({ ...value, source: selectionValue as Settings['source'] }))}>
        <SelectOption value="keyboard">Keyboard switches</SelectOption><SelectOption value="controller">Primary physical controller</SelectOption></Select></Field>
      {settings.source === 'controller' ? <><Notice>Controller navigation pauses gameplay output and sequences. Release controls before returning to the game. Scanning stops when Studio loses focus.</Notice>
        {(['step', 'activate'] as const).map(key => (key !== 'step' || settings.mode === 'step') &&
          <Field key={key} label={key === 'step' ? 'Controller step switch' : 'Controller select switch'}><Select disabled={active || busy} value={settings[key]} onValueChange={selectionValue => setSettings(value => ({ ...value, [key]: selectionValue }))}>
          {(controller.controls || []).map((control: any) => <SelectOption key={control.id} value={control.id}>{control.label}</SelectOption>)}</Select></Field>)}</>
        : (['stepKey', 'activateKey'] as const).map(key => (key !== 'stepKey' || settings.mode === 'step') &&
          <Field key={key} label={key === 'stepKey' ? 'Step key' : 'Select key'}><Select disabled={active || busy} value={settings[key]} onValueChange={selectionValue => setSettings(value => ({ ...value, [key]: selectionValue }))}>
          {keys.map(code => <SelectOption key={code} value={code}>{keyName(code)}</SelectOption>)}</Select></Field>)}
      {settings.mode === 'automatic' && <Field label="Scan interval (ms)"><Input type="number" min={300} max={5000} step={100} disabled={active || busy} value={settings.intervalMs} onChange={event => setSettings(value => ({ ...value, intervalMs: Math.max(300, Math.min(5000, Number(event.target.value) || 300)) }))} /></Field>}
      <Field label="Switch debounce (ms)"><Input type="number" min={50} max={1000} step={10} disabled={active || busy} value={settings.debounceMs} onChange={event => setSettings(value => ({ ...value, debounceMs: Math.max(50, Math.min(1000, Number(event.target.value) || 50)) }))} /></Field>
      <p className="subtle">For sliders and choices, select the field, scan to decrease/previous or increase/next, then choose Finish editing. Text fields still need a text-entry device or the Windows on-screen keyboard.</p>
      {message && <Notice>{message}</Notice>}{error && <Notice tone="danger">{error}</Notice>}
    </Modal>
    {toolbar && createPortal(toolbar, container.isConnected ? container : document.body)}
    {!open && message && <span className="sr-only" role="status">{message}</span>}
    {!open && error && !onError && <div className="toast"><Toast message={error} tone="danger" onDismiss={() => setError('')} /></div>}
  </>;
}
