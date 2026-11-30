// node --test tools/gate/*.test.mjs   (tools/gate/selftest.sh runs this): fixtures for the four gate scripts, built in temp folders.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, writeFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const script = n => join(here, n);
const run = (file, args = [], env = {}) => spawnSync('bash', [script(file), ...args], { encoding: 'utf8', env: { ...process.env, ...env } });
const tmp = () => mkdtempSync(join(tmpdir(), 'gate-'));
const put = (root, rel, text) => { const p = join(root, rel); mkdirSync(dirname(p), { recursive: true }); writeFileSync(p, text); return p; };

// ── check-stable-pins ──
const props = v => `<Project><ItemGroup><PackageVersion Include="X" Version="${v}" /></ItemGroup></Project>`;
const pkg = dep => JSON.stringify({ name: 'c', dependencies: dep });
function pins(version, dep = { '@juice-js/x': '1.0.0' }, eol = '\n') {
  const r = tmp();
  put(r, 'Directory.Packages.props', props(version).replaceAll('><', `>${eol}<`));
  put(r, 'console/package.json', pkg(dep));
  return r;
}
test('Stable_tag_refuses_prerelease_pin', () => {
  for (const [what, root] of [
    ['-alpha.73', pins('0.2.0-alpha.73')],
    ['upper-case -ALPHA', pins('0.2.0-ALPHA.73')],
    ['a $(Var) version', pins('$(NotificationsVersion)')],
    ['a CRLF props file', pins('0.2.0-rc.1', undefined, '\r\n')],
    ['a caret range with a label', pins('1.0.0', { '@juice-js/x': '^0.2.0-alpha.75' })],
    ['a tilde range with a label', pins('1.0.0', { '@juice-js/x': '~0.2.0-alpha.75' })],
    ['a dist-tag', pins('1.0.0', { '@juice-js/x': 'next' })],
    ['a floating version', pins('1.*')],
  ]) {
    const r = run('check-stable-pins.sh', ['api-2.0.0', root]);
    assert.equal(r.status, 1, `${what}: ${r.stdout}${r.stderr}`);
    rmSync(root, { recursive: true, force: true });
  }
});
test('Stable_pins_pass_and_a_prerelease_tag_allows_prerelease_pins', () => {
  const ok = pins('1.2.3', { '@juice-js/x': '^1.0.0' });
  assert.equal(run('check-stable-pins.sh', ['console-2.0.0', ok]).status, 0);
  const alpha = pins('0.2.0-alpha.73');
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0-rc.1', alpha]).status, 0);
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0-RC.1', alpha]).status, 0);
  assert.equal(run('check-stable-pins.sh', ['v2.0.0', alpha]).status, 2);
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0 ', alpha]).status, 2);
});
test('A_locked_juice_package_must_be_stable_too', () => {
  const r = pins('1.0.0');
  put(r, 'console/package-lock.json', JSON.stringify({ packages: { 'node_modules/@juice-js/x': { version: '1.0.0-alpha.1' } } }));
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0', r]).status, 1);
});

