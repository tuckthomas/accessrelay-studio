import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const MINOR_WORDS = new Set([
  'a', 'an', 'and', 'as', 'at', 'but', 'by', 'for', 'from',
  'in', 'into', 'nor', 'of', 'on', 'onto', 'or', 'per', 'the', 'to', 'via', 'with',
]);

const SKIP_DIRS = new Set(['node_modules', 'dist', 'bin', 'obj', '.git', 'artifacts']);

/**
 * Convert a UI tab label to Title Case while preserving acronyms, brands, and hyphenated compounds
 * (e.g. "AI providers" -> "AI Providers", "Input & response" -> "Input & Response", "Add-ons" -> "Add-ons").
 */
export function toTitleCase(label) {
  const words = label.split(/(\s+)/);
  const wordIndices = [];
  for (let i = 0; i < words.length; i++) {
    if (words[i].trim().length > 0 && words[i] !== '&') wordIndices.push(i);
  }
  const firstIdx = wordIndices[0];
  const lastIdx = wordIndices[wordIndices.length - 1];

  return words.map((part, i) => {
    if (!part.trim() || part === '&') return part;
    const isEdge = i === firstIdx || i === lastIdx;
    if (!isEdge && MINOR_WORDS.has(part.toLowerCase())) {
      return part.toLowerCase();
    }
    const match = part.match(/^([^A-Za-z]*)([A-Za-z])([\s\S]*)$/);
    if (!match) return part;
    return match[1] + match[2].toUpperCase() + match[3];
  }).join('');
}

function skipString(code, start) {
  const quote = code[start];
  let i = start + 1;
  while (i < code.length) {
    const ch = code[i];
    if (ch === '\\') { i += 2; continue; }
    if (ch === quote) return i + 1;
    i++;
  }
  return code.length;
}

function skipCommentOrString(code, i) {
  const ch = code[i];
  const next = code[i + 1];
  if (ch === "'" || ch === '"' || ch === '`') return skipString(code, i);
  if (ch === '/' && next === '/') {
    const nl = code.indexOf('\n', i + 2);
    return nl === -1 ? code.length : nl + 1;
  }
  if (ch === '/' && next === '*') {
    const end = code.indexOf('*/', i + 2);
    return end === -1 ? code.length : end + 2;
  }
  return i;
}

function findMatchingDelim(code, openIdx, openChar, closeChar) {
  let depth = 0;
  let i = openIdx;
  while (i < code.length) {
    const next = skipCommentOrString(code, i);
    if (next !== i) { i = next; continue; }
    const ch = code[i];
    if (ch === openChar) depth++;
    else if (ch === closeChar) {
      depth--;
      if (depth === 0) return i;
    }
    i++;
  }
  return -1;
}

function lineNumberAt(code, offset) {
  let line = 1;
  for (let i = 0; i < offset; i++) {
    if (code[i] === '\n') line++;
  }
  return line;
}

function extractLabelsFromArray(code, arrayStart, arrayEnd) {
  const results = [];
  let i = arrayStart;
  while (i < arrayEnd) {
    const next = skipCommentOrString(code, i);
    if (next !== i) { i = next; continue; }
    if (code.startsWith('label', i)) {
      const prev = i > 0 ? code[i - 1] : '';
      const isIdentStart = /[A-Za-z0-9_$]/.test(prev);
      if (!isIdentStart) {
        let j = i + 5;
        while (j < arrayEnd && /\s/.test(code[j])) j++;
        if (code[j] === ':') {
          j++;
          while (j < arrayEnd && /\s/.test(code[j])) j++;
          const q = code[j];
          if (q === "'" || q === '"') {
            const strEnd = skipString(code, j);
            const rawContent = code.slice(j + 1, strEnd - 1);
            if (!rawContent.includes('\\')) {
              const expected = toTitleCase(rawContent);
              if (expected !== rawContent) {
                results.push({
                  start: j + 1,
                  end: strEnd - 1,
                  line: lineNumberAt(code, j),
                  quote: q,
                  actual: rawContent,
                  expected,
                });
              }
            }
            i = strEnd;
            continue;
          }
        }
      }
    }
    i++;
  }
  return results;
}

function findNamedArrayBounds(code, varName) {
  const escaped = varName.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const re = new RegExp(`\\b(?:const|let|var)\\s+${escaped}\\b(?:\\s*:\\s*[^=]+)?\\s*=\\s*\\[`, 'g');
  let match;
  while ((match = re.exec(code)) !== null) {
    const bracketIdx = match.index + match[0].length - 1;
    const endIdx = findMatchingDelim(code, bracketIdx, '[', ']');
    if (endIdx !== -1) return [bracketIdx, endIdx + 1];
  }
  return null;
}

/**
 * Find all non-Title-Case tab labels inside `<Tabs ... items={...} />` in the given source text.
 */
