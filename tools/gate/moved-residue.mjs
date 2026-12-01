// See moved-residue.sh.
import { readFileSync, readdirSync, existsSync, statSync } from 'node:fs';
import { join, relative, dirname, basename } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = process.argv[2] ?? '.';
const here = dirname(fileURLToPath(import.meta.url));
const namesFile = process.env.MOVED_NAMES ?? join(here, '..', '..', 'test', 'gate', 'moved-names.txt');
const allowFile = process.env.MOVED_ALLOW ?? join(here, '..', '..', 'test', 'gate', 'moved-residue-allow.txt');
const die = m => { console.error(`moved-residue: ${m}`); process.exit(2); };
const read = f => { if (!existsSync(f)) die(`${f} not found`); return readFileSync(f, 'utf8').replace(/^﻿/, '').split(/\r?\n/).filter(l => l.trim() && !l.trim().startsWith('#')); };

const names = read(namesFile).map(l => l.trim());
if (!names.length) die('no moved names');
// A whole identifier: not part of a longer one (letters, digits, underscore on either side).
const nameRe = new RegExp(`(?<![A-Za-z0-9_])(${names.map(n => n.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|')})(?![A-Za-z0-9_])`, 'g');

const problems = [];
const globRe = g => new RegExp('^' + g.replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*\*/g, '\u0000').replace(/\*/g, '[^/]*').replace(/\u0000/g, '.*') + '$');
const allow = read(allowFile).map(l => {
  // "<path glob>  <Name[,Name...] or *>  <reason>": the entry allows those names, and only those, in the files it matches.
  const m = /^(\S+)(?:\t+|\s{2,})(\S+)(?:\t+|\s{2,})(.+)$/.exec(l.replace(/\s+$/, ''));
  if (!m || !m[3].trim()) { problems.push(`allow list: '${l.trim()}' is not "<glob>  <names or *>  <reason>"`); return null; }
  const listed = m[2].split(',');
  if (listed.some(n => n !== '*' && !names.includes(n))) { problems.push(`allow list: '${m[1]}' names ${m[2]}, which is not a moved name`); return null; }
  return { glob: m[1], re: globRe(m[1]), hasSlash: m[1].includes('/'), names: listed, used: new Set() };
}).filter(Boolean);

const skip = new Set(['node_modules', 'bin', 'obj', 'dist', '.angular', '.git']);   // build output is the root build/ (Directory.Build.props), outside the scanned folders: no folder named build is skipped
function* walk(dir) {
  for (const n of readdirSync(dir)) {
    if (skip.has(n)) continue;
    const p = join(dir, n);
    if (statSync(p).isDirectory()) yield* walk(p); else yield p;
  }
}
const isComment = (line, col) => {
  const t = line.trimStart();
  if (/^(\/\/|\/\*|\*|#|<!--)/.test(t)) return true;
  const i = line.indexOf(' // ');
  return i >= 0 && i < col;
};

const hitFiles = new Set(); let hits = 0;
for (const top of ['src', 'console', 'deploy']) {
  const dir = join(root, top);
  if (!existsSync(dir)) continue;
  for (const file of walk(dir)) {
    const st = statSync(file);
    if (st.size > 5_000_000) continue;
    const buf = readFileSync(file);
    if (buf.subarray(0, 8000).includes(0)) continue;
    const rel = relative(root, file).replaceAll('\\', '/');
    // Historical migrations, their designers and the model snapshot name the tables and types of their time and are never rewritten.
    // Only the Data project's folder: a Migrations folder anywhere else is code like any other.
    if (rel.startsWith('src/Juice.Observability.Data/Migrations/')) continue;
    const lines = buf.toString('utf8').split(/\r?\n/);
    const found = [];
    lines.forEach((line, i) => { for (const m of line.matchAll(nameRe)) found.push({ line: i + 1, name: m[1], comment: isComment(line, m.index) }); });
    if (!found.length) continue;
    hitFiles.add(rel);
    const matching = allow.filter(a => a.re.test(a.hasSlash ? rel : basename(rel)));
    for (const f of found) {
      if (f.comment) continue;
      const entry = matching.find(a => a.names.includes('*') || a.names.includes(f.name));
      if (entry) { entry.used.add(entry.names.includes('*') ? '*' : f.name); continue; }
      problems.push(`${rel}:${f.line}: moved name ${f.name}${matching.length ? ' (the allow list covers this file for other names only)' : ''}`); hits++;
    }
  }
}
for (const a of allow) for (const n of a.names) if (!a.used.has(n)) problems.push(`allow list: '${a.glob}' ${n} matches no use of a moved name (stale entry)`);
if (problems.length) { console.error(problems.join('\n')); console.error(`moved-residue: ${hits} hit(s) outside the allowance, ${problems.length - hits} other problem(s)`); process.exit(1); }
console.log(`moved-residue: clean (${hitFiles.size} file(s) mention a moved name, all allowed)`);
