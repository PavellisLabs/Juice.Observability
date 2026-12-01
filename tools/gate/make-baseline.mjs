// Writes the gate's baseline: the Class.Method name of every [Fact] and [Theory] of test/Juice.Observability.Tests at a commit, and
// journey:<name> for every console/e2e/*.mjs journey (not its helpers) there. test/gate/baseline-6c235c4p.txt is this at 6c235c4^, the last
// core before the first move; it is made once and kept, never trimmed to fit (gate 2, tools/gate/parity-union.sh).
//   node tools/gate/make-baseline.mjs <git ref> [out file]      without an out file it prints
import { execFileSync } from 'node:child_process';
import { writeFileSync } from 'node:fs';
import { blankLiterals } from './cs-blank.mjs';

const [ref, out] = process.argv.slice(2);
if (!ref) { console.error('usage: make-baseline.mjs <git ref> [out file]'); process.exit(2); }
const git = (...a) => execFileSync('git', a, { encoding: 'utf8', maxBuffer: 256 * 1024 * 1024 });
const files = git('ls-tree', '-r', '--name-only', ref).split('\n').filter(Boolean);

const names = new Set();
for (const f of files.filter(f => f.startsWith('test/Juice.Observability.Tests/') && f.endsWith('.cs'))) {
  // Literals and comments blanked first: a "}" in [InlineData("a}")] or a comment must not close a class (cs-blank.mjs).
  const text = blankLiterals(git('show', `${ref}:${f}`).replace(/\r/g, ''));
  // Token walk: the class in force is the innermost one whose braces are still open.
  const stack = [];   // { name, depth }
  let depth = 0, pendingClass = null, pendingTest = false;
  for (const raw of text.split('\n')) {
    const line = raw.replace(/\/\/.*$/, '');
    const cls = /\b(?:class|record|struct)\s+([A-Za-z_]\w*)/.exec(line);
    if (cls && !/^\s*(\/\/|\*)/.test(raw) && /\b(?:public|internal|private|protected|sealed|static|abstract|partial|class)\b/.test(line)) pendingClass = cls[1];
    if (/^\s*\[\s*(?:[A-Za-z]*Fact|[A-Za-z]*Theory)\b/.test(line)) pendingTest = true;
    if (pendingTest) {
      const method = /\b(?:async\s+)?(?:Task|ValueTask|void)\s+([A-Za-z_]\w*)\s*\(/.exec(line);
      if (method) { if (stack.length) names.add(`${stack[stack.length - 1].name}.${method[1]}`); pendingTest = false; }
    }
    for (const ch of line) {
      if (ch === '{') { depth++; if (pendingClass) { stack.push({ name: pendingClass, depth }); pendingClass = null; } }
      else if (ch === '}') { if (stack.length && stack[stack.length - 1].depth === depth) stack.pop(); depth--; }
    }
  }
}
for (const f of files) {
  const m = /^console\/e2e\/([^/]+)\.mjs$/.exec(f);
  if (m && !['lib', 'stack', 'demo-traffic'].includes(m[1])) names.add(`journey:${m[1]}`);
}
const sorted = [...names].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
const body = sorted.join('\n') + '\n';
if (out) writeFileSync(out, body); else process.stdout.write(body);
console.error(`${sorted.length} names from ${ref}`);
