#!/usr/bin/env node
// Checks the documentation of this repository (core 2.0 M6, slice B):
//   1. every relative link and #anchor in README.md and docs/**/*.md (and the other tracked READMEs) resolves;
//   2. every feature README.md lists under "## Features" is named in docs/public-core.md (README features are a subset of the public core's).
// Run from anywhere: node tools/docs/check-doc-links.mjs [root]
// Links inside code spans and fenced code are ignored. An anchor matches the way GitHub makes it from a heading, compared without regard to case.
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import { dirname, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const SKIP_DIRS = new Set(['node_modules', 'bin', 'obj', 'dist', '.git', '.angular', '.claude', 'build']);

/** Markdown files under root, as absolute paths. */
export function markdownFiles(root) {
  const found = [];
  const walk = dir => {
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
      if (entry.isDirectory()) {
        if (!SKIP_DIRS.has(entry.name)) walk(join(dir, entry.name));
      } else if (entry.name.toLowerCase().endsWith('.md')) {
        found.push(join(dir, entry.name));
      }
    }
  };
  walk(root);
  return found;
}

/** The text with fenced code blocks and inline code spans blanked out (same length, so line numbers hold). */
export function stripCode(text) {
  const lines = text.split(/\r?\n/);
  let fence = null;
  const out = lines.map(line => {
    const m = /^\s{0,3}(`{3,}|~{3,})/.exec(line);
    if (fence) {
      if (m && m[1][0] === fence[0] && m[1].length >= fence.length && /^\s{0,3}[`~]+\s*$/.test(line)) fence = null;
      return '';
    }
    if (m) {
      fence = m[1];
      return '';
    }
    return line.replace(/(`+)(.+?)\1/g, (all) => ' '.repeat(all.length));
  });
  return out.join('\n');
}

/** GitHub's slug of a heading: lower case, markup and punctuation dropped, spaces to hyphens. */
export function slug(heading) {
  return heading
    .replace(/<[^>]*>/g, '')
    .replace(/!?\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/[`*_~]/g, '')
    .trim()
    .toLowerCase()
    .replace(/[^\p{L}\p{N}\p{M}\- _]/gu, '')
    .replace(/ /g, '-');
}

/** The set of anchors a markdown file offers: its headings (repeats get -1, -2, ...) and explicit id or name attributes. */
export function anchors(text) {
  const set = new Set();
  const seen = new Map();
  for (const line of stripCode(text).split('\n')) {
    const h = /^\s{0,3}#{1,6}\s+(.*?)\s*#*\s*$/.exec(line);
    if (h) {
      const base = slug(h[1]);
      const n = seen.get(base) ?? 0;
      seen.set(base, n + 1);
      set.add(n === 0 ? base : `${base}-${n}`);
    }
    for (const a of line.matchAll(/<a\s[^>]*?(?:id|name)="([^"]+)"/gi)) set.add(a[1].toLowerCase());
  }
  return set;
}

/** Link targets in a markdown text: [text](target "title"), <target>, and [ref]: target definitions. */
export function linksOf(text) {
  const links = [];
  const clean = stripCode(text);
  clean.split('\n').forEach((line, i) => {
    for (const m of line.matchAll(/\]\(\s*(<[^>]*>|[^)\s]*(?:\([^)\s]*\)[^)\s]*)*)(?:\s+(?:"[^"]*"|'[^']*'))?\s*\)/g)) {
      links.push({ line: i + 1, target: m[1].replace(/^<|>$/g, '') });
    }
    const def = /^\s{0,3}\[[^\]]+\]:\s*(<[^>]*>|\S+)/.exec(line);
    if (def) links.push({ line: i + 1, target: def[1].replace(/^<|>$/g, '') });
  });
  return links;
}

const external = t => /^[a-z][a-z0-9+.-]*:/i.test(t) || t.startsWith('//');

/** Problems of every markdown file under root: [{file, line, target, reason}]. */
export function checkLinks(root) {
  const problems = [];
  const cache = new Map();
  const anchorsOf = file => {
    if (!cache.has(file)) cache.set(file, anchors(readFileSync(file, 'utf8')));
    return cache.get(file);
  };
  for (const file of markdownFiles(root)) {
    const text = readFileSync(file, 'utf8');
    for (const { line, target } of linksOf(text)) {
      if (target === '' || external(target)) continue;
      const hash = target.indexOf('#');
      const rawPath = (hash < 0 ? target : target.slice(0, hash)).split('?')[0];
      const rawAnchor = hash < 0 ? '' : target.slice(hash + 1);
      let path, anchor;
      try {
        path = decodeURIComponent(rawPath);
        anchor = decodeURIComponent(rawAnchor).toLowerCase();
      } catch {
        problems.push({ file, line, target, reason: 'not a valid URL' });
        continue;
      }
      const dest = path === '' ? file : resolve(dirname(file), path);
      if (relative(root, dest).startsWith('..')) {
        problems.push({ file, line, target, reason: 'points outside the repository' });
        continue;
      }
      if (!existsSync(dest)) {
        problems.push({ file, line, target, reason: 'file not found' });
        continue;
      }
      if (anchor !== '' && statSync(dest).isFile() && dest.toLowerCase().endsWith('.md') && !anchorsOf(dest).has(anchor)) {
        problems.push({ file, line, target, reason: 'anchor not found' });
      }
    }
  }
  return problems;
}

/** The names of the features README lists under "## Features": the bold lead of each bullet. */
export function readmeFeatures(readme) {
  const names = [];
  let inside = false;
  for (const line of stripCode(readme).split('\n')) {
    if (/^##\s+Features\s*$/.test(line)) { inside = true; continue; }
    if (inside && /^#{1,2}\s/.test(line)) break;
    const m = inside ? /^\s*[-*]\s+\*\*([^*]+)\*\*/.exec(line) : null;
    if (m) names.push(m[1].trim());
  }
  return names;
}

/** Features README lists that docs/public-core.md doesn't name. */
export function checkFeatures(root) {
  const readme = join(root, 'README.md');
  const core = join(root, 'docs', 'public-core.md');
  const problems = [];
  if (!existsSync(readme)) return problems;
  const names = readmeFeatures(readFileSync(readme, 'utf8'));
  if (names.length === 0) problems.push({ file: readme, line: 1, target: '', reason: 'README has no "## Features" list' });
  if (!existsSync(core)) {
    if (names.length > 0) problems.push({ file: readme, line: 1, target: 'docs/public-core.md', reason: 'file not found' });
    return problems;
  }
  const coreText = readFileSync(core, 'utf8').toLowerCase();
  for (const name of names) {
    if (!coreText.includes(name.toLowerCase())) {
      problems.push({ file: readme, line: 1, target: name, reason: 'README feature is not named in docs/public-core.md' });
    }
  }
  return problems;
}

export function run(root) {
  const problems = [...checkLinks(root), ...checkFeatures(root)];
  for (const p of problems) {
    console.error(`${relative(root, p.file).split(sep).join('/')}:${p.line}: ${p.reason}: ${p.target}`);
  }
  if (problems.length > 0) console.error(`${problems.length} documentation problem(s).`);
  else console.log(`Documentation links and README features are consistent (${markdownFiles(root).length} markdown files).`);
  return problems.length === 0 ? 0 : 1;
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const root = resolve(process.argv[2] ?? join(dirname(fileURLToPath(import.meta.url)), '..', '..'));
  process.exit(run(root));
}
