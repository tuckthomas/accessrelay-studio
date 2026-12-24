import type { CSSProperties } from 'react';
import { builtInColors } from '../built-in-themes';
import { chooseTheme, useTheme, type InstalledTheme, type Theme } from '../theme';
import { Button, Icon } from '../ui';

/** A small drawing of Studio in a theme's colors. */
export function ThemePicture({ base, colors }: { base: Theme; colors?: Record<string, string> }) {
  const palette = Object.fromEntries(Object.entries({ ...builtInColors[base], ...colors })
    .filter(([name]) => name in builtInColors[base]).map(([name, value]) => ['--' + name, value]));
  return <span className="theme-picture" aria-hidden="true" style={{ ...palette } as CSSProperties}>
    <span className="theme-picture-nav"><i className="active" /><i /><i /><i /></span>
    <span className="theme-picture-page">
      <i className="title" />
      <span className="theme-picture-card"><i /><i className="short" /><span><i className="primary" /><i className="danger" /></span></span>
    </span>
  </span>;
}

export function UseThemeButton({ theme }: { theme: InstalledTheme }) {
  const inUse = useTheme().custom?.id === theme.id;
  return <Button variant="primary" disabled={inUse} onClick={() => chooseTheme(theme)}>
    <Icon name={inUse ? 'check' : 'palette'} size={17} />{inUse ? 'In use' : 'Use theme'}</Button>;
}
