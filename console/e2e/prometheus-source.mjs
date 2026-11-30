// Core 2.0 M6 D (docs/prometheus.md): a service that speaks Prometheus and nothing else, through the platform Collector.
//   1. alice (admin) opens Services: `prom-demo`, which sends no OTLP (its /metrics page is scraped by the Collector's prometheus/site receiver), is listed with health.
//   2. Its page lists its scraped metric, demo_queue_depth (the Prometheus name, kept).
//   3. A MetricThreshold rule on that metric (a Phase 12 rule, made through the API as the Rules page does) fires, and the alert shows in Alerts.
//   4. The tenant is the deployment's: the target's hostile labels (juice.platform_tenant_id and others) did not reach the stored resource.
//   node e2e/prometheus-source.mjs                 (BASE=http://localhost:5180 by default)
// Needs the stack with the site scrape on: deploy/local/e2e/run-all.sh's overlay (collector/prometheus-site.yaml and the prom-demo target). Exits 0
// with "skipped" when the stack, or that scrape, isn't there (run-all.sh's strict mode counts a skip as a failure).
import { randomBytes } from 'node:crypto';
const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
let lib;
try { lib = await import('./lib.mjs'); } catch (e) { skip(`the local stack's deploy/local/.env can't be read (${e.code ?? e.message})`); }
const { launch, signIn, tokenFor, steps, expect, finish, base, keycloak } = lib;
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const SERVICE = 'prom-demo';
const METRIC = 'demo_queue_depth';
const run = randomBytes(3).toString('hex');
const key = `e2e-prom-${run}`;
const problems = [];
const step = steps('prometheus-source', problems);

const tokens = {};
const api = async (user, method, path, body) => {
  tokens[user] ??= await tokenFor(user);
  const r = await fetch(`${base}/api/v1${path}`, { method, headers: { Authorization: `Bearer ${tokens[user]}`, 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await r.text();
  let json = null; try { json = JSON.parse(text); } catch { /* not JSON */ }
  return { status: r.status, body: json, text };
};
const waitFor = async (what, test, ms = 240000) => {
  const until = Date.now() + ms;
  for (;;) {
    const v = await test();
    if (v) return v;
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await new Promise(r => setTimeout(r, 3000));
  }
};
const tenant = (await api('alice', 'GET', '/tenants')).body.items[0].id;
const root = `/tenants/${tenant}`;
const findService = async () => {
  const page = (await api('alice', 'GET', `${root}/resources?type=service&limit=200`)).body;
  return (page?.items ?? []).find(r => r.key === SERVICE) ?? null;
};
// Skip, not fail, when this stack doesn't scrape the target at all (a plain `docker compose up`).
if (!await waitFor('the first scrape', findService, 90000).catch(() => null)) skip(`${SERVICE} is not discovered: this stack's Collector does not scrape it (the e2e overlay does)`);

const browser = await launch();
try {
  const alice = await signIn(browser, 'alice', problems);
  const s = step(alice);
  let service;
  await s('service-listed-with-health', async () => {
    service = await waitFor(`${SERVICE} in the service list`, findService);
    const health = await waitFor(`health of ${SERVICE}`, async () => {
      const h = (await api('alice', 'GET', `${root}/health?subjectType=service&limit=200`)).body?.items?.find(i => i.subjectName === SERVICE);
      return h && h.state !== 'Unknown' ? h : null;
    });
    expect(health.state === 'Healthy', `${SERVICE} health is ${health.state}: ${(health.reasons ?? []).join(', ')}`);
    await alice.goto(`${base}/services?range=15m`);
    const row = alice.locator('table.jc-table tbody tr', { hasText: SERVICE }).first();
    await row.waitFor({ timeout: 30000 });
    await row.locator('jc-health').first().waitFor({ timeout: 10000 });
    console.log(`  ${SERVICE}: ${(await row.locator('jc-health').first().textContent()).trim()}`);
  });
  await s('metric-in-the-catalog', async () => {
    const names = await waitFor(`${METRIC} in the catalog`, async () => {
      const items = (await api('alice', 'GET', `${root}/telemetry/metrics?serviceId=${service.id}`)).body?.items ?? [];
      return items.some(m => m.name === METRIC) ? items.map(m => m.name) : null;
    });
    console.log(`  ${names.length} metrics of ${SERVICE}, including ${METRIC}`);
    await alice.goto(`${base}/services/${service.id}`);
    await alice.getByText(SERVICE, { exact: false }).first().waitFor({ timeout: 30000 });
  });
  await s('rule-fires-an-alert', async () => {
    const created = await api('alice', 'POST', `${root}/rules`, { key, name: `Prometheus queue ${run}`, template: 'MetricThreshold', severity: 'Warning',
      service: SERVICE, threshold: 100, forDuration: '00:00:00', window: '00:05:00', minimumSamples: 1,
      metric: { name: METRIC, kind: 'Gauge', aggregation: 'Max' } });
    expect(created.status === 201 || created.status === 200, `creating the rule: ${created.status} ${created.text.slice(0, 200)}`);
    await waitFor(`an alert of ${key}`, async () => ((await api('alice', 'GET', `${root}/alerts?state=firing&limit=200`)).body?.items ?? []).some(a => a.rule === key), 300000);
    await alice.goto(`${base}/alerts`);
    await alice.getByText(key, { exact: false }).first().waitFor({ timeout: 30000 });
  });
  await s('tenant-is-the-deployments', async () => {
    // Through the API's own telemetry read, which filters on the route tenant: the hostile series (demo_hostile) is found under this tenant only.
    const names = (await api('alice', 'GET', `${root}/telemetry/metrics?serviceId=${service.id}`)).body?.items?.map(m => m.name) ?? [];
    expect(names.includes('demo_hostile'), 'the hostile series did not arrive: this step would prove nothing');
    const resource = (await api('alice', 'GET', `${root}/resources/${service.id}`)).body;
    expect(!JSON.stringify(resource).includes('evil-'), `a hostile value reached the service's record: ${JSON.stringify(resource).slice(0, 300)}`);
  });
  // The rule stays (a rule is disabled, never deleted): disabled, so it fires nothing for the journeys that follow.
  await api('alice', 'PUT', `${root}/rules/${key}`, { template: 'MetricThreshold', name: `Prometheus queue ${run}`, severity: 'Warning', service: SERVICE,
    threshold: 100, forDuration: '00:00:00', window: '00:05:00', minimumSamples: 1, enabled: false, metric: { name: METRIC, kind: 'Gauge', aggregation: 'Max' } });
} finally {
  await browser.close();
}
finish(problems);
