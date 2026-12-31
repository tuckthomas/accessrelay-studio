import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const checkOnly = process.argv.includes('--check');
const tokens = JSON.parse(readFileSync(path.join(root, 'tools/ui/tokens.json'), 'utf8'));

function resolveHex(map, key) {
  let value = map[key];
  for (let i = 0; i < 6 && typeof value === 'string'; i++) {
    const match = /^var\(--([\w-]+)\)$/.exec(value);
    if (!match) break;
    value = map[match[1]] ?? tokens.light[match[1]] ?? value;
  }
  return value;
}

const cssLines = (map) => Object.entries(map).map(([k, v]) => `  --${k}: ${v};`).join('\n');

function generateTokensCss() {
  const stats = tokens.native.playerStatsBackground;
  return `/* Generated from tools/ui/tokens.json — run: node tools/ui/generate-tokens.mjs --write */
:root {
  color-scheme: light;
  --player-stats-background: #${stats.slice(3)}${stats.slice(1, 3)};
${cssLines(tokens.scales)}
${cssLines(tokens.light)}
}

:root[data-theme="dark"] {
  color-scheme: dark;
${cssLines(tokens.dark)}
}
`;
}

function replaceBlock(filePath, beginMarker, endMarker, replacement) {
  const fullPath = path.join(root, filePath);
  const current = readFileSync(fullPath, 'utf8');
  const eol = current.includes('\r\n') ? '\r\n' : '\n';
  const start = current.indexOf(beginMarker);
  const end = current.indexOf(endMarker);
  if (start === -1 || end === -1 || end < start) {
    throw new Error(`Missing marker block (${beginMarker} ... ${endMarker}) in ${filePath}`);
  }
  const normalizedReplacement = replacement.replace(/\r?\n/g, eol);
  const updated = current.slice(0, start + beginMarker.length) + eol + normalizedReplacement + eol + current.slice(end);
  return { fullPath, current, updated };
}

const appBrushes = [
  ['StudioBackground', 'canvas'],
  ['StudioSurface', 'surface'],
  ['StudioSurfaceRaised', 'surface-raised'],
  ['StudioBorder', 'line'],
  ['StudioInk', 'ink'],
  ['StudioMuted', 'muted'],
  ['StudioAccent', 'accent'],
  ['StudioDanger', 'danger'],
  ['StudioDangerBackground', 'danger-bg'],
];

function generateAppXamlBrushes() {
  const light = tokens.light;
  const dark = { ...tokens.light, ...tokens.dark };
  const pairs = appBrushes;
  const brush = (key, hex, indent = '                    ') => `${indent}<SolidColorBrush x:Key="${key}" Color="${hex.toUpperCase()}"/>`;
  return `            <ResourceDictionary.ThemeDictionaries>
                <ResourceDictionary x:Key="Light">
${pairs.map(([k, v]) => brush(k, resolveHex(light, v))).join('\n')}
                </ResourceDictionary>
                <ResourceDictionary x:Key="Dark">
${pairs.map(([k, v]) => brush(k, resolveHex(dark, v))).join('\n')}
                </ResourceDictionary>
                <ResourceDictionary x:Key="HighContrast">
                    <SolidColorBrush x:Key="StudioBackground" Color="{ThemeResource SystemColorWindowColor}"/>
                    <SolidColorBrush x:Key="StudioSurface" Color="{ThemeResource SystemColorWindowColor}"/>
                    <SolidColorBrush x:Key="StudioSurfaceRaised" Color="{ThemeResource SystemColorWindowColor}"/>
                    <SolidColorBrush x:Key="StudioBorder" Color="{ThemeResource SystemColorWindowTextColor}"/>
                    <SolidColorBrush x:Key="StudioInk" Color="{ThemeResource SystemColorWindowTextColor}"/>
                    <SolidColorBrush x:Key="StudioMuted" Color="{ThemeResource SystemColorWindowTextColor}"/>
                    <SolidColorBrush x:Key="StudioAccent" Color="{ThemeResource SystemColorHighlightColor}"/>
                    <SolidColorBrush x:Key="StudioDanger" Color="{ThemeResource SystemColorWindowTextColor}"/>
                    <SolidColorBrush x:Key="StudioDangerBackground" Color="{ThemeResource SystemColorButtonFaceColor}"/>
                </ResourceDictionary>
            </ResourceDictionary.ThemeDictionaries>`;
}

