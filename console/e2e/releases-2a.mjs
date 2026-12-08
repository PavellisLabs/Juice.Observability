// Phase 2a through the browser (#199): a release part-way through its rollout.
//   1. Seven instances of a new service report version 1.4.0; once discovered, three more report 1.5.0, so discovery records the version change.
//   2. The API reads the release as rolling, 3 of 10 instances on 1.5.0.
//   3. The service's Releases tab lists it; its page shows "1.4.0 → 1.5.0", the rollout bar at 3 of 10 and "3 of 10 instances on 1.5.0 · 7 on 1.4.0",
//      and at 390 px nothing runs off the screen.
//   4. (2b, #233) Before and after reads the comparison endpoint: a table with signal rows, no load error.
//   node e2e/releases-2a.mjs                 (BASE=http://localhost:5180 by default)
// Sends its telemetry to the stack's Collector (console/e2e/stack.mjs), as service e2e/e2e-release-<run> in environment production.
import { request } from 'node:https';
import { randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
const { launch, signIn, tokenFor, steps, expect, finish, base, keycloak } = await import('./lib.mjs');
const { localUrl, collectorPort } = await import('./stack.mjs');
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const run = randomBytes(3).toString('hex');
const NAME = `e2e-release-${run}`;
const ENV = 'production';
const problems = [];
const step = steps('releases-2a', problems);

const tokens = {};
const api = async (method, path) => {
  tokens.alice ??= await tokenFor('alice');
  const r = await fetch(`${base}/api/v1${path}`, { method, headers: { Authorization: `Bearer ${tokens.alice}` } });
  return { status: r.status, body: await r.json().catch(() => null) };
};
const waitFor = async (what, test, ms) => {
  for (const until = Date.now() + ms; ;) {
    const v = await test();
    if (v) return v;
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await new Promise(r => setTimeout(r, 5000));
  }
};

const ca = readFileSync(new URL('secrets/tls/ca.crt', localUrl));
const otlpToken = readFileSync(new URL('secrets/otlp-tokens', localUrl), 'utf8').split(/\s/)[0];
const attributes = values => Object.entries(values).map(([key, value]) => ({ key, value: { stringValue: value } }));
/** One server span from each instance, now. */
const report = (instances, version) => new Promise((resolve, reject) => {
  const at = BigInt(Date.now()) * 1000000n;
  const body = { resourceSpans: instances.map(i => ({
    resource: { attributes: attributes({ 'service.name': NAME, 'service.namespace': 'e2e', 'service.version': version, 'service.instance.id': `${NAME}-${i}`,
      'host.name': `${NAME}-${i}-host`, 'deployment.environment.name': ENV }) },
    scopeSpans: [{ spans: [{ traceId: randomBytes(16).toString('hex'), spanId: randomBytes(8).toString('hex'), name: 'GET /health', kind: 2,
      startTimeUnixNano: `${at}`, endTimeUnixNano: `${at + 5000000n}`, attributes: attributes({ 'http.route': '/health' }), status: { code: 1 } }] }],
  })) };
  const req = request(`https://localhost:${collectorPort}/v1/traces`, { method: 'POST', ca, headers: { authorization: `Bearer ${otlpToken}`, 'content-type': 'application/json' } },
    res => { res.resume(); res.on('end', () => (res.statusCode === 200 ? resolve() : reject(new Error(`traces: HTTP ${res.statusCode}`)))); });
  req.on('error', reject);
  req.end(JSON.stringify(body));
});

const tenant = (await api('GET', '/tenants')).body.items[0].id;
const root = `/tenants/${tenant}`;
const findService = async () => ((await api('GET', `${root}/resources?type=service&limit=200`)).body?.items ?? []).find(r => r.key === `e2e/${NAME}`) ?? null;
const releaseOf = async serviceId => ((await api('GET', `${root}/releases?serviceId=${serviceId}&environment=${ENV}`)).body?.items ?? []).find(r => r.toVersion === '1.5.0') ?? null;

const browser = await launch();
try {
  const alice = await signIn(browser, 'alice', problems);
  const s = step(alice);
  let service, release;
  await s('rollout-3-of-10', async () => {
    const old = [1, 2, 3, 4, 5, 6, 7];
    // Reported until discovered, then once more: the 1.4.0 instances must be known before 1.5.0 appears, or there is no change from 1.4.0.
    service = await waitFor(`${NAME} discovered`, async () => { await report(old, '1.4.0'); return findService(); }, 4 * 60000);
    await new Promise(r => setTimeout(r, 40000));
    release = await waitFor('the 1.5.0 release', async () => { await report([8, 9, 10], '1.5.0'); return releaseOf(service.id); }, 4 * 60000);
    // Instances are discovered a pass apart: wait until all ten count.
    release = await waitFor('3 of 10 on 1.5.0', async () => { const r = await releaseOf(service.id); return r?.instancesTotal === 10 ? r : null; }, 2 * 60000);
    expect(release.fromVersion === '1.4.0' && release.instancesOnNew === 3 && release.state === 'rolling',
      `the release is ${release.fromVersion} → ${release.toVersion}, ${release.instancesOnNew} of ${release.instancesTotal}, ${release.state}`);
  });
  await s('releases-tab-lists-it', async () => {
    await alice.goto(`${base}/services/${service.id}?tab=releases&env=${ENV}&range=1h`);
    await alice.getByTestId(`release-${release.id}`).click();
    await alice.getByTestId('release-title').filter({ hasText: '1.4.0 → 1.5.0' }).waitFor({ timeout: 15000 });
  });
  await s('release-page-rollout', async () => {
    const rollout = alice.getByTestId('release-rollout');
    await rollout.filter({ hasText: '3 of 10 instances on 1.5.0 · 7 on 1.4.0' }).waitFor({ timeout: 5000 });
    const bar = rollout.getByRole('progressbar');
    expect(await bar.getAttribute('aria-valuenow') === '3' && await bar.getAttribute('aria-valuemax') === '10',
      `the rollout bar is ${await bar.getAttribute('aria-valuenow')} of ${await bar.getAttribute('aria-valuemax')}`);
    // Loaded at 390, as a phone opens it: a resize of the rendered desktop page can be measured before the shell has adapted.
    await alice.setViewportSize({ width: 390, height: 844 });
    await alice.reload();
    await rollout.filter({ hasText: '3 of 10 instances on 1.5.0' }).waitFor({ timeout: 15000 });
    const { over, wide } = await alice.evaluate(() => ({
      over: document.documentElement.scrollWidth - innerWidth,
      wide: [...document.querySelectorAll('body *')].filter(e => e.getBoundingClientRect().right > innerWidth + 1).slice(0, 5)
        .map(e => `${e.tagName.toLowerCase()}${e.className && typeof e.className === 'string' ? '.' + e.className.trim().split(/s+/).join('.') : ''}`),
    }));
    expect(over <= 1, `the release page is ${over} px wider than a 390 px screen: ${wide.join(', ')}`);
  });
  await s('release-page-comparison', async () => {
    // 2b (#233): Before and after reads the real endpoint (#234), with no load error and a row per measured signal.
    const section = alice.getByTestId('release-comparison');
    await section.getByTestId('comparison-table').waitFor({ timeout: 30000 });
    expect(await section.locator('jc-load-error').count() === 0, 'the comparison shows a load error');
    const rows = await section.locator('[data-testid^="comparison-row-"]').count();
    expect(rows > 0, 'the comparison table has no signal rows');
  });
} finally {
  await browser.close();
}
finish(problems);
