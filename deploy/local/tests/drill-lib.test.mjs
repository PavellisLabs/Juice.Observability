// node --test deploy/local/tests/drill-lib.test.mjs : the upgrade drill's table sums and hooks (drill-lib.sh, upgrade-drill.sh), without a stack.
// The sums_sql test starts a throwaway PostgreSQL container of its own (never the stack's) and is skipped when docker can't.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, writeFileSync, readFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const lib = join(here, 'drill-lib.sh').replaceAll('\\', '/');
const bash = (script, env = {}) => spawnSync('bash', ['-c', script], { encoding: 'utf8', env: { ...process.env, ...env } });
const tmp = () => mkdtempSync(join(tmpdir(), 'drill-')).replaceAll('\\', '/');
const tsv = rows => rows.map(r => r.join('\t')).join('\n') + '\n';
function diff(before, after, allow = '') {
  const d = tmp();
  writeFileSync(`${d}/b.tsv`, before); writeFileSync(`${d}/a.tsv`, after); writeFileSync(`${d}/allow.txt`, allow);
  const r = bash(`log=/dev/null; source ${lib}; sums_diff ${d}/b.tsv ${d}/a.tsv ${d}/allow.txt`);
  return { code: r.status, lines: r.stdout.trim().split('\n').filter(Boolean), err: r.stderr };
}

test('Table_sum_changed_row_fails', () => {
  const r = diff(tsv([['public.a', '2', 'aaa'], ['public.b', '1', 'bbb']]), tsv([['public.a', '2', 'aaa'], ['public.b', '1', 'bbX']]));
  assert.equal(r.code, 1); assert.deepEqual(r.lines, ['FAIL\tCHANGED\tpublic.b']);
  const same = diff(tsv([['public.a', '2', 'aaa']]), tsv([['public.a', '2', 'aaa']]));
  assert.equal(same.code, 0); assert.deepEqual(same.lines, []);
});
test('Table_dropped_with_rows_fails_even_if_allowlisted', () => {
  const r = diff(tsv([['public.a', '2', 'aaa'], ['public.gone', '1', 'g']]), tsv([['public.a', '2', 'aaa']]), 'public.gone  the table was removed on purpose\n');
  assert.equal(r.code, 1); assert.deepEqual(r.lines, ['FAIL\tDROPPED\tpublic.gone']);
});
test('Empty_table_dropped_passes_only_if_allowlisted', () => {
  const before = tsv([['public.a', '2', 'aaa'], ['public.gone', '0', 'empty']]), after = tsv([['public.a', '2', 'aaa']]);
  const r = diff(before, after, 'public.gone  its job moved to a module\n');
  assert.equal(r.code, 0, r.lines.join('|')); assert.deepEqual(r.lines, ['OK\tALLOWED\tpublic.gone\tits job moved to a module']);
  const unlisted = diff(before, after);
  assert.equal(unlisted.code, 1); assert.deepEqual(unlisted.lines, ['FAIL\tDROPPED\tpublic.gone']);
});
test('Empty_table_equals_empty_table', () => {
  const r = diff(tsv([['public.e', '0', 'empty'], ['public.a', '2', 'aaa']]), tsv([['public.e', '0', 'empty'], ['public.a', '2', 'aaa']]));
  assert.equal(r.code, 0, r.lines.join('|')); assert.deepEqual(r.lines, []);
});
test('New_table_ok', () => {
  const r = diff(tsv([['public.a', '2', 'aaa']]), tsv([['public.a', '2', 'aaa'], ['public.new', '0', 'empty']]));
  assert.equal(r.code, 0); assert.deepEqual(r.lines, ['OK\tNEW\tpublic.new']);
});
test('Allowlisted_change_ok_with_crlf_and_trailing_space', () => {
  const r = diff(tsv([['public.a', '2', 'aaa']]).replaceAll('\n', '\r\n'), tsv([['public.a', '3', 'bbb']]).replaceAll('\n', ' \r\n'),
    '# why\r\npublic.a  a column was added by the 2.0 migrations   \r\n');
  assert.equal(r.code, 0, r.lines.join('|')); assert.deepEqual(r.lines, ['OK\tALLOWED\tpublic.a\ta column was added by the 2.0 migrations']);
});
test('An_allow_entry_with_no_reason_fails_and_an_empty_sum_is_unreadable', () => {
  assert.equal(diff(tsv([['public.a', '2', 'aaa']]), tsv([['public.a', '3', 'bbb']]), 'public.a\n').code, 1);
  const r = diff(tsv([['public.a', '2', 'aaa']]), tsv([['public.a', '2', '']]));
  assert.equal(r.code, 1); assert.deepEqual(r.lines, ['FAIL\tUNREADABLE\tpublic.a']);
  // A line cut short (no sum, so no count either) is unreadable for an empty table too.
  const cut = diff(tsv([['public.e', '0', 'empty']]), 'public.e\n');
  assert.equal(cut.code, 1); assert.deepEqual(cut.lines, ['FAIL\tUNREADABLE\tpublic.e']);
});
test('Mixed_case_quoted_table_names_compared_exactly', () => {
  // "Public.Users" and public.users are different tables; an allow entry for one doesn't cover the other.
  const r = diff(tsv([['public.Users', '1', 'a'], ['public.users', '1', 'b']]), tsv([['public.Users', '1', 'a'], ['public.users', '1', 'c']]), 'public.Users  not this one\n');
  assert.equal(r.code, 1); assert.deepEqual(r.lines, ['FAIL\tCHANGED\tpublic.users']);
});

