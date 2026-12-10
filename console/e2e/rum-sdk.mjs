// RUM-1b through a real browser and the real Gateway (RUM=1 deploy/local/e2e/run-all.sh, or ONLY=rum-sdk): pages built with
// @juice-js/observability-rum (sdk/browser-rum/dist, built here if missing) on fake origins that Playwright serves from e2e/rum-pages.
//   1. register: a browser application for https://shop.rum-e2e.test through the API (admin), with its app key.
//   2. shop: the page calls its API (api.rum-e2e.test, in propagateTo) and a third party (third.rum-e2e.test): only the API gets traceparent (AC-54).
//      It throws an error and moves to a SPA route; leaving it flushes vitals with sendBeacon.
//   3. canary (AC-53): a password typed, an e-mail address in the path, a token in a query, a bearer token in an error: none is in rum.*.
//   4. unregistered: the same key from https://other.rum-e2e.test: the Gateway refuses it and nothing is stored.
//   5. stored: page views with route templates, an error, vitals in rum.* under the registration's service.
//   node e2e/rum-sdk.mjs
import { execSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';
import { base, env, expect, finish, keycloak, steps, tokenFor } from './lib.mjs';

const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
const gateway = `https://localhost:${process.env.JUICE_STACK_RUM_GATEWAY_PORT ?? 4330}`;
const clickhouse = `http://127.0.0.1:${process.env.JUICE_STACK_CLICKHOUSE_PORT ?? 8123}`;
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const pages = fileURLToPath(new URL('./rum-pages/', import.meta.url));
const sdk = fileURLToPath(new URL('../../sdk/browser-rum/', import.meta.url));
if (!existsSync(`${sdk}dist/observability-rum.min.js`)) execSync('npm ci --no-audit --no-fund && npm run build', { cwd: sdk, stdio: 'inherit' });
const sdkBundle = readFileSync(`${sdk}dist/observability-rum.min.js`);

const run = randomBytes(3).toString('hex');
const name = `shop-${run}`;
const problems = [];
const token = await tokenFor('erin');
const api = async (method, path, body) => {
  const r = await fetch(`${base}/api/v1${path}`, { method, headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await r.text();
  let json = null; try { json = JSON.parse(text); } catch { /* not JSON */ }
  return { status: r.status, body: json, text };
};
/** platform_reader reads every tenant's rows (the API filters per tenant); this journey filters by its own service name. */
const query = async sql => {
  const r = await fetch(`${clickhouse}/?default_format=TabSeparated`, { method: 'POST', body: sql,
    headers: { 'X-ClickHouse-User': 'platform_reader', 'X-ClickHouse-Key': env.CLICKHOUSE_PLATFORM_PASSWORD ?? '' } });
  if (!r.ok) throw new Error(`clickhouse ${r.status}: ${(await r.text()).slice(0, 200)}`);
  return (await r.text()).trim();
};
const count = async sql => Number(await query(sql));
const waitFor = async (what, test, ms = 90000) => {
  for (const until = Date.now() + ms; ;) {
    const v = await test();
    if (v) return v;
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await new Promise(r => setTimeout(r, 3000));
  }
};

const tenant = (await api('GET', '/tenants')).body.items[0].id;
const ours = `ResourceAttributes['service.name'] = '${name}'`;

// A public origin calling the stack's local Gateway: let Chromium's private network checks pass, as lib.launch does for a served Console.
const browser = await chromium.launch({ executablePath: process.env.BROWSER ?? 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true,
  args: ['--disable-features=LocalNetworkAccessChecks,PrivateNetworkAccessSendPreflights,BlockInsecurePrivateNetworkRequests'] });
const context = await browser.newContext({ ignoreHTTPSErrors: true });   // the Gateway's certificate is from the stack's local CA
const seen = [];
const cors = { 'Access-Control-Allow-Origin': '*', 'Access-Control-Allow-Headers': 'traceparent, content-type', 'Access-Control-Allow-Methods': 'GET, POST' };
await context.route(/^https:\/\/(api|third)\.rum-e2e\.test\//, route => {
  const request = route.request();
  if (request.method() !== 'OPTIONS') seen.push({ url: request.url(), traceparent: request.headers().traceparent ?? null });
  return route.fulfill({ status: 200, headers: cors, contentType: 'application/json', body: '{}' });
});
await context.route(/^https:\/\/(shop|other)\.rum-e2e\.test\//, route => {
  const path = new URL(route.request().url()).pathname;
  if (path === '/observability-rum.min.js') return route.fulfill({ body: sdkBundle, contentType: 'text/javascript' });
  return route.fulfill({ body: readFileSync(`${pages}${path.startsWith('/account/') ? 'canary' : 'shop'}.html`), contentType: 'text/html' });
});
const page = await context.newPage();
page.on('pageerror', e => { if (!/e2e shop failure|sign-in failed/.test(e.message)) problems.push(`pageerror: ${e.message}`); });
const step = steps('rum-sdk', problems)(page);
let appKey;

await step('register', async () => {
  const r = await api('POST', `/tenants/${tenant}/rum/registrations`, { serviceNamespace: 'e2e-rum', serviceName: name, environment: 'e2e', profile: 'internal',
    allowedOrigins: ['https://shop.rum-e2e.test'], propagationOrigins: ['https://api.rum-e2e.test'], queryAllowlist: ['page'], sampleRate: 1 });
  expect(r.status === 201, `registration: ${r.status} ${r.text.slice(0, 200)}`);
  appKey = r.body.keys[0].key;
  expect(/^jrk_[0-9a-f]{32}$/.test(appKey), 'the registration answers with an app key');
  await context.addInitScript(config => { window.RUM_E2E = config; }, { endpoint: gateway, appKey, sampleRate: 1 });
});

await step('shop', async () => {
  const posts = [];
  page.on('response', r => { if (r.url().startsWith(gateway)) posts.push(r.status()); });
  await page.goto('https://shop.rum-e2e.test/orders/42?token=SECRET123');
  await page.waitForFunction(() => performance.getEntriesByType('paint').length > 0);
  await page.click('#next');
  await page.waitForSelector('body[data-routed="yes"]');
  await waitFor('both requests', async () => seen.length >= 2, 10000);
  const firstParty = seen.find(s => s.url.startsWith('https://api.rum-e2e.test/'));
  const third = seen.find(s => s.url.startsWith('https://third.rum-e2e.test/'));
  expect(/^00-[0-9a-f]{32}-[0-9a-f]{16}-01$/.test(firstParty?.traceparent ?? ''), `the first-party API got traceparent: ${firstParty?.traceparent}`);
  expect(third && third.traceparent === null, 'the third party got no traceparent (AC-54)');
  // Leaving the page hides it: the last vitals go out with sendBeacon.
  await page.goto('about:blank');
  expect(!posts.some(s => s !== 202), `the Gateway accepted every post: ${posts.join(', ')}`);
});

await step('canary', async () => {
  await page.goto('https://shop.rum-e2e.test/account/jane.doe@example.com/reset?token=SECRET123');
  await page.fill('#password', 'hunter2-canary');
  await page.click('#sign-in');
  await waitFor('the canary API call', async () => seen.some(s => s.url.includes('/session?')), 10000);
  await page.waitForTimeout(500);
  await page.goto('about:blank');
});

await step('unregistered', async () => {
  const refused = [];
  page.on('response', r => { if (r.url().startsWith(gateway) && r.request().method() === 'POST') refused.push(r.status()); });
  await page.goto('https://other.rum-e2e.test/unregistered-origin');
  await page.waitForTimeout(1000);
  await page.goto('about:blank');
  // sendBeacon's answers aren't seen by the page; a keepalive fetch's are.
  expect(refused.every(s => s === 403), `the Gateway refused the unregistered origin: ${refused.join(', ')}`);
});

await step('stored', async () => {
  await waitFor('page views in rum.rum_traces', async () =>
    await count(`SELECT count() FROM rum.rum_traces WHERE ${ours} AND SpanName = 'page_view'`) >= 2);
  const routes = (await query(`SELECT DISTINCT SpanAttributes['juice.rum.route'] FROM rum.rum_traces WHERE ${ours} AND SpanName = 'page_view' ORDER BY 1`)).split('\n');
  expect(routes.includes('/orders/:id') && routes.includes('/orders/:orderId'), `page view routes are templates: ${routes.join(', ')}`);
  await waitFor('the error in rum.rum_logs', async () =>
    await count(`SELECT count() FROM rum.rum_logs WHERE ${ours} AND LogAttributes['juice.rum.error.kind'] = 'error'`) >= 1);
  await waitFor('web vitals in rum.rum_logs', async () =>
    await count(`SELECT count() FROM rum.rum_logs WHERE ${ours} AND LogAttributes['juice.rum.vital.name'] != ''`) >= 1);
  const apiCalls = await query(`SELECT SpanAttributes['url.template'], SpanAttributes['url.query'], SpanAttributes['juice.rum.propagated']
    FROM rum.rum_traces WHERE ${ours} AND SpanAttributes['server.address'] = 'api.rum-e2e.test' AND SpanAttributes['url.template'] = '/orders/:id'`);
  expect(apiCalls.split('\n').includes('/orders/:id\tpage=:id\ttrue'), `the API call is a template with the allowlisted query only: ${apiCalls}`);
});

await step('canary-absent', async () => {
  const canaries = ['hunter2-canary', 'SECRET123', 'jane.doe', 'canarybearer0123456789', 'Mozilla'];
  const hit = c => `positionCaseInsensitive(concat(toString(ResourceAttributes), toString(%ATTRS%)%BODY%), '${c}') > 0`;
  for (const [table, attrs, body] of [['rum_traces', 'SpanAttributes', ''], ['rum_logs', 'LogAttributes', ', Body']]) {
    const where = canaries.map(c => hit(c).replace('%ATTRS%', attrs).replace('%BODY%', body)).join(' OR ');
    const found = await count(`SELECT count() FROM rum.${table} WHERE ${ours} AND (${where})`);
    expect(found === 0, `rum.${table} holds a canary value (${found} rows)`);
  }
  const canaryError = await count(`SELECT count() FROM rum.rum_logs WHERE ${ours} AND LogAttributes['exception.message'] LIKE 'sign-in failed for %'`);
  expect(canaryError === 1, `the canary error is stored, masked (${canaryError} rows)`);
});

await step('unregistered-absent', async () => {
  const stored = await count(`SELECT count() FROM rum.rum_traces WHERE SpanAttributes['juice.rum.route'] = '/unregistered-origin'`);
  expect(stored === 0, `nothing from the unregistered origin is stored (${stored} rows)`);
});

await browser.close();
finish(problems);