export function findTabTitleViolations(code, filePath = '') {
  const violations = [];
  const seenOffsets = new Set();
  const tagRe = /<Tabs\b/g;
  let match;

  while ((match = tagRe.exec(code)) !== null) {
    // Find end of opening <Tabs ...> tag (ignoring > inside strings/comments/braces).
    let i = match.index + match[0].length;
    let itemsExpr = null;
    while (i < code.length) {
      const next = skipCommentOrString(code, i);
      if (next !== i) { i = next; continue; }
      if (code[i] === '{') {
        const closeBrace = findMatchingDelim(code, i, '{', '}');
        if (closeBrace === -1) break;
        i = closeBrace + 1;
        continue;
      }
      if (code.startsWith('items', i)) {
        const prev = i > 0 ? code[i - 1] : '';
        if (!/[A-Za-z0-9_$]/.test(prev)) {
          let j = i + 5;
          while (j < code.length && /\s/.test(code[j])) j++;
          if (code[j] === '=') {
            j++;
            while (j < code.length && /\s/.test(code[j])) j++;
            if (code[j] === '{') {
              const closeBrace = findMatchingDelim(code, j, '{', '}');
              if (closeBrace !== -1) {
                itemsExpr = { start: j + 1, end: closeBrace };
                i = closeBrace + 1;
                continue;
              }
            }
          }
        }
      }
      if (code[i] === '>') break;
      i++;
    }

    if (!itemsExpr) continue;
    const rawExpr = code.slice(itemsExpr.start, itemsExpr.end);
    const trimmedExpr = rawExpr.trim();
    let labelViolations = [];

    if (trimmedExpr.startsWith('[')) {
      labelViolations = extractLabelsFromArray(code, itemsExpr.start, itemsExpr.end);
    } else if (/^[A-Za-z_$][A-Za-z0-9_$]*$/.test(trimmedExpr)) {
      const bounds = findNamedArrayBounds(code, trimmedExpr);
      if (bounds) {
        labelViolations = extractLabelsFromArray(code, bounds[0], bounds[1]);
      }
    }

    for (const v of labelViolations) {
      if (seenOffsets.has(v.start)) continue;
      seenOffsets.add(v.start);
      violations.push({ file: filePath, ...v });
    }
  }

  return violations.sort((a, b) => a.start - b.start);
}

/**
 * Auto-correct all non-Title-Case tab labels in the given source text.
 */
export function fixTabTitles(code, filePath = '') {
  const violations = findTabTitleViolations(code, filePath);
  if (violations.length === 0) return { code, fixed: [] };

  let updated = code;
  for (let i = violations.length - 1; i >= 0; i--) {
    const v = violations[i];
    updated = updated.slice(0, v.start) + v.expected + updated.slice(v.end);
  }
  return { code: updated, fixed: violations };
}

function escapeRegExp(s) {
  return s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

function fixTestTabQueries(testCode, replacements) {
  let updated = testCode;
  let changed = false;
  for (const [actual, expected] of replacements) {
    // Match getByRole/findByRole/queryByRole('tab', { name: 'Actual' ... }) or regex /^Actual/
    const strRe = new RegExp(
      `((?:getByRole|findByRole|queryByRole)\\(\\s*['"]tab['"]\\s*,\\s*\\{[^}]*\\bname\\s*:\\s*)(['"])${escapeRegExp(actual)}\\2`,
      'g',
    );
    const nextStr = updated.replace(strRe, `$1$2${expected}$2`);
    if (nextStr !== updated) { updated = nextStr; changed = true; }

    const regexRe = new RegExp(
      `((?:getByRole|findByRole|queryByRole)\\(\\s*['"]tab['"]\\s*,\\s*\\{[^}]*\\bname\\s*:\\s*/\\^?)${escapeRegExp(actual)}(\\$?/[a-z]*)`,
      'g',
    );
    const nextRegex = updated.replace(regexRe, `$1${expected}$2`);
    if (nextRegex !== updated) { updated = nextRegex; changed = true; }
  }
  return { code: updated, changed };
}

function isSourceUiFile(filePath) {
  return (filePath.endsWith('.tsx') || filePath.endsWith('.ts')) &&
    !filePath.endsWith('.test.tsx') &&
    !filePath.endsWith('.test.ts') &&
    !filePath.endsWith('.spec.tsx') &&
    !filePath.endsWith('.spec.ts');
}

function isTestUiFile(filePath) {
  return /\.(?:test|spec)\.(?:ts|tsx)$/.test(filePath);
}

function collectFiles(dir, predicate) {
  const out = [];
  if (!existsSync(dir)) return out;
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    if (entry.isDirectory()) {
      if (SKIP_DIRS.has(entry.name)) continue;
      out.push(...collectFiles(path.join(dir, entry.name), predicate));
    } else if (predicate(entry.name)) {
      out.push(path.join(dir, entry.name));
    }
  }
  return out;
}