test('Seed_hook_nonzero_stops_drill_before_upgrade', () => {
  const d = tmp();
  writeFileSync(`${d}/ok.sh`, 'echo "seen $DRILL_API_URL $DRILL_TOKEN $DRILL_TENANT_ID"\n');
  writeFileSync(`${d}/bad.sh`, 'echo failing; exit 7\n');
  const run = hook => bash(`out=${d}; log=${d}/log; tree=${d}/t; from=api-1.3.1; source ${lib}; run_seed_hook ${d}/${hook} tok ten; echo "code=$?"`);
  assert.match(run('ok.sh').stdout, /code=0/);
  assert.match(readFileSync(`${d}/log`, 'utf8'), /seen http:\/\/localhost:5180 tok ten/);
  assert.match(run('bad.sh').stdout, /code=7/);
  // The drill treats a non-zero code as a stop, and does it before the upgrade begins.
  const drill = readFileSync(join(here, 'upgrade-drill.sh'), 'utf8');
  const hook = drill.indexOf('run_seed_hook'), fail = drill.indexOf('the seed hook failed'), upgrade = drill.indexOf('upgrading in place to');
  assert.ok(hook > 0 && hook < fail && fail < upgrade, 'hook, then the stop, then the upgrade');
  assert.match(drill.slice(fail, fail + 120), /exit 1/);
});

test('TO_IMAGE_missing_refused_before_teardown', () => {
  const r = spawnSync('bash', [join(here, 'upgrade-drill.sh')], { encoding: 'utf8', env: { ...process.env, TO_IMAGE: 'juice-drill-test-no-such-image:never', FROM: 'HEAD' } });
  assert.equal(r.status, 2, r.stdout + r.stderr);
  assert.match(r.stdout, /TO_IMAGE juice-drill-test-no-such-image:never is not an image/);
  // Refused before the drill removed an earlier run's project or touched a worktree or a port.
  assert.doesNotMatch(r.stdout, /upgrade drill:|removed|starting/);
  const drill = readFileSync(join(here, 'upgrade-drill.sh'), 'utf8');
  assert.ok(drill.indexOf('require_image') < drill.indexOf('remove_project juice-upgrade'));
});
test('MINUTES_below_the_metrics_interval_refused', () => {
  // #417: a load shorter than discovery's metrics pass leaves the old release's discovery unfinished, so the sums blame the new one.
  const r = spawnSync('bash', [join(here, 'upgrade-drill.sh')], { encoding: 'utf8', env: { ...process.env, MINUTES: '3' } });
  assert.equal(r.status, 2, r.stdout + r.stderr);
  assert.match(r.stderr, /MINUTES=3: at least 5/);
});
test('TO_OVERLAY_and_SEED_HOOK_missing_are_refused', () => {
  for (const env of [{ TO_OVERLAY: '/no/such/overlay.yml' }, { SEED_HOOK: '/no/such/seed.sh' }]) {
    const r = spawnSync('bash', [join(here, 'upgrade-drill.sh')], { encoding: 'utf8', env: { ...process.env, FROM: 'HEAD', ...env } });
    assert.equal(r.status, 2, r.stdout + r.stderr); assert.match(r.stdout, /does not exist/);
  }
});

