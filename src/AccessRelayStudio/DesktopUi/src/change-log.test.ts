import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { afterEach, beforeEach, expect, it } from 'vitest';
import { buildChangeLog, checkPublished, compareVersions, githubNotes, prepareRelease, readVersion } from '../../../../scripts/change-log.mjs';

let root: string;
const project = 'src/AccessRelayStudio/AccessRelayStudio.csproj';
const write = (name: string, text: string) => { mkdirSync(dirname(join(root, name)), { recursive: true }); writeFileSync(join(root, name), text); };
const git = (...args: string[]) => execFileSync('git', ['-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', '-c', 'commit.gpgSign=false', ...args], { cwd: root, stdio: 'pipe' });
const commit = (message: string) => { git('add', '-A'); git('commit', '-qm', message); };
const texts = (local = true) => buildChangeLog({ root, local }).unreleased.map((change: { text: string }) => change.text);

beforeEach(() => {
  root = mkdtempSync(join(tmpdir(), 'studio-change-log-'));
  git('init', '-q');
  write(project, '<Version>1.0.0-beta.9</Version>');
  write('docs/releases/1.0.0-beta.9.md', '---\ndate: 2026-01-02\n---\n\nNine.\n');
  write('docs/releases/installing.md', '## Installing\n\nRun it.\n');
  commit('Set the Studio version to 1.0.0-beta.9');
});
// On Windows the last Git file handle can briefly outlive the command.
afterEach(() => rmSync(root, { recursive: true, force: true, maxRetries: 4, retryDelay: 100 }));

it('sorts versions by number and puts a stable release above its betas', () => {
  expect(['1.0.0-beta.9', '1.0.0', '1.0.0-beta.10', '0.9.9'].sort(compareVersions)).toEqual(['1.0.0', '1.0.0-beta.10', '1.0.0-beta.9', '0.9.9']);
});

it('lists app commits only in local builds, and leaves out notes and tests', () => {
  write('src/App.tsx', '1'); commit('Add the first thing');
  write('src/App.test.tsx', '1'); commit('Test the first thing');
  write('README.md', '1'); commit('Describe the first thing');
  write('src/App.tsx', '2'); commit('Add the second thing');
  expect(texts()).toEqual(['Add the second thing', 'Add the first thing']);
  expect(texts(false)).toEqual([]);
  expect(buildChangeLog({ root })).toMatchObject({ local: false, build: null });
  const head = git('rev-parse', 'HEAD').toString().trim();
  expect(buildChangeLog({ root, local: true })).toMatchObject({ local: true, build: { commit: head, edited: false } });
  write('src/App.tsx', '3');
  expect(buildChangeLog({ root, local: true }).build).toMatchObject({ commit: head, edited: true });
});

it('drafts the next release, then accepts it for publishing and for GitHub', () => {
  write('src/App.tsx', '1'); commit('Add a thing');
  expect(() => prepareRelease(root, '1.0.0-beta.8', '2026-01-03')).toThrow('newer than');
  prepareRelease(root, '1.0.0-beta.10', '2026-01-03');
  expect(readVersion(root)).toBe('1.0.0-beta.10');
  expect(readFileSync(join(root, 'docs/releases/1.0.0-beta.10.md'), 'utf8')).toContain('- Add a thing\n');
  commit('Set the Studio version to 1.0.0-beta.10');
  expect(texts()).toEqual([]);
  const published = join(root, 'published.json');
  writeFileSync(published, JSON.stringify(buildChangeLog({ root })));
  checkPublished(root, published);
  const body = githubNotes(root, '1.0.0-beta.10', 'a'.repeat(64));
  for (const text of ['Add a thing', 'Run it.', 'studio-v1.0.0-beta.9...studio-v1.0.0-beta.10', 'a'.repeat(64)]) expect(body).toContain(text);
  write('docs/releases/1.0.0-beta.10.md', '---\ndate: 2026-01-03\n---\n\nReworded.\n');
  expect(() => checkPublished(root, published)).toThrow('differs');
});

it('refuses to publish a version without notes', () => {
  write(project, '<Version>1.0.0-beta.10</Version>');
  expect(() => checkPublished(root)).toThrow('1.0.0-beta.10.md');
});
