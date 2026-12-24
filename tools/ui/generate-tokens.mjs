import { readFileSync, writeFileSync } from 'node:fs';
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
  return `/* Generated from tools/ui/tokens.json — run: node tools/ui/generate-tokens.mjs --write */
:root {
  color-scheme: light;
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

function generateAppXamlBrushes() {
  const light = tokens.light;
  const dark = { ...tokens.light, ...tokens.dark };
  const brush = (key, hex, indent = '                    ') => `${indent}<SolidColorBrush x:Key="${key}" Color="${hex.toUpperCase()}"/>`;
  const pairs = [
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

const outputs = [];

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