function generatePlayerBrushes() {
  const dark = { ...tokens.light, ...tokens.dark };
  return `                    <ResourceDictionary x:Key="Default">
                        <SolidColorBrush x:Key="RailBrush" Color="${resolveHex(dark, 'surface-elevated').toUpperCase()}"/>
                        <SolidColorBrush x:Key="OptionBrush" Color="${resolveHex(dark, 'surface').toUpperCase()}"/>
                        <SolidColorBrush x:Key="LeaveBrush" Color="${tokens.native.playerLeaveBrush.toUpperCase()}"/>
                        <SolidColorBrush x:Key="PlayerInk" Color="${resolveHex(dark, 'ink').toUpperCase()}"/>
                        <SolidColorBrush x:Key="PlayerStatsInk" Color="${resolveHex(dark, 'on-media').toUpperCase()}"/>
                        <SolidColorBrush x:Key="PlayerStatsBackground" Color="${tokens.native.playerStatsBackground.toUpperCase()}"/>
                        <SolidColorBrush x:Key="SubjectOutline" Color="${resolveHex(dark, 'roi-meter').toUpperCase()}"/>
                        <SolidColorBrush x:Key="SignalOutline" Color="${resolveHex(dark, 'roi-feedback').toUpperCase()}"/>
                        <SolidColorBrush x:Key="FeedbackOutline" Color="${resolveHex(dark, 'roi-identity').toUpperCase()}"/>
                        <SolidColorBrush x:Key="PoseOutline" Color="${tokens.native.poseOutline.toUpperCase()}"/>
                        <SolidColorBrush x:Key="PoseDefenderOutline" Color="${tokens.native.poseDefenderOutline.toUpperCase()}"/>
                        <SolidColorBrush x:Key="PoseTeammateOutline" Color="${tokens.native.poseTeammateOutline.toUpperCase()}"/>
                        <SolidColorBrush x:Key="PlayerButtonHoverBrush" Color="${tokens.native.playerButtonHoverBrush.toUpperCase()}"/>
                        <SolidColorBrush x:Key="PlayerButtonPressedBrush" Color="${tokens.native.playerButtonPressedBrush.toUpperCase()}"/>
                        <SolidColorBrush x:Key="PlayerModalBackdropBrush" Color="${tokens.native.playerModalBackdropBrush.toUpperCase()}"/>
                        <SolidColorBrush x:Key="PlayerActionBrush" Color="${tokens.native.playerActionBrush.toUpperCase()}"/>
                    </ResourceDictionary>`;
}

function generateDiagnosticCssVars() {
  const dark = { ...tokens.light, ...tokens.dark };
  const keys = [
    'canvas', 'surface', 'surface-raised', 'surface-elevated', 'line', 'line-strong',
    'ink', 'muted', 'accent', 'focus', 'danger', 'warning', 'success',
    'button-secondary-bg', 'button-secondary-border', 'button-secondary-text', 'button-secondary-hover',
    'button-disabled-bg', 'button-disabled-border', 'button-disabled-text',
  ];
  const scaleKeys = ['radius-md', 'radius-lg', 'text-sm', 'text-base', 'text-xl', 'text-2xl'];
  return `:root{color-scheme:dark;${scaleKeys.map(k => `--${k}:${tokens.scales[k]}`).join(';')};${keys.map(k => `--${k}:${resolveHex(dark, k)}`).join(';')};}`;
}

