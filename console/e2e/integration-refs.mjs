// Integration core I2 through the browser: external references, mappings and relationship evidence, with the test-only plugin `sample.jobs`.
//   1. alice (admin) creates, validates and enables a sample.jobs instance (through the API). Its runs report a reference, a mapping and a relationship.
//   2. The mapped service's page shows the "integrations.service-refs" section; the Dependencies page shows the dotted edge ("declared by
//      integration"), and a selected edge shows the instance and the evidence, with no trace links.
//   3. The instance page lists its References; a reference's page shows its attributes and mappings with their basis.
//   4. alice declares a mapping to another service from the picker: the plugin's mapping is shown superseded (history kept). Removing it brings the
//      plugin's mapping back. The reference's page says to reload when someone else changed the reference first (412), which the journey checks by API.
//   5. victor (viewer) sees the reference read-only: no mapping controls, and his API declare is refused (403).
//   node e2e/integration-refs.mjs                 (BASE=http://localhost:5180 by default)
// Needs the stack up with the test module `sample` (plugin `sample.jobs`, with the I2 hook: it reports one reference mapped to a service, and one
// relationship between two services), at least two services seen (the demo traffic), and a short Modules:integrations:PollInterval. The secret's
// env var must exist on the API host, named by SECRET_REF. Exits 0 with "skipped" when the stack, deploy/local/.env or the plugin isn't there.
//   SECRET_REF=env:JUICE_INTEGRATION_SAMPLE_TOKEN PLUGIN_KEY=sample.jobs node e2e/integration-refs.mjs
import { randomBytes } from 'node:crypto';
const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
let lib;
try { lib = await import('./lib.mjs'); } catch (e) { skip(`the local stack's deploy/local/.env can't be read (${e.code ?? e.message})`); }
const { launch, signIn, tokenFor, steps, expect, finish, base, keycloak } = lib;
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const PLUGIN_KEY = process.env.PLUGIN_KEY ?? 'sample.jobs';
const SECRET_REF = process.env.SECRET_REF ?? 'env:JUICE_INTEGRATION_SAMPLE_TOKEN';
const RUN_WAIT_MS = Number(process.env.RUN_WAIT_MS ?? 180000);
const name = `e2e-refs-${randomBytes(3).toString('hex')}`;
const problems = [];
const expected = [];     // refusals the journey causes on purpose (the viewer's mutation), so they aren't problems
const onError = e => { if (/http 403 \S*\/integrations\//.test(e) || /Failed to load resource.*status of 403/.test(e)) expected.push(e); else problems.push(e); };
const step = steps('integration-refs', problems);

const tokens = {};
const api = async (user, method, path, body, headers = {}) => {
  tokens[user] ??= await tokenFor(user);
  const r = await fetch(`${base}/api/v1${path}`, { method, headers: { Authorization: `Bearer ${tokens[user]}`, 'Content-Type': 'application/json', ...headers },
    body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await r.text();
  let json = null; try { json = JSON.parse(text); } catch { /* not JSON */ }
  return { status: r.status, body: json, text, etag: r.headers.get('etag') };
};
const tenant = (await api('alice', 'GET', '/tenants')).body.items[0].id;
const root = `/tenants/${tenant}/integrations`;
const plugins = (await api('alice', 'GET', `${root}/plugins`)).body;
if (!Array.isArray(plugins) || !plugins.some(p => p.key === PLUGIN_KEY)) skip(`the stack has no ${PLUGIN_KEY} integration plugin`);
const services = ((await api('alice', 'GET', `/tenants/${tenant}/resources?type=service&limit=200`)).body?.items ?? []).filter(s => !s.retiredAt);
if (services.length < 2) skip('the stack has fewer than two services (run e2e/demo-traffic.mjs first)');
const instance = async () => (await api('alice', 'GET', `${root}/instances?limit=200`)).body.items.find(i => i.name === name);
const refs = async id => (await api('alice', 'GET', `${root}/external-refs?instance=${id}&limit=50`)).body?.items ?? [];
const waitFor = async (what, test, ms = RUN_WAIT_MS) => {
  const until = Date.now() + ms;
  for (;;) {
    const v = await test();
    if (v) return v;
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await new Promise(r => setTimeout(r, 3000));
  }
};

let created, ref, mapped;
const browser = await launch();
try {
  const alice = await signIn(browser, 'alice', problems, onError);
  const as = step(alice, 'alice');

  await as('setup', async () => {
    const plugin = plugins.find(p => p.key === PLUGIN_KEY);
    const secret = plugin.secrets?.[0]?.name ?? 'token';
    const made = await api('alice', 'POST', `${root}/instances`, { pluginKey: PLUGIN_KEY, name, config: { outcome: 'Succeeded', baseUrl: 'https://jobs.example.test' }, secretRefs: { [secret]: SECRET_REF } },
      { 'Idempotency-Key': randomBytes(8).toString('hex') });
    expect(made.status === 201 || made.status === 200, `create: ${made.status} ${made.text.slice(0, 200)}`);
    created = made.body;
    expect((await api('alice', 'POST', `${root}/instances/${created.id}/validate`, {})).status === 200, 'validate');
    expect((await api('alice', 'POST', `${root}/instances/${created.id}/enable`, {})).status === 200, 'enable');
    ref = await waitFor('a reported reference with a mapping', async () => {
      for (const r of await refs(created.id)) { const full = (await api('alice', 'GET', `${root}/external-refs/${r.id}`)).body; if (full?.mappings?.some(m => !m.supersededAt)) return full; }
      return null;
    });
    mapped = ref.mappings.find(m => !m.supersededAt && m.subjectType.toLowerCase() === 'service');
    expect(!!mapped, 'sample.jobs maps its reference to a service');
  });

  await as('service-page-section', async () => {
    await alice.goto(`${base}/services/${mapped.subjectId}`);
    const section = alice.locator('[data-testid="evidence-integrations.service-refs"]');
    await section.waitFor({ timeout: 30000 });
    const body = await section.innerText();
    expect(body.includes(ref.displayName), `the section lists the reference: ${body.slice(0, 200)}`);
    expect(/not verified/i.test(body), 'the section says the text is not verified');
  });

  await as('topology-dotted-edge', async () => {
    const topology = (await api('alice', 'GET', `/tenants/${tenant}/topology`)).body;
    const edge = topology.integration?.edges?.find(e => e.instanceId === created.id);
    expect(!!edge, 'the topology has the integration edge');
    expect(edge.confidence === 'declared', `edge confidence: ${edge.confidence}`);
    expect(!topology.edges.some(e => e.id === edge.id), 'a plugin edge is never among the trace edges');
    await alice.goto(`${base}/topology`);
    await alice.locator('[data-testid=legend-integration]').waitFor({ timeout: 30000 });
    expect((await alice.locator('[data-testid=legend-integration]').innerText()).includes('declared by integration'), 'the legend names it');
    await alice.goto(`${base}/topology?edge=${edge.id}`);
    await alice.locator('[data-testid=integration-edge]').waitFor({ timeout: 30000 });
    expect((await alice.locator('[data-testid=integration-edge-name]').innerText()) === edge.integration, 'the panel names the integration');
    expect((await alice.locator('[data-testid=integration-edge-evidence]').innerText()) === edge.evidence, 'the panel shows the evidence');
    expect(await alice.locator('[data-testid=integration-edge] a[href*="/traces"]').count() === 0, 'no trace links on an integration edge');
  });

  await as('instance-references', async () => {
    await alice.goto(`${base}/integrations/${created.id}`);
    await alice.locator('[data-testid=instance-refs]').waitFor({ timeout: 20000 });
    await alice.locator('[data-testid=ref-row]').first().waitFor({ timeout: 20000 });
    await alice.locator('[data-testid=ref-link]', { hasText: ref.displayName }).click();
    await alice.waitForURL(/\/refs\/[0-9a-f-]{36}/, { timeout: 20000 });
    await alice.locator('[data-testid=ref-detail]').waitFor();
    await alice.locator('[data-testid=mapping-row]').first().waitFor();
    expect((await alice.locator('[data-testid=mapping-basis]').first().innerText()).length > 0, 'a mapping shows its basis');
  });

  await as('declare-keeps-history', async () => {
    const other = services.find(s => s.id !== mapped.subjectId);
    await alice.locator('[data-testid=declared-add], [data-testid=declared-change]').first().click();
    await alice.locator('[data-testid=subject-picker]').waitFor();
    await alice.fill('[data-testid=subject-search]', other.displayName);
    await alice.locator('[data-testid=subject-option]', { hasText: other.displayName }).first().locator('[data-testid=subject-choose]').click();
    await alice.click('[data-testid=declare-save]');
    await alice.locator('[data-testid=declared-subject]').filter({ hasText: other.displayName }).waitFor({ timeout: 20000 });
    await alice.locator('[data-testid=mapping-row][data-superseded=true]').first().waitFor({ timeout: 20000 });
    const full = (await api('alice', 'GET', `${root}/external-refs/${ref.id}`)).body;
    expect(full.mappings.some(m => m.basis === 'declared' && m.subjectId === other.id && !m.supersededAt), 'the declared mapping is active');
    expect(full.mappings.some(m => m.id === mapped.id && m.supersededAt), 'the plugin mapping is kept, superseded');
  });

  await as('stale-etag-412', async () => {
    const current = (await api('alice', 'GET', `${root}/external-refs/${ref.id}`)).body;
    const other = services.find(s => s.id !== current.mappings.find(m => m.basis === 'declared' && !m.supersededAt).subjectId);
    const stale = await api('alice', 'PUT', `${root}/external-refs/${ref.id}/mappings/declared/service`, { subjectId: other.id }, { 'If-Match': '"stale"' });
    expect(stale.status === 412, `a stale If-Match is refused: ${stale.status}`);
    const missing = await api('alice', 'PUT', `${root}/external-refs/${ref.id}/mappings/declared/service`, { subjectId: other.id });
    expect(missing.status === 428, `a missing If-Match is refused: ${missing.status}`);
  });

  const victor = await signIn(browser, 'victor', problems, onError);
  const vs = step(victor, 'victor');
  await vs('read-only', async () => {
    await victor.goto(`${base}/integrations/${created.id}/refs/${ref.id}`);
    await victor.locator('[data-testid=ref-detail]').waitFor({ timeout: 20000 });
    expect(await victor.locator('[data-testid=mapping-admin]').count() === 0, 'a viewer has no mapping controls');
    expect(await victor.locator('[data-testid=mapping-readonly]').count() === 1, 'a viewer is told it is read-only');
    const current = (await api('victor', 'GET', `${root}/external-refs/${ref.id}`)).body;
    const refused = await api('victor', 'PUT', `${root}/external-refs/${ref.id}/mappings/declared/service`, { subjectId: mapped.subjectId }, { 'If-Match': `"${current.etag}"` });
    expect(refused.status === 403, `a viewer's declare is refused: ${refused.status}`);
  });

  await as('remove-restores', async () => {
    await alice.goto(`${base}/integrations/${created.id}/refs/${ref.id}`);
    await alice.locator('[data-testid=declared-remove]').first().click();
    await alice.locator('[data-testid=declared-add]').first().waitFor({ timeout: 20000 });
    // The page shows "add" as soon as the request is sent; the API has the answer a moment later.
    const back = await waitFor('the plugin mapping back', async () => {
      const full = (await api('alice', 'GET', `${root}/external-refs/${ref.id}`)).body;
      return full.mappings.some(m => m.id === mapped.id && !m.supersededAt);
    }, 20000).catch(() => false);
    expect(back, 'the plugin mapping is back after the declared one is removed');
  });
} finally {
  // Leave nothing behind when a step failed midway: disable, then delete (its references, mappings and evidence go with it).
  try {
    const left = await instance();
    if (left) {
      await api('alice', 'POST', `${root}/instances/${left.id}/disable`, {});
      const fresh = (await api('alice', 'GET', `${root}/instances/${left.id}`)).body;
      await fetch(`${base}/api/v1${root}/instances/${left.id}`, { method: 'DELETE', headers: { Authorization: `Bearer ${tokens['alice']}`, 'If-Match': `"${fresh.etag}"` } });
    }
  } catch { /* best effort */ }
  await browser.close();
}
if (expected.length) console.log(`expected refusals: ${expected.length}`);
finish(problems);
