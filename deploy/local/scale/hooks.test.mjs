// node --test deploy/local/scale/*.test.mjs : the scale harness's hooks (API_IMAGE, SCALE_OVERLAY, SCALE_EXTRA_CONFIG, SCALE_EXTRA_LAGS), without a stack.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { cpSync, mkdtempSync, writeFileSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const localDir = join(here, '..').replaceAll('\\', '/');
const fixture = join(here, 'fixtures', 'run-1x');
const report = dir => spawnSync('node', [join(here, 'report.mjs'), dir], { encoding: 'utf8' });
const copy = () => { const d = mkdtempSync(join(tmpdir(), 'scale-')); cpSync(fixture, d, { recursive: true }); rmSync(join(d, 'expected-report.md')); return d; };
const summary = d => JSON.parse(readFileSync(join(d, 'summary.json'), 'utf8'));
const lagLine = (d, worker) => summary(d).lags.find(l => l.k === `extra:${worker}`);
const slots = d => {   // one sample per 10 s of the window, with this many seconds
  const t0 = Date.parse(readFileSync(join(d, 'start'), 'utf8').trim()), t1 = Date.parse(readFileSync(join(d, 'end'), 'utf8').trim());
  const times = []; for (let t = t0 + 10_000; t <= t1; t += 10_000) times.push(new Date(t).toISOString().replace('.000Z', 'Z'));
  return times;
};
const withExtras = (d, list, csv) => { writeFileSync(join(d, 'extra-lags.json'), JSON.stringify(list)); if (csv) writeFileSync(join(d, 'extra-lag.csv'), csv); };

test('Unset_hooks_give_a_report_byte_identical_to_the_recorded_one', () => {
  const d = copy();
  report(d);
  assert.equal(readFileSync(join(d, 'report.md'), 'utf8'), readFileSync(join(fixture, 'expected-report.md'), 'utf8'));
  assert.equal(summary(d).lags.some(l => String(l.k).startsWith('extra:')), false);
});

test('Extra_lag_worker_without_samples_is_miss', () => {
  const d = copy();
  withExtras(d, [{ label: 'Module pass', worker: 'mod-a', lineSeconds: 60 }], 'time,line,seconds\n');
  report(d);
  const l = lagLine(d, 'mod-a');
  assert.equal(l.ok, false); assert.equal(l.max, null);
  assert.match(readFileSync(join(d, 'report.md'), 'utf8'), /Module pass: oldest live pass past its interval \(worker mod-a; no samples\)/);
  const noFile = copy();   // not even the CSV
  withExtras(noFile, [{ label: 'Module pass', worker: 'mod-a', lineSeconds: 60 }]);
  report(noFile); assert.equal(lagLine(noFile, 'mod-a').ok, false);
});

test('Extra_lag_within_its_line_passes_and_over_it_or_with_holes_fails', () => {
  const rows = (d, f) => 'time,line,seconds\n' + slots(d).map((t, i) => `${t},0,${f(i)}`).join('\n') + '\n';
  const d = copy(); withExtras(d, [{ label: 'M', worker: 'mod-a', lineSeconds: 60 }], rows(d, () => 12.5));
  report(d); assert.deepEqual([lagLine(d, 'mod-a').ok, lagLine(d, 'mod-a').max], [true, 12.5]);
  const over = copy(); withExtras(over, [{ label: 'M', worker: 'mod-a', lineSeconds: 60 }], rows(over, i => (i === 5 ? 61 : 3)));
  report(over); assert.equal(lagLine(over, 'mod-a').ok, false);
  const hole = copy(); withExtras(hole, [{ label: 'M', worker: 'mod-a', lineSeconds: 60 }], rows(hole, i => (i === 7 ? '' : 3)));
  report(hole); assert.equal(lagLine(hole, 'mod-a').ok, false, 'a slot with no live row is a miss, not a zero');
  const thin = copy(); withExtras(thin, [{ label: 'M', worker: 'mod-a', lineSeconds: 60 }], rows(thin, () => 3).split('\n').slice(0, 20).join('\n') + '\n');
  report(thin); assert.equal(lagLine(thin, 'mod-a').ok, false, 'under 90 % of the slots is a miss');
});

test('A_failing_extra_lag_fails_the_queue_lag_target', () => {
  const d = copy();
  withExtras(d, [{ label: 'Module pass', worker: 'mod-a', lineSeconds: 60 }], 'time,line,seconds\n');
  report(d);
  const q = summary(d).targets.find(t => t.what.startsWith('Queue lag'));
  assert.equal(q.ok, false); assert.match(q.detail, /Module pass/);
});

