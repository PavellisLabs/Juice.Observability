// Alerting gaps D1 (docs/deployment.md "Service down"): a service that stops reporting turns Offline, and a Critical alert says so.
//   1. A service `e2e-down-<run>` sends spans for 1 minute and stops. Its health turns Offline after the grace (5 minutes).
//   2. alice (admin) makes a rule scoped to it (ServiceDown, ForDuration 0); it fires, and the alert page's "why" says the service is Offline.
//   node e2e/service-down.mjs                 (BASE=http://localhost:5180 by default)
// Leaves an Offline service behind (it stays Offline, and unretired, for the stack's life), so it runs only against a stack of its own: set JUICE_STACK_DEPLOY
// (deploy/local/e2e/run-all.sh does). The rule is disabled at the end (there is no rule DELETE API). It needs another service sending in the same
// environment (the demo traffic's): a service alone in its environment is held as a silent environment, by design. Exits 0 with "skipped" otherwise.
import { randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { request } from 'node:https';
const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
if (!process.env.JUICE_STACK_DEPLOY) skip('JUICE_STACK_DEPLOY is not set: this journey leaves an Offline service, so it needs a stack of its own');
const { launch, signIn, tokenFor, steps, expect, finish, base, keycloak } = await import('./lib.mjs');
const { collectorPort, localDir } = await import('./stack.mjs');
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const run = randomBytes(3).toString('hex');
const SERVICE = `e2e-down-${run}`;
const key = `e2e-down-${run}`;
const problems = [];
const step = steps('service-down', problems);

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
// One server span, through the stack's own Collector (its port, CA and token).
const sendSpan = () => new Promise((resolve, reject) => {
  const ca = readFileSync(`${localDir}secrets/tls/ca.crt`);
  const token = readFileSync(`${localDir}secrets/otlp-tokens`, 'utf8').split(/\s/)[0];
  const end = BigInt(Date.now()) * 1000000n;
  const body = JSON.stringify({ resourceSpans: [{ resource: { attributes: [{ key: 'service.name', value: { stringValue: SERVICE } }] },
    scopeSpans: [{ spans: [{ traceId: randomBytes(16).toString('hex'), spanId: randomBytes(8).toString('hex'), name: 'GET /', kind: 2,
      startTimeUnixNano: `${end - 5000000n}`, endTimeUnixNano: `${end}`, status: { code: 1 } }] }] }] });
  const req = request(`https://localhost:${collectorPort}/v1/traces`, { method: 'POST', ca, headers: { authorization: `Bearer ${token}`, 'content-type': 'application/json' } },
    res => { res.resume(); res.on('end', () => (res.statusCode === 200 ? resolve() : reject(new Error(`sending a span: HTTP ${res.statusCode}`)))); });
  req.on('error', reject);
  req.end(body);
});

const tenant = (await api('GET', '/tenants')).body.items[0].id;
const root = `/tenants/${tenant}`;
const health = async () => ((await api('GET', `${root}/health?subjectType=service&limit=200`)).body?.items ?? []);
if (!(await health()).some(h => h.state === 'Healthy')) skip('no Healthy service on this stack: run the demo traffic first, a service alone in its environment is held as silent');

const browser = await launch();
try {
  const alice = await signIn(browser, 'alice', problems);
  const s = step(alice);
  await s('service-reports-then-stops', async () => {
    for (let i = 0; i < 6; i++) { await sendSpan(); await new Promise(r => setTimeout(r, 10000)); }
    await waitFor(`${SERVICE} Offline`, async () => (await health()).some(h => h.subjectName === SERVICE && h.state === 'Offline'), 12 * 60000);
  });
  await s('critical-alert-says-offline', async () => {
    const definition = { name: `Service down ${run}`, template: 'ServiceDown', severity: 'Critical', service: SERVICE, threshold: 0, forDuration: '00:00:00' };
    const created = await api('POST', `${root}/rules`, { key, ...definition });
    expect(created.status === 201 || created.status === 200, `creating the rule: ${created.status} ${created.text.slice(0, 200)}`);
    const alert = await waitFor(`a firing alert of ${key}`, async () => ((await api('GET', `${root}/alerts?state=firing&limit=200`)).body?.items ?? []).find(a => a.rule === key), 5 * 60000);
    expect(alert.severity === 'Critical', `the alert is ${alert.severity}`);
    await alice.goto(`${base}/alerts/${alert.id}`);
    await alice.getByTestId('alert-why').filter({ hasText: 'Offline' }).waitFor({ timeout: 30000 });
    await api('PUT', `${root}/rules/${key}`, { ...definition, enabled: false });
  });
} finally {
  await api('PUT', `${root}/rules/${key}`, { name: `Service down ${run}`, template: 'ServiceDown', severity: 'Critical', service: SERVICE, threshold: 0, forDuration: '00:00:00', enabled: false }).catch(() => {});
  await browser.close();
}
finish(problems);
