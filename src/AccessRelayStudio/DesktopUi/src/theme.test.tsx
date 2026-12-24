import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { MarketplacePage } from './pages/MarketplacePage';
import { PluginsPage } from './pages/PluginsPage';
import { AppearanceSettings } from './pages/settings/AppearanceSettings';
import { chooseTheme, currentTheme, followOtherWindows, initializeTheme, refreshThemes, saveTheme, type InstalledTheme } from './theme';

const ember: InstalledTheme = { id: 'ember', name: 'Ember', version: '1.0.0', base: 'dark', colors: { canvas: '#0e0b0a', accent: '#ff8a2a' } };
const color = (name: string) => document.documentElement.style.getPropertyValue('--' + name);
const forget = () => { localStorage.clear(); initializeTheme(); };
beforeEach(forget);
afterEach(() => { cleanup(); forget(); });

describe('installed themes', () => {
  it('keeps the chosen colors for the next start and returns to them from light mode', () => {
    chooseTheme(ember);
    expect([currentTheme(), color('accent')]).toEqual(['dark', '#ff8a2a']);
    saveTheme('light');
    expect([currentTheme(), color('accent')]).toEqual(['light', '']);
    saveTheme('dark');
    initializeTheme();
    expect(color('canvas')).toBe('#0e0b0a');
    chooseTheme('dark');
    expect([currentTheme(), color('canvas')]).toEqual(['dark', '']);
  });

  it('follows updates and drops a removed theme', () => {
    chooseTheme(ember);
    refreshThemes([{ ...ember, version: '1.1.0', colors: { accent: '#ffa552' } }]);
    expect([color('accent'), color('canvas')]).toEqual(['#ffa552', '']);
    refreshThemes([]);
    expect([currentTheme(), color('accent')]).toEqual(['dark', '']);
    initializeTheme();
    expect(color('accent')).toBe('');
  });

  it('ignores anything saved that is not a color', () => {
    localStorage.setItem('accessrelay.theme', 'dark');
    localStorage.setItem('accessrelay.custom-themes', JSON.stringify({ dark: { ...ember, colors: { accent: 'url(https://example.invalid)', 'x;y': '#ffffff', ink: '#f6ecdf' } } }));
    initializeTheme();
    expect(document.documentElement.getAttribute('style')).toBe('--ink: #f6ecdf;');
    localStorage.setItem('accessrelay.custom-themes', 'broken');
    initializeTheme();
    expect([currentTheme(), color('ink')]).toEqual(['dark', '']);
  });

  it('follows a theme chosen in another window', () => {
    followOtherWindows();
    localStorage.setItem('accessrelay.theme', 'dark');
    localStorage.setItem('accessrelay.custom-themes', JSON.stringify({ dark: ember }));
    window.dispatchEvent(new StorageEvent('storage', { key: 'accessrelay.custom-themes' }));
    expect([currentTheme(), color('accent')]).toEqual(['dark', '#ff8a2a']);
  });

  it('chooses themes in Settings, Add-ons and Marketplace', () => {
    const view = render(<AppearanceSettings themes={[ember]} />);
    const checked = () => screen.getAllByRole('radio').filter(item => item.getAttribute('aria-checked') === 'true').map(item => item.textContent);
    expect(checked()).toEqual(['Light']);
    fireEvent.click(screen.getByRole('radio', { name: 'Ember' }));
    expect(checked()).toEqual(['Ember']);
    fireEvent.click(screen.getByRole('radio', { name: 'Dark' }));
    expect(checked()).toEqual(['Dark']);
    view.unmount();

    const plugins = render(<PluginsPage themes={[ember]} openMarketplace={() => {}} />);
    fireEvent.click(screen.getByRole('button', { name: 'Use theme' }));
    expect(color('accent')).toBe('#ff8a2a');
    expect((screen.getByRole('button', { name: 'In use' }) as HTMLButtonElement).disabled).toBe(true);
    plugins.unmount();

    act(() => chooseTheme('light'));
    const entry = { id: 'ember', name: 'Ember', description: 'Example colors.', author: 'Example', version: '1.0.0', kind: 'theme', license: '0BSD', tags: [], manifestSha256: 'hash' };
    const command = vi.fn(async () => null);
    const market = (installed: boolean) => <MarketplacePage key={String(installed)} state={{ loaded: true, entries: [{ ...entry, installed }] }}
      themes={installed ? [ember] : []} command={command} initialCategory="theme" />;
    const { rerender } = render(market(false));
    fireEvent.click(screen.getByRole('button', { name: 'Install' }));
    expect(command).toHaveBeenCalledWith('install', { id: 'ember', version: '1.0.0', manifestSha256: 'hash' });
    expect(currentTheme()).toBe('light');
    rerender(market(true));
    fireEvent.click(screen.getByRole('button', { name: 'Use theme' }));
    expect(currentTheme()).toBe('dark');
  });
});
