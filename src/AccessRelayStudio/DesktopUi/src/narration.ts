import { useEffect, useRef } from 'react';
import { desktop } from './api';

export type NarrationSettings = {
  mode: 'off' | 'onDemand' | 'ready';
  voice: string;
  volume: number;
  rate: number;
  readFocus: boolean;
  readStatus: boolean;
};
export type NarrationStatus = {
  state: 'off' | 'idle' | 'loading' | 'ready' | 'speaking' | 'screenReader' | 'paused' | 'error';
  error?: string;
};
export type NarrationState = { settings: NarrationSettings; status?: NarrationStatus };
export type NarrationChoices = {
  voices: { id: string; label: string }[];
  packInstalled: boolean;
  profilesInstalled: boolean;
  warning?: string;
};

export const defaultNarration: NarrationSettings = {
  mode: 'off', voice: 'windows', volume: 70, rate: 0, readFocus: true, readStatus: true
};
export const previewEvent = 'accessrelay-narration-preview';

type Announcement = { sequence: number; narration?: string };
const clean = (text: string | null | undefined) => (text ?? '').replace(/\s+/g, ' ').trim().slice(0, 166);

// Read the control's label. Never read edit contents, password fields,
// clipboard contents, scripts, imported text, or the rest of the page.
export function focusPhrase(element: HTMLElement): string {
  if (element.closest('[hidden], [inert], [aria-hidden="true"], [contenteditable], input[type=password], [data-no-narration]'))
    return '';
  if (!element.matches('button, input, textarea, select, summary, a[href], [role=option], [role=menuitem], [role=switch], [role=tab], [role=checkbox]'))
    return '';
  const by = element.getAttribute('aria-labelledby')?.split(/\s+/).map(id => document.getElementById(id)?.textContent).join(' ');
  const field = element as HTMLInputElement;
  const label = clean(by) || clean(element.getAttribute('aria-label')) || clean(field.labels?.[0]?.textContent)
    || (element.matches('button, summary, a, [role=option], [role=menuitem], [role=tab]') ? clean(element.textContent) : '');
  if (!label) return '';
  if (element.matches('input[type=checkbox], input[type=radio]')) return label + (field.checked ? ', on.' : ', off.');
  if (element.matches('input[type=range]')) return label + ', ' + clean(element.getAttribute('aria-valuetext') || field.value);
  const checked = element.getAttribute('aria-checked') ?? element.getAttribute('aria-pressed');
  if (checked === 'true' || checked === 'false') return label + (checked === 'true' ? ', on.' : ', off.');
  if (element.getAttribute('role') === 'combobox') {
    const selected = clean(element.textContent);
    if (selected && selected !== label) return clean(label + ', ' + selected);
  }
  return label;
}

export function useNarration(state: NarrationState | undefined, page: string, announcement: Announcement) {
  const options = state?.settings;
  const active = !!options && options.mode !== 'off' && state?.status?.state !== 'paused';
  const focus = active && options?.readFocus;
  const status = active && options?.readStatus;
  const lastSequence = useRef(announcement.sequence);
  const stopped = useRef(false);
  useEffect(() => {
    stopped.current = !active;
    if (!active) return;
    let timer: number | undefined;
    const clearFocus = () => window.clearTimeout(timer);
    const cancel = () => {
      clearFocus();
      void desktop.command('app.narration.interrupt').catch(() => {});
    };
    const stop = () => { stopped.current = true; window.clearTimeout(timer); };
    const changed = (event: Event) => {
      if (!(event.target instanceof HTMLElement) || document.hidden || stopped.current) return;
      const control = event.target;
      if (event.type === 'change' && !control.matches('input[type=range], input[type=radio], input[type=checkbox], button[aria-pressed]')) return;
      window.clearTimeout(timer);
      if (!focusPhrase(control)) { cancel(); return; }
      // Let label changes and the final target of a Radix focus transfer settle.
      timer = window.setTimeout(() => {
        if (!control.isConnected || stopped.current || document.hidden || document.activeElement !== control) return;
        const text = focusPhrase(control);
        if (text) void desktop.command('app.narration.speak', { kind: 'focus', text }).catch(() => {});
      }, 55);
    };
    if (focus) {
      document.addEventListener('focusin', changed);
      document.addEventListener('change', changed);
      window.addEventListener(previewEvent, clearFocus);
    }
    window.addEventListener('blur', cancel);
    window.addEventListener('accessrelay-stop-all', stop);
    return () => {
      window.clearTimeout(timer);
      document.removeEventListener('focusin', changed);
      document.removeEventListener('change', changed);
      window.removeEventListener(previewEvent, clearFocus);
      window.removeEventListener('blur', cancel);
      window.removeEventListener('accessrelay-stop-all', stop);
    };
  }, [active, focus]);

  useEffect(() => {
    if (focus && !document.hidden && !stopped.current) {
      void desktop.command('app.narration.speak', { kind: 'focus', text: clean(page) + ' page.' }).catch(() => {});
    }
  }, [focus, page]);

  useEffect(() => {
    if (lastSequence.current === announcement.sequence) return;
    lastSequence.current = announcement.sequence;
    if (status && announcement.narration && !document.hidden && !stopped.current)
      void desktop.command('app.narration.speak', { kind: 'status', text: announcement.narration }).catch(() => {});
  }, [status, announcement.sequence, announcement.narration]);
}
