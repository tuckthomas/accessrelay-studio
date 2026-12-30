import { describe, expect, it } from 'vitest';
import { execFileSync } from 'node:child_process';
import { readFileSync, readdirSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
// @ts-ignore Zero-dependency ESM guardrail script.
import { findTabTitleViolations } from '../../../../tools/ui/check-tab-titles.mjs';

const desktopUiRoot = resolve('.');
const srcRoot = resolve('src');
const studioRoot = resolve('../../..');

function collectTsxFiles(folder: string, exclude: (relPath: string) => boolean): string[] {
  const results: string[] = [];
  for (const entry of readdirSync(folder, { withFileTypes: true })) {
    const full = join(folder, entry.name);
    const rel = relative(srcRoot, full).replace(/\\/g, '/');
    if (entry.isDirectory()) {
      if (rel === 'components/ui') continue;
      results.push(...collectTsxFiles(full, exclude));
    } else if (entry.name.endsWith('.tsx') && !entry.name.endsWith('.test.tsx') && !exclude(rel)) {
      results.push(full);
    }
  }
  return results;
}

function parseTokenBlocks(css: string): { light: Record<string, string>; dark: Record<string, string> } {
  const parseVars = (block: string) => {
    const vars: Record<string, string> = {};
    for (const match of block.matchAll(/(--[a-z0-9-]+)\s*:\s*([^;]+);/gi)) {
      vars[match[1]] = match[2].trim();
    }
    return vars;
  };
  const lightMatch = css.match(/:root\s*\{([\s\S]*?)\}/);
  const darkMatch = css.match(/:root\[data-theme="dark"\]\s*\{([\s\S]*?)\}/);
  const light = parseVars(lightMatch?.[1] ?? '');
  const dark = { ...light, ...parseVars(darkMatch?.[1] ?? '') };
  return { light, dark };
}

function resolveVar(name: string, vars: Record<string, string>, seen = new Set<string>()): string {
  if (seen.has(name)) throw new Error(`Circular token reference: ${name}`);
  seen.add(name);
  const raw = vars[name];
  if (!raw) throw new Error(`Missing token: ${name}`);
  const ref = raw.match(/^var\((--[a-z0-9-]+)\)$/i);
  return ref ? resolveVar(ref[1], vars, seen) : raw;
}

function hexToRgb(hex: string): [number, number, number] {
  const clean = hex.replace('#', '');
  const full = clean.length === 3 ? clean.split('').map(c => c + c).join('') : clean.slice(0, 6);
  return [
    parseInt(full.slice(0, 2), 16),
    parseInt(full.slice(2, 4), 16),
    parseInt(full.slice(4, 6), 16),
  ];
}

function relativeLuminance(hex: string): number {
  const [r, g, b] = hexToRgb(hex).map(v => {
    const s = v / 255;
    return s <= 0.03928 ? s / 12.92 : Math.pow((s + 0.055) / 1.055, 2.4);
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrastRatio(a: string, b: string): number {
  const l1 = relativeLuminance(a);
  const l2 = relativeLuminance(b);
  return (Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05);
}

describe('Studio UI guardrails', () => {
  const appTsxFiles = collectTsxFiles(srcRoot, rel => rel === 'ui.tsx');

  it('uses shared primitives without raw controls, inline <style>, unstyled buttons, or clickable div/span', () => {
    for (const file of appTsxFiles) {
      const code = readFileSync(file, 'utf8');
      const rel = relative(srcRoot, file).replace(/\\/g, '/');
      expect(code, `${rel}: raw form/button/details element`).not.toMatch(/<(?:input|select|textarea|button|details)\b/);
      expect(code, `${rel}: inline <style> tag`).not.toMatch(/<style\b/);
      expect(code, `${rel}: variant="unstyled"`).not.toMatch(/variant\s*=\s*["']unstyled["']/);
      expect(code, `${rel}: clickable <div> or <span>`).not.toMatch(/<(?:div|span)\b[^>]*\bonClick\s*=/);
    }
  });

  it('uses design tokens instead of hardcoded colors in TSX and styles.css', () => {
    for (const file of appTsxFiles) {
      const code = readFileSync(file, 'utf8');
      const rel = relative(srcRoot, file).replace(/\\/g, '/');
      expect(code, `${rel}: hardcoded hex/rgb color`).not.toMatch(/#[0-9a-fA-F]{3,8}\b|rgba?\(/);
    }
    const styles = readFileSync(join(srcRoot, 'styles.css'), 'utf8');
    expect(styles, 'styles.css: hardcoded hex/rgb color').not.toMatch(/#[0-9a-fA-F]{3,8}\b|rgba?\(/);
  });

  it('restricts inline style={{}} to the dynamic geometry allowlist', () => {
    const allowed = new Set([
      'components/GameplayPreview.tsx',
      'components/ThemePicture.tsx',
      'pages/GameAddonPage.tsx',
      'pages/MarketplacePage.tsx',
      'pages/controller/InputResponse.tsx',
      'pages/voice/VoiceWaveform.tsx',
    ]);
    for (const file of appTsxFiles) {
      const rel = relative(srcRoot, file).replace(/\\/g, '/');
      if (allowed.has(rel)) continue;
      const code = readFileSync(file, 'utf8');
      expect(code, `${rel}: unexpected inline style={{}}`).not.toMatch(/style\s*=\s*\{\{/);
    }
  });

  it('enforces >=14px font sizes, clean weights, tokenized radii, and consolidated breakpoints', () => {
    const cssFiles = [
      join(srcRoot, 'styles.css'),
      resolve(desktopUiRoot, '../Viewer/viewer.css'),
      resolve(desktopUiRoot, '../Vision/DiagnosticReview.html'),
    ];
    for (const file of cssFiles) {
      const content = readFileSync(file, 'utf8');
      for (const match of content.matchAll(/font-size:\s*([0-9]+(?:\.[0-9]+)?)px/gi)) {
        expect(Number(match[1]), `${file}: font-size ${match[0]}`).toBeGreaterThanOrEqual(14);
      }
    }

    const styles = readFileSync(join(srcRoot, 'styles.css'), 'utf8');
    expect(styles, 'styles.css: off-scale font weights 550/650').not.toMatch(/font-weight:\s*(?:550|650)\b/);

    for (const match of styles.matchAll(/border-radius:\s*([^;]+);/gi)) {
      const value = match[1].trim();
      expect(
        value,
        `styles.css: off-scale border-radius "${value}"`,
      ).toMatch(/^(0|50%|inherit|var\(--(?:radius-[a-z]+|control-radius)\)|0 0 var\(--radius-[a-z]+\) var\(--radius-[a-z]+\))$/);
    }

    const allowedBreakpoints = new Set(['1280px', '1080px', '880px', '640px']);
    for (const match of styles.matchAll(/@media\s*\((?:max|min)-width:\s*([0-9]+px)\)/gi)) {
      expect(allowedBreakpoints.has(match[1]), `styles.css: unexpected breakpoint ${match[1]}`).toBe(true);
    }
  });

  it('keeps the topbar clean (media player, sounds, notifications, theme and Xbox account buttons only, no Stop all, Player Home, or Badge)', () => {
    const app = readFileSync(join(srcRoot, 'App.tsx'), 'utf8');
    const topbarMatch = app.match(/<div className="topbar-actions">([\s\S]*?)<\/div>/);
    expect(topbarMatch, 'App.tsx: missing .topbar-actions').toBeTruthy();
    const topbar = topbarMatch![1];
    expect(topbar).not.toMatch(/<Badge\b/);
    expect(topbar).not.toMatch(/Stop all|Player Home/i);
    expect(topbar).not.toMatch(/'Dark mode'|'Light mode'/);
    expect(topbar.match(/<Button\b/g)?.length).toBe(3);
    expect(topbar).toMatch(/sound-toggle[\s\S]*?<\/Button>\s*<NotificationCenter/);
    expect(topbar).toContain('theme-toggle');
    expect(topbar.match(/<NotificationCenter\b/g)?.length).toBe(1);
    expect(topbar.indexOf('<ProfileMenu')).toBeGreaterThan(topbar.indexOf('theme-toggle'));
  });

  it('passes WCAG AA text and 1.4.11 border contrast in light and dark themes', () => {
    const tokensCss = readFileSync(join(srcRoot, 'tokens.css'), 'utf8');
    const { light, dark } = parseTokenBlocks(tokensCss);

    // Installed themes must pass the same pairs. See StudioTheme.cs.
    const { contrast } = JSON.parse(readFileSync(join(studioRoot, 'tools/ui/tokens.json'), 'utf8'));
    const names = (pairs: [string, string][]) => pairs.map(([first, second]) => ['--' + first, '--' + second] as const);
    const textPairs = names(contrast.text), borderPairs = names(contrast.border);

    for (const [themeName, vars] of [['light', light], ['dark', dark]] as const) {
      for (const [fg, bg] of textPairs) {
        const ratio = contrastRatio(resolveVar(fg, vars), resolveVar(bg, vars));
        expect(ratio, `${themeName}: ${fg} on ${bg} (${ratio.toFixed(2)}:1)`).toBeGreaterThanOrEqual(4.5);
      }
      for (const [border, bg] of borderPairs) {
        const ratio = contrastRatio(resolveVar(border, vars), resolveVar(bg, vars));
        expect(ratio, `${themeName}: ${border} on ${bg} (${ratio.toFixed(2)}:1)`).toBeGreaterThanOrEqual(3.0);
      }
      expect(resolveVar('--button-disabled-bg', vars)).not.toBe(resolveVar('--state-off-bg', vars));
      expect(resolveVar('--button-disabled-bg', vars)).not.toBe(resolveVar('--accent', vars));
    }
  });

  it('keeps generated token outputs synchronized with tools/ui/tokens.json', () => {
    const out = execFileSync(process.execPath, [join(studioRoot, 'tools/ui/generate-tokens.mjs'), '--check'], {
      cwd: studioRoot,
      encoding: 'utf8',
    });
    expect(out).toContain('OK:');
  });

  it('uses Title Case for all tab labels', () => {
    const violations: string[] = [];
    for (const file of appTsxFiles) {
      const code = readFileSync(file, 'utf8');
      const rel = relative(srcRoot, file).replace(/\\/g, '/');
      for (const v of findTabTitleViolations(code, rel)) {
        violations.push(`${rel}:${v.line}: "${v.actual}" -> "${v.expected}"`);
      }
    }
    expect(violations, `Tab title capitalization issues (run node tools/ui/check-tab-titles.mjs --fix):\n${violations.join('\n')}`).toEqual([]);
  });
});
