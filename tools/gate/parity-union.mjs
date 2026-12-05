// See parity-union.sh.
import { readFileSync, readdirSync, existsSync, statSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const args = process.argv.slice(2);
const die = (msg, code = 2) => { console.error(`parity-union: ${msg}`); process.exit(code); };
const here = dirname(fileURLToPath(import.meta.url));

const lines = file => {
  if (!existsSync(file)) die(`${file} not found`);
  return readFileSync(file, 'utf8').replace(/^﻿/, '').split(/\r?\n/).map(l => l.replace(/\s+$/, '')).filter(l => l && !l.startsWith('#'));
};
function* trxFiles(dir) {
  if (!existsSync(dir) || !statSync(dir).isDirectory()) die(`${dir} is not a directory`);
  for (const n of readdirSync(dir)) {
    const p = join(dir, n);
    if (statSync(p).isDirectory()) yield* trxFiles(p); else if (/\.trx$/i.test(n)) yield p;
  }
}
const attr = (s, name) => { const m = new RegExp(`\\b${name}="([^"]*)"`).exec(s); return m ? m[1].replace(/&quot;/g, '"').replace(/&apos;/g, "'").replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&amp;/g, '&') : null; };

// name -> {passed, failed, skipped}. A result is keyed by "Class.Method": the trx's name without its arguments and its namespace.
function readTrx(dirs) {
  const results = new Map();
  for (const dir of dirs) {
    const files = [...trxFiles(dir)];
    if (!files.length) die(`${dir} holds no .trx file`);
    for (const file of files) {
      const xml = readFileSync(file, 'utf8');
      // A [Theory(DisplayName=...)] row's testName is its display name, so the method it ran comes from its UnitTest definition.
      const methods = new Map();
      for (const u of xml.matchAll(/<UnitTest\b([^>]*)>([\s\S]*?)<\/UnitTest>/g)) {
        const tm = /<TestMethod\b[^>]*>/.exec(u[2]);
        const id = attr(u[1], 'id'), cls = tm && attr(tm[0], 'className'), method = tm && attr(tm[0], 'name');
        // Class.Method: the innermost class, as make-baseline.mjs names a test.
        if (id && cls && method) methods.set(id, `${cls.split(/[.+]/).pop()}.${method}`);
      }
      for (const m of xml.matchAll(/<UnitTestResult\b[^>]*>/g)) {
        const name = attr(m[0], 'testName'), outcome = attr(m[0], 'outcome');
        if (!name) continue;
        const key = methods.get(attr(m[0], 'testId')) ?? name.replace(/\(.*$/s, '').trim().split('.').slice(-2).join('.');
        const r = results.get(key) ?? { passed: 0, failed: 0, skipped: 0 };
        if (outcome === 'Passed') r.passed++; else if (outcome === 'Failed' || outcome === 'Error' || outcome === 'Timeout' || outcome === 'Aborted') r.failed++; else r.skipped++;
        results.set(key, r);
      }
    }
  }
  return results;
}

if (args[0] === '--list') {
  const [, repo, ...dirs] = args;
  if (!repo || !dirs.length) die('usage: parity-union.sh --list <repo> <trx dir>...');
  for (const [name, r] of [...readTrx(dirs)].sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))) if (r.passed > 0 && r.failed === 0) console.log(`${name}\t${repo}`);
  process.exit(0);
}

const sep = args.indexOf('--');
if (sep < 2) die('usage: parity-union.sh <baseline.txt> <trx dir>... -- <parity list>...');
const baseline = [...new Set(lines(args[0]))];
const trxDirs = args.slice(1, sep), parityFiles = args.slice(sep + 1);
const strict = process.env.STRICT === '1';
const retiredFile = process.env.RETIRED ?? join(here, '..', '..', 'test', 'gate', 'retired.txt');

const results = readTrx(trxDirs);
const parity = new Map();
for (const f of parityFiles) for (const l of lines(f)) {
  const [name, repo] = l.split('\t');
  if (!name || !repo?.trim()) die(`${f}: '${l}' is not "name<TAB>repo"`, 1);
  parity.set(name.trim(), repo.trim());
}
const retired = new Map(), problems = [];
for (const l of lines(retiredFile)) {
  const m = /^(\S+)(?:\t+|\s{2,})(.+)$/.exec(l);
  if (!m || !m[2].trim()) problems.push(`retired.txt: '${l.trim()}' has no reason`); else retired.set(m[1], m[2].trim());
}
for (const name of retired.keys()) if (!baseline.includes(name)) problems.push(`retired.txt: '${name}' is not in the baseline (stale entry)`);

const missed = [], counts = { trx: 0, parity: 0, retired: 0 };
for (const name of baseline) {
  const r = results.get(name);
  if (r && r.failed > 0) { missed.push(`${name}: failed (${r.failed} row(s))`); continue; }
  if (r && r.passed > 0 && !(strict && r.skipped > 0)) { counts.trx++; continue; }
  if (parity.has(name)) { counts.parity++; continue; }
  if (retired.has(name)) { counts.retired++; continue; }
  missed.push(r ? `${name}: ${r.passed > 0 ? 'some rows skipped under STRICT' : 'only skipped'}` : `${name}: in no trx, no parity list, not retired`);
}
console.log(`baseline ${baseline.length}: passed in a trx ${counts.trx}, in a private parity list ${counts.parity}, retired with a reason ${counts.retired}, missed ${missed.length}${strict ? ' (STRICT)' : ''}`);
for (const p of problems) console.error(p);
for (const m of missed) console.error(`MISSED ${m}`);
process.exit(missed.length || problems.length ? 1 : 0);
