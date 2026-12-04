// Alerting gaps D2 (docs/deployment.md "Scrape target down"): a Prometheus target that stops answering raises a Warning that names it, and it resolves once scrapes work again.
//   1. alice (admin) makes a rule scoped to the job `prom-demo` (ScrapeTargetDown, ForDuration 0, RecoveryDuration 0).
//   2. `docker compose stop prom-demo`: the Collector's scrape fails (up = 0); the rule fires, and the alert page's "why" names `prom-demo:9100`.
//   3. `docker compose start prom-demo` (also in `finally`): the next good scrape resolves the alert.
//   node e2e/scrape-target-down.mjs                 (BASE=http://localhost:5180 by default)
// Stops a container of the stack, so it runs only against a stack of its own with the site scrape on (deploy/local/e2e/run-all.sh): set JUICE_STACK_DEPLOY.
// It leaves prom-demo started. The rule is disabled at the end (there is no rule DELETE API).
import { execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
if (!process.env.JUICE_STACK_DEPLOY) skip('JUICE_STACK_DEPLOY is not set: this journey stops a container, so it needs a stack of its own');
const { launch, signIn, tokenFor, steps, expect, finish, base, keycloak } = await import('./lib.mjs');
const { localPath } = await import('./stack.mjs');
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const JOB = 'prom-demo';
const run = randomBytes(3).toString('hex');
const key = `e2e-scrape-down-${run}`;
const problems = [];
const step = steps('scrape-target-down', problems);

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
const compose = verb => execFileSync('docker', ['compose', verb, JOB], { cwd: localPath, stdio: 'inherit' });

const tenant = (await api('GET', '/tenants')).body.items[0].id;
const root = `/tenants/${tenant}`;
const definition = { name: `Scrape target down ${run}`, template: 'ScrapeTargetDown', severity: 'Warning', service: JOB, threshold: 0,
  window: '00:01:00', forDuration: '00:00:00', recoveryDuration: '00:00:00' };
const alertsOf = async state => ((await api('GET', `${root}/alerts?state=${state}&limit=200`)).body?.items ?? []).filter(a => a.rule === key);

const browser = await launch();
try {
  const alice = await signIn(browser, 'alice', problems);
  const s = step(alice);
  await s('stopped-target-fires-and-names-the-target', async () => {
    const created = await api('POST', `${root}/rules`, { key, ...definition });
    expect(created.status === 201 || created.status === 200, `creating the rule: ${created.status} ${created.text.slice(0, 200)}`);
    compose('stop');
    const alert = await waitFor(`a firing alert of ${key}`, async () => (await alertsOf('firing'))[0], 6 * 60000);
    expect(alert.severity === 'Warning', `the alert is ${alert.severity}`);
    await alice.goto(`${base}/alerts/${alert.id}`);
    await alice.getByTestId('alert-why').filter({ hasText: 'prom-demo:9100' }).waitFor({ timeout: 30000 });
  });
  await s('first-good-scrape-resolves-it', async () => {
    compose('start');
    await waitFor(`${key} resolved`, async () => (await alertsOf('resolved'))[0], 6 * 60000);
  });
} finally {
  try { compose('start'); } catch { /* already started, or the stack is gone */ }
  await api('PUT', `${root}/rules/${key}`, { ...definition, enabled: false }).catch(() => {});
  await browser.close();
}
finish(problems);