test('Extra_lags_bad_json_refused', () => {
  const d = mkdtempSync(join(tmpdir(), 'scale-'));
  for (const bad of ['{', '[]', '{"worker":"x"}', '[{"label":"a","worker":"Has Space","lineSeconds":60}]', '[{"label":"a","worker":"x","lineSeconds":0}]',
    '[{"label":"a","worker":"x","lineSeconds":"60"}]', '[{"label":"a","worker":"x","lineSeconds":60},{"label":"b","worker":"x","lineSeconds":60}]', '[{"worker":"x","lineSeconds":60}]']) {
    writeFileSync(join(d, 'bad.json'), bad);
    const r = spawnSync('node', [join(here, 'extra-lags.mjs'), join(d, 'bad.json')], { encoding: 'utf8' });
    assert.equal(r.status, 2, bad); assert.match(r.stderr, /SCALE_EXTRA_LAGS/);
  }
  const run = copy(); writeFileSync(join(run, 'extra-lags.json'), '{'); assert.equal(report(run).status, 2);
  // lib.sh refuses it before anything starts
  writeFileSync(join(d, 'bad.json'), '{');
  assert.equal(lib({ SCALE_EXTRA_LAGS: join(d, 'bad.json').replaceAll('\\', '/') }).status, 2);
});

const lib = env => spawnSync('bash', ['-c', `cd ${localDir} && source scale/lib.sh >/dev/null 2>&1; true`], { encoding: 'utf8', env: { ...process.env, ...env } });
// lib.sh exits (not returns) on a refusal, so a bash -c that reaches `true` after it would hide it: run it as the script's last word instead.
const refuse = env => spawnSync('bash', ['-c', `cd ${localDir} && source scale/lib.sh`], { encoding: 'utf8', env: { ...process.env, ...env } });

test('Overlay_missing_refused', () => {
  const r = refuse({ SCALE_OVERLAY: '/no/such/overlay.yml' });
  assert.equal(r.status, 2); assert.match(r.stderr, /SCALE_OVERLAY '\/no\/such\/overlay.yml' does not exist/);
  assert.equal(refuse({ SCALE_OVERLAY: '' }).status, 2);
});
test('Unknown_API_IMAGE_refused_before_anything_starts', () => {
  const r = refuse({ API_IMAGE: 'juice-scale-test-no-such-image:never' });
  assert.equal(r.status, 2); assert.match(r.stderr, /API_IMAGE .* is not an image on this machine/);
  assert.equal(refuse({ API_IMAGE: '' }).status, 2);
});
test('Extra_config_missing_refused_and_hooks_unset_do_not_refuse', () => {
  assert.equal(refuse({ SCALE_EXTRA_CONFIG: '/no/such/config.mjs' }).status, 2);
  const env = { ...process.env }; for (const k of ['API_IMAGE', 'SCALE_OVERLAY', 'SCALE_EXTRA_CONFIG', 'SCALE_EXTRA_LAGS']) delete env[k];
  const r = spawnSync('bash', ['-c', `cd ${localDir} && source scale/lib.sh >/dev/null 2>&1; echo "files=\${SCALE_FILES[*]}"`], { encoding: 'utf8', env });
  assert.match(r.stdout, /files=-f docker-compose.yml -f scale\/compose.scale.yml$/m);
});
test('Extra_config_runs_with_the_project_and_its_failure_is_reported', () => {
  const d = mkdtempSync(join(tmpdir(), 'scale-'));
  writeFileSync(join(d, 'ok.mjs'), 'console.log(`project=${process.env.SCALE_PROJECT} dir=${process.env.SCALE_CONFIG_DIR}`);');
  writeFileSync(join(d, 'bad.sh'), 'exit 3\n');
  const run = (f, arg) => spawnSync('bash', ['-c', `cd ${localDir} && source scale/lib.sh >/dev/null 2>&1; run_extra_config ${arg}; echo "code=$?"`],
    { encoding: 'utf8', env: { ...process.env, SCALE_PROJECT: 'juice-scale-t', SCALE_EXTRA_CONFIG: join(d, f).replaceAll('\\', '/') } });
  assert.match(run('ok.mjs', 'my-dir').stdout, /project=juice-scale-t dir=my-dir\s+code=0/);
  assert.match(run('bad.sh', '').stdout, /code=3/);
});