test('Nothing_lost_skips_only_a_dropped_table_that_had_no_rows', () => {
  const drill = readFileSync(join(here, 'upgrade-drill.sh'), 'utf8');
  const awk = drill.match(/^lost=[\s\S]*?\| awk -F'\\t' '([^']+)'/m);
  assert.ok(awk, 'the drill compares the counts with awk');
  const d = tmp();
  writeFileSync(`${d}/joined.tsv`, tsv([['pg.empty_gone', '0', 'MISSING'], ['pg.full_gone', '3', 'MISSING'], ['pg.kept', '5', '5'], ['pg.shrunk', '5', '4'], ['pg.unread', '0', '']]));
  assert.deepEqual(bash(`awk -F'\\t' '${awk[1]}' ${d}/joined.tsv`).stdout.trim().split('\n'), ['pg.full_gone', 'pg.shrunk', 'pg.unread']);
});

// ── the tenant: DRILL_MOVE_TENANT ──
test('The_moves_table_changes_are_allowed_only_with_the_move', () => {
  const allow = readFileSync(join(here, 'upgrade-changed-tables.txt'), 'utf8');
  const before = tsv([['public.platform_tenants', '1', 'old'], ['public.slos', '3', 's']]);
  const after = tsv([['public.platform_tenants', '1', 'new'], ['public.slos', '3', 's']]);
  const plain = diff(before, after, allow);
  assert.equal(plain.code, 1); assert.deepEqual(plain.lines, ['FAIL\tCHANGED\tpublic.platform_tenants']);
  // The drill's own rewrite of the file for DRILL_MOVE_TENANT=1.
  const drill = readFileSync(join(here, 'upgrade-drill.sh'), 'utf8');
  const sed = drill.match(/if \$move; then (sed '[^']+' "\$changes_file") > "\$out\/changed-tables.txt"/);
  assert.ok(sed, 'the drill rewrites the allow file for the move');
  const d = tmp(); writeFileSync(`${d}/allow.txt`, allow);
  const moved = bash(`changes_file=${d}/allow.txt; ${sed[1]}`).stdout;
  const r = diff(before, after, moved);
  assert.equal(r.code, 0, r.lines.join('|'));
  assert.deepEqual(r.lines.map(l => l.split('\t').slice(0, 3).join(' ')), ['OK ALLOWED public.platform_tenants']);
});
// ── the start: FROM=api-2.* takes the 2.0 list ──
test('A_2_0_start_allows_only_the_workers_changes', () => {
  const drill = readFileSync(join(here, 'upgrade-drill.sh'), 'utf8');
  const pick = drill.match(/^case \$from in .*esac$/m);
  assert.ok(pick, 'the drill picks the allow file by FROM');
  const list = from => bash(`here=H; from=${from}; ${pick[0]}; echo "$changes_file"`).stdout.trim();
  assert.equal(list('api-2.0.0'), 'H/tests/upgrade-changed-tables-2.0.txt');
  assert.equal(list('api-1.3.1'), 'H/tests/upgrade-changed-tables.txt');
  // 2.0 to 2.1 provisions no rules: a changed rules table, allowed from 1.x, fails from 2.0; a worker's table and a new table pass.
  const before = tsv([['public.rules', '6', 'r'], ['public.alerts', '3', 'a']]);
  const after = tsv([['public.rules', '6', 'r2'], ['public.alerts', '3', 'a2'], ['public.assessments', '0', 'n']]);
  const r = diff(before, after, readFileSync(join(here, 'upgrade-changed-tables-2.0.txt'), 'utf8'));
  assert.equal(r.code, 1);
  assert.deepEqual(r.lines.map(l => l.split('\t').slice(0, 3).join(' ')),
    ['FAIL CHANGED public.rules', 'OK ALLOWED public.alerts', 'OK NEW public.assessments']);
});
test('Old_reads_one_verdict_per_read_against_the_rows_before', async () => {
  const { createServer } = await import('node:http');
  const { spawn } = await import('node:child_process');
  const seen = [];
  const reply = {
    'resources': [200, '{"items":[1,2]}'],
    'telemetry/traces/0af7': [200, '{"traceId":"0af7","spans":[1]}'],
    'telemetry/traces': [200, '{"items":[],"truncated":false}'],
    'telemetry/logs': [401, ''],
    'telemetry/metrics': [200, '<html>login</html>'],
    'health': [200, '{"items":[1]}'],
    'timeline': [200, '{"entries":[{"type":"health"},{"type":"change"},{"type":"health"}]}'],
    'rules': [200, '{"items":[1,2,3]}'],
    'alerts': [200, '{"items":[]}'],
    'silences': [200, '{"items":[]}'],
  };
  const server = createServer((req, res) => {
    seen.push({ url: req.url, auth: req.headers.authorization });
    const path = new URL(req.url, 'http://x').pathname.replace('/api/v1/tenants/ten-id/', '');
    const [code, body] = reply[path] ?? [404, ''];
    res.writeHead(code); res.end(body);
  });
  await new Promise(r => server.listen(0, '127.0.0.1', r));
  const d = tmp();
  writeFileSync(`${d}/before.tsv`, tsv([['otel_traces', '500'], ['otel_logs', '500'], ['otel_metrics_sum', '900'], ['pg.services', '10'],
    ['pg.health_snapshots', '4'], ['pg.health_transitions', '6'], ['pg.rules', '10'], ['pg.alerts', '0'], ['pg.silences', '0'], ['pg.incidents', '2']]));
  const out = await new Promise(resolve => {
    const p = spawn('bash', ['-c', `log=/dev/null; source ${lib}; drill_api=http://127.0.0.1:${server.address().port}; out=${d}; token=tok; tenant=ten-id;
      old_trace=0af7; load_from=2026-12-05T09:00:00Z; load_to=2026-12-05T09:10:00Z; seen_to=2026-12-05T09:12:00Z; old_reads`]);
    let o = ''; p.stdout.on('data', x => o += x); p.on('close', () => resolve(o));
  });
  server.close();
  const rows = Object.fromEntries(out.trim().split('\n').map(l => l.split('\t')).map(([read, before, verdict]) => [read, `${before} ${verdict}`]));
  assert.deepEqual(rows, {
    'Services list': '10 PASS (2)',
    'A trace by id': '500 PASS (1)',
    'Trace search over the load': '500 FAIL (0)',
    'Logs query over the load': '500 FAIL (0)',
    'Metrics query over the load': '900 FAIL (0)',
    'Health now': '4 PASS (1)',
    'Health history (timeline)': '6 PASS (2)',
    'Rules': '10 PASS (3)',
    'Alerts': '0 n/a',
    'Silences, cancelled and ended too': '0 n/a',
    'Incidents': '2 FAIL (0)',
  });
  assert.ok(seen.every(s => s.auth === 'Bearer tok'), 'every read as the viewer');
  assert.ok(seen.some(s => s.url.endsWith('/telemetry/logs?from=2026-12-05T09:00:00Z&to=2026-12-05T09:10:00Z&limit=10')));
  assert.ok(seen.some(s => s.url.endsWith('/timeline?from=2026-12-05T09:00:00Z&to=2026-12-05T09:12:00Z')));
  assert.ok(seen.some(s => s.url.endsWith('/silences?all=true&limit=10')));
});

const dockerOk = spawnSync('docker', ['image', 'inspect', 'postgres:17.10-alpine'], { encoding: 'utf8' }).status === 0;
test('sums_sql_covers_nulls_bytea_order_and_mixed_case_in_real_postgres', { skip: !dockerOk && 'no docker or postgres:17.10-alpine image' }, () => {
  const name = `juice-gate-sums-${process.pid}`;
  const dk = (...a) => spawnSync('docker', a, { encoding: 'utf8' });
  assert.equal(dk('run', '-d', '--rm', '--name', name, '-e', 'POSTGRES_PASSWORD=x', 'postgres:17.10-alpine').status, 0);
  try {
    // The image starts a temporary server on the unix socket only, runs its init, stops it and starts the real one: pg_isready on the socket answers during the
    // first. Only the real server listens on TCP, so ready is "select 1 works over 127.0.0.1" (every psql below connects that way too), tried for up to 30 s.
    const tcp = ['exec', name, 'psql', '-h', '127.0.0.1', '-U', 'postgres', '-v', 'ON_ERROR_STOP=1'];
    let last = null;
    for (let i = 0; i < 60; i++) { last = dk(...tcp, '-Atc', 'select 1'); if (last.status === 0 && last.stdout.trim() === '1') break; Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 500); }
    assert.ok(last?.status === 0, `the throwaway PostgreSQL ${name} did not accept connections on 127.0.0.1 within 30 s: ${last?.stderr}`);
    const psql = (sql, ...flags) => { const r = dk(...tcp.slice(0, 1), '-i', ...tcp.slice(1), ...flags, '-c', sql); assert.equal(r.status, 0, r.stderr); return r.stdout; };
    const sums = () => {
      const q = psql(bash(`source ${lib}; sums_sql`).stdout, '-At').trim();
      return Object.fromEntries(psql(q, '-At', '-F', '\t').trim().split('\n').map(l => l.split('\t')).map(([t, n, m]) => [t, `${n}:${m}`]));
    };
    psql(`CREATE TABLE a (id int PRIMARY KEY, v text, b bytea);
          CREATE TABLE "Mixed" (id int PRIMARY KEY, v text);
          CREATE TABLE mixed (id int PRIMARY KEY, v text);
          CREATE TABLE nopk (v text);
          CREATE TABLE outbox (id int PRIMARY KEY);
          CREATE TABLE empty_t (id int PRIMARY KEY);
          INSERT INTO a VALUES (1, NULL, '\\x00ff'), (2, '', '\\x00ff');
          INSERT INTO "Mixed" VALUES (1, 'x'); INSERT INTO mixed VALUES (1, 'x');
          INSERT INTO nopk VALUES ('p'), ('q');`);
    const one = sums();
    assert.ok('public.a' in one && 'public.Mixed' in one && 'public.mixed' in one && 'public.nopk' in one, JSON.stringify(Object.keys(one)));
    assert.ok(!('public.outbox' in one), 'transient tables are left out');
    assert.equal(one['public.empty_t'], '0:empty', 'a table with no rows has a sum sums_diff can read');
    // Re-inserting in another order changes nothing: ordered by the key (or the row's own md5 without one).
    psql('DELETE FROM a; INSERT INTO a VALUES (2, $$$$, $$\\x00ff$$::bytea), (1, NULL, $$\\x00ff$$::bytea); DELETE FROM nopk; INSERT INTO nopk VALUES ($$q$$), ($$p$$);');
    assert.deepEqual(sums(), one);
    // NULL vs empty string, a bytea byte, and one mixed-case table change only that table.
    psql(`UPDATE a SET v = '' WHERE id = 1;`); const nullVsEmpty = sums();
    assert.notEqual(nullVsEmpty['public.a'], one['public.a']); assert.equal(nullVsEmpty['public.nopk'], one['public.nopk']);
    psql(`UPDATE a SET b = '\\x00fe' WHERE id = 2;`); assert.notEqual(sums()['public.a'], nullVsEmpty['public.a']);
    psql(`UPDATE "Mixed" SET v = 'y';`); const m = sums();
    assert.notEqual(m['public.Mixed'], one['public.Mixed']); assert.equal(m['public.mixed'], one['public.mixed']);
  } finally { dk('rm', '-f', name); }
});