// Shadows and layout stay Studio's own, so an installed theme can only change these colors.
const themeColors = Object.keys(tokens.light).filter(name => !name.startsWith('shadow-') && name !== 'surface-elevated-shadow');
function themeColor(value) {
  if (value === 'transparent') return '#00000000';
  const rgba = /^rgba\((\d+), (\d+), (\d+), ([\d.]+)\)$/.exec(value);
  if (rgba) return '#' + [rgba[1], rgba[2], rgba[3], Math.round(rgba[4] * 255)].map(part => Number(part).toString(16).padStart(2, '0')).join('');
  if (!/^(?:#[0-9a-f]{6}(?:[0-9a-f]{2})?|var\(--[a-z0-9-]+\))$/i.test(value)) throw new Error('Unsupported theme color: ' + value);
  return value;
}

function generateThemeColorsCs() {
  const map = (name, source) => `    internal static readonly FrozenDictionary<string, string> ${name} = new Dictionary<string, string>
    {
${themeColors.map(key => `        ["${key}"] = "${themeColor(source[key])}",`).join('\n')}
    }.ToFrozenDictionary();`;
  const pairs = (name, list) => `    internal static readonly (string, string)[] ${name} =
    [
${list.map(([first, second]) => `        ("${first}", "${second}"),`).join('\n')}
    ];`;
  return `// Generated from tools/ui/tokens.json. Run: node tools/ui/generate-tokens.mjs --write
using System.Collections.Frozen;

namespace AccessRelayStudio.Core;

internal static class StudioThemeColors
{
${map('Light', tokens.light)}

${map('Dark', { ...tokens.light, ...tokens.dark })}

    // The first color must be readable on the second.
${pairs('TextContrast', tokens.contrast.text)}

    // The first color must stand out from the second.
${pairs('BorderContrast', tokens.contrast.border)}

    // Brushes in App.xaml and the color each one follows.
${pairs('AppBrushes', appBrushes)}
}
`;
}

// The small pictures of the built-in themes in Settings.
const previewColors = ['canvas', 'surface', 'surface-elevated', 'line', 'ink', 'muted', 'accent', 'nav-active', 'danger-bg', 'danger'];
function generateBuiltInThemesTs() {
  const pick = map => previewColors.map(key => `    '${key}': '${resolveHex(map, key)}',`).join('\n');
  return `// Generated from tools/ui/tokens.json. Run: node tools/ui/generate-tokens.mjs --write
export const builtInColors: Record<'light' | 'dark', Record<string, string>> = {
  light: {
${pick(tokens.light)}
  },
  dark: {
${pick({ ...tokens.light, ...tokens.dark })}
  },
};
`;
}

const outputs = [];

function wholeFile(name, text) {
  const fullPath = path.join(root, name);
  const current = existsSync(fullPath) ? readFileSync(fullPath, 'utf8') : '';
  outputs.push({ name, fullPath, current, updated: current.includes('\r\n') ? text.replace(/\n/g, '\r\n') : text });
}
wholeFile('src/AccessRelayStudio/Core/StudioThemeColors.cs', generateThemeColorsCs());
wholeFile('src/AccessRelayStudio/DesktopUi/src/built-in-themes.ts', generateBuiltInThemesTs());

const tokensCssPath = path.join(root, 'src/AccessRelayStudio/DesktopUi/src/tokens.css');
const tokensCssCurrent = readFileSync(tokensCssPath, 'utf8');
const tokensCssNext = generateTokensCss().replace(/\r?\n/g, tokensCssCurrent.includes('\r\n') ? '\r\n' : '\n');
outputs.push({ name: 'src/AccessRelayStudio/DesktopUi/src/tokens.css', fullPath: tokensCssPath, current: tokensCssCurrent, updated: tokensCssNext });

outputs.push({
  name: 'src/AccessRelayStudio/App.xaml',
  ...replaceBlock('src/AccessRelayStudio/App.xaml', '<!-- BEGIN GENERATED TOKENS -->', '<!-- END GENERATED TOKENS -->', generateAppXamlBrushes()),
});

for (const name of ['src/AccessRelayStudio/Desktop/DesktopXboxPlayer.xaml', 'src/AccessRelayStudio/Desktop/DesktopGameNoticeWindow.xaml'])
  outputs.push({
    name,
    ...replaceBlock(name, '<!-- BEGIN GENERATED TOKENS -->', '<!-- END GENERATED TOKENS -->', generatePlayerBrushes()),
  });

outputs.push({
  name: 'src/AccessRelayStudio/Vision/DiagnosticReview.html',
  ...replaceBlock('src/AccessRelayStudio/Vision/DiagnosticReview.html', '/* BEGIN GENERATED TOKENS */', '/* END GENERATED TOKENS */', generateDiagnosticCssVars()),
});

const stale = outputs.filter(o => o.current !== o.updated);
if (checkOnly) {
  if (stale.length) {
    console.error('Token drift detected in:\n' + stale.map(s => '  - ' + s.name).join('\n'));
    console.error('Run: node tools/ui/generate-tokens.mjs --write');
    process.exit(1);
  }
  console.log('OK: all generated token files are up to date.');
} else {
  for (const out of stale) {
    writeFileSync(out.fullPath, out.updated, 'utf8');
    console.log('Updated ' + out.name);
  }
  if (!stale.length) console.log('All generated token files already up to date.');
}