function findTestRootsForSourceRoot(sourceRoot) {
  const roots = new Set();
  const abs = path.resolve(sourceRoot);
  roots.add(abs);
  // Also include sibling e2e/ folder for DesktopUi (src/ -> ../e2e) and tests/ui for plugins.
  const parent = path.dirname(abs);
  if (path.basename(abs) === 'src' && existsSync(path.join(parent, 'e2e'))) {
    roots.add(path.join(parent, 'e2e'));
  }
  return [...roots];
}

function getStagedUiFiles() {
  const out = execFileSync('git', ['diff', '--cached', '--name-only', '--diff-filter=ACMR'], { encoding: 'utf8' });
  return out.split(/\r?\n/).map(s => s.trim()).filter(s => s && isSourceUiFile(s));
}

function getUnstagedFiles() {
  const out = execFileSync('git', ['diff', '--name-only'], { encoding: 'utf8' });
  return new Set(out.split(/\r?\n/).map(s => s.trim().replace(/\\/g, '/')).filter(Boolean));
}

function runCli() {
  const args = process.argv.slice(2);
  const doFix = args.includes('--fix');
  const stagedOnly = args.includes('--staged');
  const roots = [];
  for (let i = 0; i < args.length; i++) {
    if (args[i] === '--root' && args[i + 1]) {
      roots.push(args[++i]);
    }
  }

  const cwd = process.cwd();
  let sourceFiles;
  let testRoots = [];

  if (stagedOnly) {
    sourceFiles = getStagedUiFiles().map(rel => path.resolve(cwd, rel));
    testRoots = [cwd];
  } else {
    const scanRoots = roots.length > 0 ? roots : ['src/AccessRelayStudio/DesktopUi/src'];
    sourceFiles = [];
    for (const r of scanRoots) {
      const abs = path.resolve(cwd, r);
      sourceFiles.push(...collectFiles(abs, isSourceUiFile));
      for (const tr of findTestRootsForSourceRoot(abs)) testRoots.push(tr);
    }
  }

  const unstaged = stagedOnly ? getUnstagedFiles() : new Set();
  const display = f => path.relative(cwd, f).replace(/\\/g, '/');

  let totalViolations = 0;
  let blockedPartial = false;
  const replacements = new Map();

  for (const file of sourceFiles) {
    if (!existsSync(file)) continue;
    const code = readFileSync(file, 'utf8');
    const rel = display(file);
    if (doFix) {
      const { code: updated, fixed } = fixTabTitles(code, rel);
      if (fixed.length === 0) continue;
      if (stagedOnly && unstaged.has(rel)) {
        blockedPartial = true;
        for (const v of fixed) {
          console.error(`${rel}:${v.line}: "${v.actual}" -> "${v.expected}" (partially staged; fix manually)`);
        }
        totalViolations += fixed.length;
        continue;
      }
      writeFileSync(file, updated, 'utf8');
      if (stagedOnly) {
        execFileSync('git', ['add', '--', rel], { stdio: 'inherit' });
      }
      for (const v of fixed) {
        replacements.set(v.actual, v.expected);
        console.log(`FIXED ${rel}:${v.line}: "${v.actual}" -> "${v.expected}"`);
      }
    } else {
      const violations = findTabTitleViolations(code, rel);
      for (const v of violations) {
        console.error(`${rel}:${v.line}: "${v.actual}" -> "${v.expected}"`);
      }
      totalViolations += violations.length;
    }
  }

  if (doFix && replacements.size > 0) {
    const testFiles = new Set();
    for (const tr of testRoots) {
      for (const tf of collectFiles(tr, isTestUiFile)) testFiles.add(tf);
    }
    for (const tf of testFiles) {
      const rel = display(tf);
      if (stagedOnly && unstaged.has(rel)) continue;
      const orig = readFileSync(tf, 'utf8');
      const { code: next, changed } = fixTestTabQueries(orig, replacements);
      if (!changed) continue;
      writeFileSync(tf, next, 'utf8');
      if (stagedOnly) {
        // Only auto-stage test files that were already staged or clean.
        try { execFileSync('git', ['add', '--', rel], { stdio: 'inherit' }); } catch { }
      }
      console.log(`FIXED TEST ${rel}`);
    }
  }

  if (doFix) {
    if (blockedPartial) {
      process.exitCode = 1;
    } else if (replacements.size === 0) {
      console.log('OK: All tab titles use Title Case.');
    }
    return;
  }

  if (totalViolations > 0) {
    console.error(`\nFound ${totalViolations} tab title capitalization issue(s). Run with --fix to auto-correct.`);
    process.exitCode = 1;
  } else {
    console.log('OK: All tab titles use Title Case.');
  }
}

const isMain = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);
if (isMain) runCli();