// ── Gate 1: pending passes with a warning, ready does the real build, a stable tag needs ready ──
test('Gate1_state_is_pending_with_a_prerelease_pin_and_ready_with_stable_pins', () => {
  const pending = run('gate1-state.sh', [pins('0.2.0-alpha.73')]);
  assert.equal(pending.status, 0); assert.equal(pending.stdout.trim(), 'pending'); assert.match(pending.stderr, /alpha\.73/);
  assert.equal(run('gate1-state.sh', [pins('0.2.0-alpha.73', { '@juice-js/x': '^1.0.0' })]).stdout.trim(), 'pending');
  assert.equal(run('gate1-state.sh', [pins('1.0.0', { '@juice-js/x': '0.2.0-alpha.75' })]).stdout.trim(), 'pending');
  assert.equal(run('gate1-state.sh', [pins('1.2.3', { '@juice-js/x': '^1.0.0' })]).stdout.trim(), 'ready');
});
test('Workflows_wire_gate1_both_ways', async () => {
  const { readFileSync } = await import('node:fs');
  const read = f => readFileSync(join(here, '..', '..', '.github', 'workflows', f), 'utf8');
  const build = read('build.yml'), release = read('release.yml');
  // build.yml: the state step warns and writes the summary; every real step waits for ready.
  assert.match(build, /::warning::\$msg/); assert.match(build, /GITHUB_STEP_SUMMARY/);
  const job = build.slice(build.indexOf('  public-build:'), build.indexOf('  gate-tools:'));
  const steps = job.split('\n      - ').slice(1).filter(s => !/^name: Where Gate 1 stands|^uses: actions\/checkout/.test(s));
  assert.ok(steps.length >= 8);
  for (const s of steps) assert.match(s, /state\.outputs\.state == 'ready'/, s.split('\n')[0]);
  // release.yml: a stable tag with Gate 1 pending fails hard; nuget and the image wait for the gate.
  const gate = release.slice(release.indexOf('  gate1:'), release.indexOf('  nuget:'));
  assert.match(gate, /\$VERSION" != \*-\*[\s\S]*?::error::[\s\S]*?exit 1/);
  assert.match(gate, /::warning::/);
  assert.match(release, /nuget:\n    needs: \[check, gate1\]/); assert.match(release, /image:\n    needs: \[check, gate1, nuget\]/);
});

// ── image-tags ──
const tags = (...a) => run('image-tags.sh', a);
test('Image_tags', () => {
  assert.equal(tags('2.0.0').stdout.trim(), '2.0.0 2.0 2 latest');
  assert.equal(tags('2.0.0-rc.1', '1.3.1').stdout.trim(), '2.0.0-rc.1');
  assert.equal(tags('2.0.1', '2.1.0 2.0.0').stdout.trim(), '2.0.1 2.0');
  assert.equal(tags('2.0.1', '2.0.5').stdout.trim(), '2.0.1');
  assert.equal(tags('2.0.0', '2.0.0').stdout.trim(), '2.0.0 2.0 2 latest', 'a rerun of the newest keeps its tags');
  assert.equal(tags('1.4.0', '2.0.0', '1.3.1').stdout.trim(), '1.4.0 1.4 1');
  assert.equal(tags('2.0.0', '3.0.0-rc.1').stdout.trim(), '2.0.0 2.0 2 latest', 'a prerelease is not newer');
});
test('Image_tags_refuses_non_canonical_versions', () => {
  for (const v of ['API-2.0.0', 'v2.0.0', '2.0.0+meta', '2.0.0 ', ' 2.0.0', '02.0.0', '2.0', '']) assert.equal(tags(v).status, 2, JSON.stringify(v));
  assert.equal(tags('2.0.0', 'garbage').status, 2, 'a listing that cannot be read is not "nothing newer"');
});

// ── parity-union ──
const trx = results => `<?xml version="1.0"?><TestRun><Results>${results.map(([n, o]) => `<UnitTestResult testName="${n}" outcome="${o}" />`).join('')}</Results></TestRun>`;
function parityRoot(results) { const r = tmp(); put(r, 'trx/a.trx', trx(results)); put(r, 'baseline.txt', 'A.One\nA.Theory\nA.Two\n'); put(r, 'retired.txt', '# none\n'); put(r, 'parity.txt', ''); return r; }
const parity = (r, env = {}) => run('parity-union.sh', [join(r, 'baseline.txt'), join(r, 'trx'), '--', join(r, 'parity.txt')], { RETIRED: join(r, 'retired.txt'), ...env });
test('Parity_name_missing_everywhere_fails', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed']]);
  const res = parity(r);
  assert.equal(res.status, 1); assert.match(res.stderr, /MISSED A\.Two/);
});
test('Parity_accepts_private_list_and_retired_with_reason', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed']]);
  put(r, 'parity.txt', 'A.Two\tpro\n');
  assert.equal(parity(r).status, 0);
  put(r, 'parity.txt', ''); put(r, 'retired.txt', 'A.Two\tmoved and tested again in the module under another name\n');
  assert.equal(parity(r).status, 0);
});
test('Retired_without_reason_fails', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed']]);
  put(r, 'retired.txt', 'A.Two\n');
  const res = parity(r);
  assert.equal(res.status, 1); assert.match(res.stderr, /no reason/);
  put(r, 'retired.txt', 'A.Two\t   \n'); assert.equal(parity(r).status, 1);
});
test('Theory_rows_match_by_prefix_with_args', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Two', 'Passed'], ['Ns.A.Theory(a: 1, b: "x.y")', 'Passed'], ['Ns.A.Theory(a: 2, b: "z")', 'Passed']]);
  assert.equal(parity(r).status, 0);
  const f = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Two', 'Passed'], ['Ns.A.Theory(a: 1)', 'Passed'], ['Ns.A.Theory(a: 2)', 'Failed']]);
  assert.equal(parity(f).status, 1, 'one failed row fails the theory');
});
test('Strict_skip_fails', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed'], ['Ns.A.Two', 'NotExecuted']]);
  put(r, 'parity.txt', ''); put(r, 'retired.txt', '');
  assert.equal(parity(r).status, 1, 'a skip alone passes nothing');
  const rows = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Two', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed'], ['Ns.A.Theory(x: 2)', 'NotExecuted']]);
  assert.equal(parity(rows).status, 0);
  assert.equal(parity(rows, { STRICT: '1' }).status, 1);
});
test('A_failure_anywhere_is_a_miss_even_if_a_parity_list_has_the_name', () => {
  const r = parityRoot([['Ns.A.One', 'Failed'], ['Ns.A.Two', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed']]);
  put(r, 'parity.txt', 'A.One\tpro\n');
  assert.equal(parity(r).status, 1);
});
test('A_dir_with_no_trx_is_bad_input', () => {
  const r = parityRoot([]); put(r, 'empty/x.txt', '');
  const res = run('parity-union.sh', [join(r, 'baseline.txt'), join(r, 'empty'), '--', join(r, 'parity.txt')], { RETIRED: join(r, 'retired.txt') });
  assert.equal(res.status, 2);
});
test('Parity_list_writes_what_passed', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Two', 'Failed'], ['Ns.A.Theory(x: 1)', 'Passed']]);
  const res = run('parity-union.sh', ['--list', 'pro', join(r, 'trx')]);
  assert.equal(res.stdout, 'A.One\tpro\nA.Theory\tpro\n');
});

// ── moved-residue ──
function residueRoot(files, allow = '') {
  const r = tmp();
  put(r, 'names.txt', '# names\nSloEndpoints\nSloBurn\n'); put(r, 'allow.txt', allow);
  for (const [p, t] of Object.entries(files)) put(r, p, t);
  return r;
}
const residue = r => run('moved-residue.sh', [r], { MOVED_NAMES: join(r, 'names.txt'), MOVED_ALLOW: join(r, 'allow.txt') });
test('Residue_planted_moved_type_fails', () => {
  const r = residueRoot({ 'src/A/Planted.cs': 'public class SloEndpoints { }\n' });
  const res = residue(r);
  assert.equal(res.status, 1); assert.match(res.stderr, /src\/A\/Planted\.cs:1: moved name SloEndpoints/);
});
test('Residue_is_a_whole_identifier_and_comments_are_allowed', () => {
  const r = residueRoot({ 'src/A/Ok.cs': 'var x = SloBurnRate;\n// SloEndpoints moved\n/// <see cref="SloEndpoints"/>\nvar y = 1; // SloBurn too\n' });
  assert.equal(residue(r).status, 0);
});
test('Residue_in_migration_designer_allowed', () => {
  const r = residueRoot({ 'src/Data/Migrations/2026_X.Designer.cs': 'b.Entity("SloEndpoints", x => { });\n' });
  assert.equal(residue(r).status, 0);
});
test('Residue_allowed_by_a_glob_with_a_reason', () => {
  const r = residueRoot({ 'src/Data/CoreMovedThings.cs': 'enum E { SloBurn }\n' }, 'CoreMoved*  the core records what moved\n');
  assert.equal(residue(r).status, 0);
});
test('Stale_allow_entry_fails', () => {
  const r = residueRoot({ 'src/A/Clean.cs': 'class C { }\n' }, 'Gone*.cs  was needed once\n');
  const res = residue(r);
  assert.equal(res.status, 1); assert.match(res.stderr, /stale/);
});
test('Allow_entry_without_reason_fails', () => {
  const r = residueRoot({ 'src/A/X.cs': 'enum E { SloBurn }\n' }, 'X.cs\n');
  assert.equal(residue(r).status, 1);
});