// ── modules_fetch: only a 200 with an items array is an answer; EXPECT_MODULES="" must never pass against a broken endpoint ──
test('Modules_fetch_answers_only_for_200_with_an_items_list', async () => {
  const { createServer } = await import('node:http');
  const { spawn } = await import('node:child_process');
  const replies = {
    '/ok': [200, 'application/json', '{"items":[],"unclaimed":["feat"]}'],
    '/modules-401': [401, 'application/json', '{"items":[]}'],
    '/modules-403': [403, 'text/html', '<html>forbidden</html>'],
    '/html': [200, 'text/html', '<html>login</html>'],
    '/noitems': [200, 'application/json', '{"error":"x"}'],
    '/empty': [200, 'application/json', ''],
  };
  // The helper asks for <base>/api/v1/modules, so each case is a base path of its own.
  const server = createServer((req, res) => {
    const key = req.url.replace(/\/api\/v1\/modules$/, '');
    if (key === '/hang') return;   // accepts and never answers
    const [code, type, body] = replies[key] ?? [404, 'text/plain', 'no'];
    res.writeHead(code, { 'content-type': type }); res.end(body);
  });
  await new Promise(r => server.listen(0, '127.0.0.1', r));
  const base = `http://127.0.0.1:${server.address().port}`;
  const fetchOf = path => new Promise(resolve => {
    const p = spawn('bash', ['-c', `log=/dev/null; source ${lib}; modules_fetch ${base}${path} tok`]);
    let out = ''; p.stdout.on('data', d => out += d); p.on('close', code => resolve({ code, out: out.trim() }));
  });
  try {
    const ok = await fetchOf('/ok');
    assert.equal(ok.code, 0); assert.equal(JSON.parse(ok.out).unclaimed[0], 'feat');
    for (const bad of ['/modules-401', '/modules-403', '/html', '/noitems', '/empty', '/missing'])
      assert.deepEqual(await fetchOf(bad), { code: 0, out: '' }, `${bad} is no answer`);
    // A server that accepts and never answers is no answer either, and the helper returns within the max time (1 s here, 15 s in the drill).
    const t0 = Date.now();
    const hung = await new Promise(resolve => { const p = spawn('bash', ['-c', `log=/dev/null; source ${lib}; MODULES_MAX_TIME=1 modules_fetch ${base}/hang tok`]); let o = ''; p.stdout.on('data', d => o += d); p.on('close', () => resolve(o.trim())); });
    assert.equal(hung, ''); assert.ok(Date.now() - t0 < 10_000, 'it gave up');
    assert.match(readFileSync(join(here, 'drill-lib.sh'), 'utf8'), /curl -s --connect-timeout \d+ --max-time/);
    const down = await new Promise(resolve => { const p = spawn('bash', ['-c', `log=/dev/null; source ${lib}; modules_fetch http://127.0.0.1:1 tok`]); let o = ''; p.stdout.on('data', d => o += d); p.on('close', () => resolve(o.trim())); });
    assert.equal(down, '', 'a refused connection is no answer');
  } finally { server.close(); }
  // The drill: no answer fails its own check, and neither expectation can pass without one.
  const drill = readFileSync(join(here, 'upgrade-drill.sh'), 'utf8');
  assert.match(drill, /modules_fetch "\$drill_api"/);
  assert.match(drill, /check "\/api\/v1\/modules answered with an items list" '\[\[ -n "\$modules_json" \]\]'/);
  assert.match(drill, /'\[\[ -n "\$modules_json" && "\$have" == "\$want" \]\]'/);
  assert.match(drill, /'\[\[ -n "\$modules_json" && "\$unclaimed" == "\$want" \]\]'/);
});

test('a failed drill keeps the containers\' state in run-all.sh\'s format before the stack goes (#338)', () => {
  const drill = readFileSync(join(here, 'upgrade-drill.sh'), 'utf8');
  const runAll = readFileSync(join(here, '..', 'e2e', 'run-all.sh'), 'utf8');
  const format = /docker inspect --format '[^']+'/.exec(runAll)?.[0];
  assert.ok(format, 'run-all.sh keeps the containers\' state');
  const cleanup = drill.slice(drill.indexOf('cleanup() {'), drill.indexOf('remove_tree', drill.indexOf('cleanup() {')));
  assert.ok(cleanup.includes(format), 'the same format');
  assert.ok(cleanup.indexOf('containers-state.txt') < cleanup.indexOf('down -v'), 'kept before the stack is removed');
  assert.match(cleanup, /local code=\$\?[\s\S]*\(\( code != 0 \)\)[\s\S]*containers\.log/);
});
