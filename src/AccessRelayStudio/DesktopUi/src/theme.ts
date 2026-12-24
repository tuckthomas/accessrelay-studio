import { useSyncExternalStore } from 'react';

export type Theme = 'light' | 'dark';
export interface InstalledTheme { id: string; name: string; version: string; base: Theme; colors: Record<string, string> }
export const themeChanged = 'accessrelay-theme-change';
const storageKey = 'accessrelay.theme';
// Light and dark each remember one installed theme, so the topbar button switches between your two choices.
// The colors are kept too, so the first frame is already themed.
const customKey = 'accessrelay.custom-themes';

type Choices = Partial<Record<Theme, InstalledTheme>>;
let choices: Choices = {};
let snapshot: { mode: Theme; custom?: InstalledTheme } = { mode: 'light' };
const applied = new Set<string>();

function readTheme(value: any, base: Theme): InstalledTheme | undefined {
  if (!value || typeof value.id !== 'string' || typeof value.name !== 'string' || typeof value.version !== 'string' || value.base !== base) return;
  const colors = Object.entries(value.colors ?? {}).filter((entry): entry is [string, string] =>
    /^[a-z-]+$/.test(entry[0]) && typeof entry[1] === 'string' && /^#(?:[0-9a-f]{6}|[0-9a-f]{8})$/i.test(entry[1]));
  return { id: value.id, name: value.name, version: value.version, base, colors: Object.fromEntries(colors) };
}

function saveChoices() {
  try { localStorage.setItem(customKey, JSON.stringify(choices)); } catch { /* The theme still works for this session. */ }
}

export function currentTheme(): Theme {
  return document.documentElement.dataset.theme === 'dark' ? 'dark' : 'light';
}
export const currentCustomTheme = () => snapshot.custom;

export function applyTheme(theme: Theme) {
  const { dataset, style } = document.documentElement;
  const custom = choices[theme];
  dataset.theme = theme;
  for (const name of applied) style.removeProperty(name);
  applied.clear();
  for (const [name, value] of Object.entries(custom?.colors ?? {})) {
    style.setProperty('--' + name, value);
    applied.add('--' + name);
  }
  snapshot = { mode: theme, custom };
  window.dispatchEvent(new Event(themeChanged));
}

export function initializeTheme() {
  let theme: Theme = 'light';
  choices = {};
  try {
    if (localStorage.getItem(storageKey) === 'dark') theme = 'dark';
    const saved = JSON.parse(localStorage.getItem(customKey) ?? '{}');
    choices = { light: readTheme(saved?.light, 'light'), dark: readTheme(saved?.dark, 'dark') };
  } catch { /* Storage can be unavailable. */ }
  applyTheme(theme);
}

export function saveTheme(theme: Theme) {
  try { localStorage.setItem(storageKey, theme); } catch { /* The theme still works for this session. */ }
  applyTheme(theme);
}

/** Switches to an installed theme, or to Studio's own light or dark colors. */
export function chooseTheme(theme: Theme | InstalledTheme) {
  const mode = typeof theme === 'string' ? theme : theme.base;
  choices = { ...choices, [mode]: typeof theme === 'string' ? undefined : readTheme(theme, mode) };
  saveChoices();
  saveTheme(mode);
}

/** Follows updates to the chosen themes, and drops a theme that is no longer installed. */
export function refreshThemes(installed: InstalledTheme[]) {
  const next: Choices = {};
  for (const mode of ['light', 'dark'] as const)
    next[mode] = choices[mode] && readTheme(installed.find(theme => theme.id === choices[mode]!.id), mode);
  if (JSON.stringify(next) === JSON.stringify(choices)) return;
  choices = next;
  saveChoices();
  applyTheme(currentTheme());
}

/** The separate capture window shares this storage. */
export function followOtherWindows() {
  window.addEventListener('storage', event => { if (event.key === storageKey || event.key === customKey) initializeTheme(); });
}

const subscribe = (listener: () => void) => {
  window.addEventListener(themeChanged, listener);
  return () => window.removeEventListener(themeChanged, listener);
};
export const useTheme = () => useSyncExternalStore(subscribe, () => snapshot);
