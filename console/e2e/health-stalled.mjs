// Alerting gaps D3 (docs/deployment.md "Platform health stalled"): when the health pass stops completing, a Critical alert says so, and it resolves once passes complete again.
//   1. alice (admin) makes a HealthStalled rule (Threshold 1 min, RecoveryThreshold 0.5, ForDuration 0, RecoveryDuration 0).
//   2. `docker compose -p <this stack's project> stop clickhouse`: health passes fail before they write, so the newest state ages; the rule fires and the alert page's "why" names the last successful evaluation.
//   3. `... start clickhouse` (also in `finally`): passes complete again and the alert resolves.
//   node e2e/health-stalled.mjs                 (BASE=http://localhost:5180 by default)
// Stops ClickHouse, so it runs only against a stack of its own (deploy/local/e2e/run-all.sh): set JUICE_STACK_DEPLOY. The compose project is the stack's COMPOSE_PROJECT_NAME,
// never the shared juice-observability. It leaves ClickHouse started. The rule is disabled at the end (there is no rule DELETE API).
import { execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
if (!process.env.JUICE_STACK_DEPLOY) skip('JUICE_STACK_DEPLOY is not set: this journey stops ClickHouse, so it needs a stack of its own');
const { launch, signIn, tokenFor, steps, expect, finish, base, keycloak } = await import('./lib.mjs');
const { localPath } = await import('./stack.mjs');
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);
const project = /^COMPOSE_PROJECT_NAME=(.+)$/m.exec(readFileSync(`${localPath}/.env`, 'utf8'))?.[1].trim();
if (!project || project === 'juice-observability') skip(`the stack's compose project is "${project}": this journey never stops the shared stack's ClickHouse`);

const run = randomBytes(3).toString('hex');
const key = `e2e-health-stalled-${run}`;
const problems = [];
const step = steps('health-stalled', problems);

const tokens = {};
const api = async (method, path, body) => {
  tokens.alice ??= await tokenFor('alice');
  const r = await fetch(`${base}/api/v1${path}`, { method, headers: { Authorization: `Bearer ${tokens.alice}`, 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await r.text();
  let json = null; try { json = JSON.parse(text); } catch { /* not JSON */ }
  return { status: r.status, body: json, text };
};
const waitFor = async (what, test, ms) => {
  const until = Date.now() + ms;
  for (;;) {
    const v = await test();
    if (v) return v;
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await new Promise(r => setTimeout(r, 5000));
  }
};
const clickhouse = verb => execFileSync('docker', ['compose', '-p', project, verb, 'clickhouse'], { cwd: localPath, stdio: 'inherit' });

const tenant = (await api('GET', '/tenants')).body.items[0].id;
const root = `/tenants/${tenant}`;
const definition = { name: `Platform health stalled ${run}`, template: 'HealthStalled', severity: 'Critical', threshold: 1, recoveryThreshold: 0.5,
  window: '00:05:00', forDuration: '00:00:00', recoveryDuration: '00:00:00' };
const alertsOf = async state => ((await api('GET', `${root}/alerts?state=${state}&limit=200`)).body?.items ?? []).filter(a => a.rule === key);

const browser = await launch();
try {
  // With ClickHouse stopped, every /api/ call of this page path must still answer: the shell reads /tenants and the alert page /alerts/{id}, /related and /notifications, all PostgreSQL.
  const alice = await signIn(browser, 'alice', problems);
  const s = step(alice);
  await s('stalled-health-fires-and-names-the-last-success', async () => {
    const created = await api('POST', `${root}/rules`, { key, ...definition });
    expect(created.status === 201 || created.status === 200, `creating the rule: ${created.status} ${created.text.slice(0, 200)}`);
    clickhouse('stop');
    const alert = await waitFor(`a firing alert of ${key}`, async () => (await alertsOf('firing'))[0], 4 * 60000);
    expect(alert.severity === 'Critical', `the alert is ${alert.severity}`);
    await alice.goto(`${base}/alerts/${alert.id}`);
    await alice.getByTestId('alert-why').filter({ hasText: 'last successful evaluation' }).waitFor({ timeout: 30000 });
    // The Overview's status line says the counts are stale too (the same `stale` flag the Services page shows as "· stale").
    // The API marks a row stale only after 3 intervals (90 s) and the Overview reads once, so wait for that first.
    await waitFor('every health row stale', async () => { const rows = (await api('GET', `${root}/health?subjectType=service`)).body?.items ?? []; return rows.length && rows.every(r => r.stale); }, 3 * 60000);
    await alice.goto(`${base}/`);
    await alice.getByTestId('overview-status').filter({ hasText: 'Health data is stale' }).waitFor({ timeout: 30000 });
    expect((await alice.getByTestId('overview-status').innerText()).includes('Counts may be out of date.'), 'the stale status line says the counts may be out of date');
  });
  await s('completed-passes-resolve-it', async () => {
    clickhouse('start');
    await waitFor(`${key} resolved`, async () => (await alertsOf('resolved'))[0], 6 * 60000);
  });
} finally {
  try { clickhouse('start'); } catch { /* already started, or the stack is gone */ }
  await api('PUT', `${root}/rules/${key}`, { ...definition, enabled: false }).catch(() => {});
  await browser.close();
}
finish(problems);
