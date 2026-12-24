// Release notes live in docs/releases. This turns them into Studio's Change Log and the GitHub release text.
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const studio = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const project = 'src/AccessRelayStudio/AccessRelayStudio.csproj';
const releases = 'docs/releases';
const repository = 'https://github.com/tuckthomas/accessrelay-studio';
const versionPattern = /^\d+\.\d+\.\d+(-beta\.\d+)?$/;
// Keep in step with FindLocalChangesAsync in StudioUpdateService.cs. Notes, tests and checks are not part of the app.
const appPaths = ['src', 'tools/desktop', ':(exclude,glob)**/*Verification/**', ':(exclude,glob)**/e2e/**',
  ':(exclude,glob)**/*.test.ts*', ':(exclude,glob)**/*.md'];

const parts = version => {
  const [release, beta] = version.split('-beta.');
  return [...release.split('.').map(Number), beta === undefined ? Infinity : Number(beta)];
};
/** Sorts the newest version first. A stable release is newer than its betas. */
export function compareVersions(a, b) {
  const left = parts(a), right = parts(b);
  for (let i = 0; i < left.length; i++) if (left[i] !== right[i]) return right[i] > left[i] ? 1 : -1;
  return 0;
}

const notesPath = (root, version) => path.join(root, releases, `${version}.md`);
export function readVersion(root = studio) {
  const version = /<Version>([^<]+)<\/Version>/.exec(readFileSync(path.join(root, project), 'utf8'))?.[1];
  if (!version || !versionPattern.test(version)) throw new Error(`Cannot read the Studio version from ${project}.`);
  return version;
}

export function readReleases(root = studio) {
  return readdirSync(path.join(root, releases))
    .map(name => name.replace(/\.md$/, '')).filter(name => versionPattern.test(name)).sort(compareVersions)
    .map(version => {
      const text = readFileSync(notesPath(root, version), 'utf8').replace(/\r\n/g, '\n');
      const match = /^---\ndate: (\d{4}-\d{2}-\d{2})\n---\n([\s\S]*)$/.exec(text);
      if (!match || !match[2].trim()) throw new Error(`${releases}/${version}.md needs a date and release notes.`);
      return { version, date: match[1], notes: match[2].trim() };
    });
}

function git(root, ...args) {
  return execFileSync('git', args, { cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
}

/** App commits made after the commit that set this version, newest first. */
export function changesSince(root, version) {
  const base = git(root, 'log', '--reverse', '--format=%H', `-S<Version>${version}</Version>`, '--', project).split('\n')[0];
  if (!base) throw new Error(`No commit sets the Studio version to ${version}.`);
  const log = git(root, 'log', '--no-merges', '--format=%as%x09%s', `${base}..HEAD`, '--', ...appPaths);
  return log ? log.split('\n').map(line => {
    const tab = line.indexOf('\t');
    return { date: line.slice(0, tab), text: line.slice(tab + 1) };
  }) : [];
}

/** The change log shipped with the desktop interface. Only local builds list commits that are not released yet. */
export function buildChangeLog({ root = studio, local = false } = {}) {
  const version = readVersion(root);
  let unreleased = [], build = null;
  if (local) {
    // Missing history must not stop a local build.
    try { unreleased = changesSince(root, version); }
    catch (error) { console.warn(`The Change Log will not list local changes. ${error.message}`); }
  }
  if (local) {
    try {
      const [commit, date] = git(root, 'log', '-1', '--format=%H%n%cI').split('\n');
      build = { commit, date, edited: !!git(root, 'status', '--porcelain', '--', ...appPaths) };
    } catch { /* The Change Log says that the commit is unknown. */ }
  }
  return { version, local, build, unreleased, releases: readReleases(root) };
}

export function prepareRelease(root, version, date) {
  const current = readVersion(root);
  if (!versionPattern.test(version)) throw new Error('Use a version such as 1.9.0-beta.64 or 1.9.0.');
  if (compareVersions(version, current) >= 0) throw new Error(`Choose a version newer than ${current}.`);
  const file = notesPath(root, version);
  if (existsSync(file)) throw new Error(`${releases}/${version}.md already exists.`);
  const changes = changesSince(root, current);
  if (!changes.length) throw new Error(`The app has not changed since ${current}.`);
  writeFileSync(file, `---\ndate: ${date}\n---\n\n## Changes\n\n${changes.map(change => `- ${change.text}`).join('\n')}\n`);
  const source = path.join(root, project);
  writeFileSync(source, readFileSync(source, 'utf8').replace(`<Version>${current}</Version>`, `<Version>${version}</Version>`));
  return { file, changes: changes.length };
}

/** Rejects a release build whose Change Log does not match the reviewed notes for its version. */
export function checkPublished(root, file) {
  const expected = buildChangeLog({ root });
  if (expected.releases[0]?.version !== expected.version) {
    throw new Error(`Write ${releases}/${expected.version}.md before publishing. "node scripts/change-log.mjs prepare" drafts it with a new version.`);
  }
  if (file && JSON.stringify(JSON.parse(readFileSync(file, 'utf8'))) !== JSON.stringify(expected)) {
    throw new Error('The published Change Log differs from docs/releases. Build the desktop interface again from this checkout.');
  }
}

export function githubNotes(root, version, sha256) {
  if (!/^[0-9a-f]{64}$/.test(sha256)) throw new Error('Provide the SHA-256 of the release ZIP.');
  const all = readReleases(root);
  const index = all.findIndex(release => release.version === version);
  if (index < 0) throw new Error(`${releases}/${version}.md is missing.`);
  const previous = all[index + 1]?.version;
  return [all[index].notes, readFileSync(path.join(root, releases, 'installing.md'), 'utf8').replace(/\r\n/g, '\n').trim(),
    ...(previous ? [`[All changes since ${previous}](${repository}/compare/studio-v${previous}...studio-v${version})`] : []),
    `**Windows x64 ZIP SHA-256**  \n\`${sha256}\``].join('\n\n') + '\n';
}

function main([command, ...args]) {
  if (command === 'prepare' && args.length === 1) {
    const { file, changes } = prepareRelease(studio, args[0], new Date().toISOString().slice(0, 10));
    console.log(`Set the version to ${args[0]} and drafted ${path.relative(studio, file)} from ${changes} changes. Edit the notes, then commit both files.`);
  } else if (command === 'check' && args.length <= 1) {
    checkPublished(studio, args[0]);
    console.log('PASS The Change Log has notes for this version.');
  } else if (command === 'github' && args.length === 3) {
    writeFileSync(args[2], githubNotes(studio, args[0], args[1]));
  } else {
    throw new Error('Usage: change-log.mjs prepare <version> | check [published change-log.json] | github <version> <sha256> <output file>');
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try { main(process.argv.slice(2)); }
  catch (error) { console.error(error.message); process.exitCode = 1; }
}
