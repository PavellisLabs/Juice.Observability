// RUM-1b through a real browser and the real Gateway (RUM=1 deploy/local/e2e/run-all.sh, or ONLY=rum-sdk): pages built with
// @juice-js/observability-rum (sdk/browser-rum/dist, built here every run) on fake origins that Playwright serves from e2e/rum-pages.
//   1. register: a browser application for https://shop.rum-e2e.test through the API (admin), with its app key.
//   2. shop: the page calls its API (api.rum-e2e.test, in propagateTo) and a third party (third.rum-e2e.test): only the API gets traceparent (AC-54).
//      It throws an error and moves to a SPA route. No post to the Gateway carries traceparent or a cookie; leaving the page (pagehide) posts too.
//   3. consent-pending: nothing posted, no session key stored, no traceparent; on grant the held items go out.
//   4. deny-after-grant: after the denial nothing is posted and the session key is gone.
//   5. unsampled (sampleRate 0): the API call gets no traceparent; the error is stored, no page view.
//   6. canary (AC-53): a password typed, an e-mail address in the path, tokens in queries, a bearer token, a password, a card number and an
//      e-mail address as an error name in errors: none is in rum.*.
//   7. unregistered: the same key from https://other.rum-e2e.test: the Gateway refuses it and nothing is stored.
//   8. stored: page views with route templates, errors, vitals and the API call in rum.*, per scenario; no span of the SDK's own posts.
//   node e2e/rum-sdk.mjs
import { execSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import { request as httpsRequest } from 'node:https';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';
import { base, env, expect, finish, keycloak, local, steps, tokenFor } from './lib.mjs';

const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
const gateway = `https://localhost:${process.env.JUICE_STACK_RUM_GATEWAY_PORT ?? 4330}`;
// ClickHouse is HTTPS only, with the stack's local CA (as verify.sh and the stack tests reach it).
const clickhousePort = Number(process.env.JUICE_STACK_CLICKHOUSE_PORT ?? 8443);
const ca = readFileSync(`${local}secrets/tls/ca.crt`);
// A desktop browser: the Gateway drops a headless or bot user agent (202, nothing stored), as verify.sh's gw_post does.
const userAgent = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36';
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const pages = fileURLToPath(new URL('./rum-pages/', import.meta.url));
const sdk = fileURLToPath(new URL('../../sdk/browser-rum/', import.meta.url));
execSync(`${existsSync(`${sdk}node_modules`) ? '' : 'npm ci --no-audit --no-fund && '}npm run build`, { cwd: sdk, stdio: 'inherit' });
const sdkBundle = readFileSync(`${sdk}dist/observability-rum.min.js`);

const run = randomBytes(3).toString('hex');
const name = `shop-${run}`;
const problems = [];
const token = await tokenFor('alice');   // registration is admin-only
const api = async (method, path, body) => {
  const r = await fetch(`${base}/api/v1${path}`, { method, headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await r.text();
  let json = null; try { json = JSON.parse(text); } catch { /* not JSON */ }
  return { status: r.status, body: json, text };
};
/** platform_reader reads every tenant's rows (the API filters per tenant); this journey filters by its own service name. */
const query = sql => new Promise((resolve, reject) => {
  const req = httpsRequest({ host: 'localhost', port: clickhousePort, path: '/?default_format=TabSeparated', method: 'POST', ca, timeout: 30000,
    headers: { 'X-ClickHouse-User': 'platform_reader', 'X-ClickHouse-Key': env.CLICKHOUSE_PLATFORM_PASSWORD ?? '' } }, res => {
    let text = '';
    res.setEncoding('utf8').on('data', c => text += c).on('end', () =>
      res.statusCode === 200 ? resolve(text.trim()) : reject(new Error(`clickhouse ${res.statusCode}: ${text.slice(0, 200)}`)));
  });
  req.on('timeout', () => req.destroy(new Error('clickhouse timed out'))).on('error', reject);
  req.end(sql);
});
const count = async sql => Number(await query(sql));
const sleep = ms => new Promise(r => setTimeout(r, ms));
const waitFor = async (what, test, ms = 90000) => {
  for (const until = Date.now() + ms; ;) {
    const v = await test();
    if (v) return v;
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await sleep(3000);
  }
};

const tenant = (await api('GET', '/tenants')).body.items[0].id;
const ours = `ResourceAttributes['service.name'] = '${name}'`;

// A public origin calling the stack's local Gateway: let Chromium's private network checks pass, as lib.launch does for a served Console.
const browser = await chromium.launch({ executablePath: process.env.BROWSER ?? 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true,
  // The context's user agent doesn't reach a keepalive post made at pagehide: that one would carry HeadlessChrome and be dropped as a bot.
  args: ['--disable-features=LocalNetworkAccessChecks,PrivateNetworkAccessSendPreflights,BlockInsecurePrivateNetworkRequests', `--user-agent=${userAgent}`] });
const context = await browser.newContext({ ignoreHTTPSErrors: true, userAgent });   // the Gateway's certificate is from the stack's local CA
// A cookie the Gateway's host would get on a credentialed request: the SDK's posts must never carry it.
await context.addCookies([{ name: 'rum_e2e', value: 'cookie-canary', url: gateway, sameSite: 'None', secure: true }]);

/** Every request to the fake APIs, and every POST to the Gateway, with its headers and when it was made. */
const seen = [];
const posts = [];
context.on('request', async request => {
  if (!request.url().startsWith(gateway) || request.method() !== 'POST') return;
  const post = { url: request.url(), at: Date.now(), page: request.frame()?.page(), headers: {} };
  posts.push(post);
  post.headers = await request.allHeaders().catch(() => request.headers());
});
const postsSince = t => posts.filter(p => p.at >= t);
const cors = { 'Access-Control-Allow-Origin': '*', 'Access-Control-Allow-Headers': 'traceparent, content-type', 'Access-Control-Allow-Methods': 'GET, POST' };
await context.route(/^https:\/\/(api|third)\.rum-e2e\.test\//, route => {
  const request = route.request();
  if (request.method() !== 'OPTIONS') seen.push({ url: request.url(), page: request.frame()?.page(), traceparent: request.headers().traceparent ?? null });
  return route.fulfill({ status: 200, headers: cors, contentType: 'application/json', body: '{}' });
});
await context.route(/^https:\/\/(shop|other)\.rum-e2e\.test\//, route => {
  const path = new URL(route.request().url()).pathname;
  if (path === '/observability-rum.min.js') return route.fulfill({ body: sdkBundle, contentType: 'text/javascript' });
  return route.fulfill({ body: readFileSync(`${pages}${path.startsWith('/account/') ? 'canary' : 'shop'}.html`), contentType: 'text/html' });
});

let appKey;
/** A new page at `url` with the SDK configured for this registration (shop.html and canary.html read window.RUM_E2E). */
const open = async (url, config = {}) => {
  const page = await context.newPage();
  page.on('pageerror', e => { if (!/e2e shop failure|sign-in failed|canaryrel42|hunter2-msg|4111|custom error type|e2e denied/.test(e.message)) problems.push(`pageerror: ${e.message}`); });
  await page.addInitScript(c => { window.RUM_E2E = c; }, { endpoint: gateway, appKey, sampleRate: 1, ...config });
  await page.goto(url);
  return page;
};
/**
 * Leaves the page (it is hidden: pagehide) and gives its last posts time to go out. Edge drops a keepalive post made at pagehide to an origin
 * the page never reached while open, so the page's first post (its batch a second after load) goes out first.
 */
const leave = async page => {
  await waitFor('the page\'s first post to the Gateway', async () => posts.some(p => p.page === page), 10000);
  const at = Date.now();
  await page.goto('about:blank');
  await sleep(2000);
  await page.close();
  return at;
};
const sessionKey = page => page.evaluate(() => sessionStorage.getItem('juice.rum.session'));
const traceparentOn = (page, pattern) => seen.filter(s => s.page === page && pattern.test(s.url)).map(s => s.traceparent);

const tracker = await browser.newPage();   // screenshots of steps that run on pages of their own
const step = steps('rum-sdk', problems)(tracker);

await step('register', async () => {
  const r = await api('POST', `/tenants/${tenant}/rum/registrations`, { serviceNamespace: 'e2e-rum', serviceName: name, environment: 'e2e', profile: 'internal',
    allowedOrigins: ['https://shop.rum-e2e.test'], propagationOrigins: ['https://api.rum-e2e.test'], queryAllowlist: ['page'], sampleRate: 1 });
  expect(r.status === 201, `registration: ${r.status} ${r.text.slice(0, 200)}`);
  appKey = r.body.keys[0].key;
  expect(/^jrk_[0-9a-f]{32}$/.test(appKey), 'the registration answers with an app key');
  // The Gateway reloads its key snapshot every 5 s and refuses a key it doesn't know yet (403, the SDK doesn't retry): as verify.sh, wait for a 202.
  const empty = () => new Promise((resolve, reject) => httpsRequest(`${gateway}/v1/rum/${appKey}/logs`, { method: 'POST', ca, signal: AbortSignal.timeout(10000),
    headers: { Origin: 'https://shop.rum-e2e.test', 'Content-Type': 'text/plain', 'User-Agent': userAgent } }, res => resolve(res.resume().statusCode))
    .on('error', reject).end('{}'));
  let status;
  await waitFor('the Gateway to accept the new key', async () => (status = await empty()) === 202, 30000)
    .catch(e => { throw new Error(`${e.message} (last answer ${status})`); });
});

await step('shop', async () => {
  const page = await open('https://shop.rum-e2e.test/orders/42?token=SECRET123');
  await page.waitForFunction(() => performance.getEntriesByType('paint').length > 0);
  await page.click('#next');
  await page.waitForSelector('body[data-routed="yes"]');
  await waitFor('both requests', async () => seen.filter(s => s.page === page).length >= 2, 10000);
  const [firstParty] = traceparentOn(page, /^https:\/\/api\.rum-e2e\.test\//);
  const [third] = traceparentOn(page, /^https:\/\/third\.rum-e2e\.test\//);
  expect(/^00-[0-9a-f]{32}-[0-9a-f]{16}-01$/.test(firstParty ?? ''), `the first-party API got traceparent: ${firstParty}`);
  expect(third === null, 'the third party got no traceparent (AC-54)');
  // Leaving the page hides it: CLS goes out only then, with keepalive (checked in storage: Playwright doesn't report a post made after navigation).
  await leave(page);
  const traced = posts.filter(p => p.headers.traceparent).length;
  expect(traced === 0, `no post to the Gateway carries traceparent (${traced} of ${posts.length} posts do)`);
  const cookied = posts.filter(p => p.headers.cookie).length;
  expect(cookied === 0, `no post to the Gateway carries a cookie (${cookied} of ${posts.length} posts do)`);
});

await step('consent-pending', async () => {
  const opened = Date.now();
  const page = await open('https://shop.rum-e2e.test/consent/pending', { consent: 'pending' });
  await waitFor('the API call', async () => seen.some(s => s.page === page), 10000);
  await sleep(2500);   // the error (100 ms) and the batch delay (1 s) have passed
  expect(postsSince(opened).length === 0, `nothing is posted while consent is pending (${postsSince(opened).length} posts)`);
  expect(await sessionKey(page) === null, 'no session key is stored while consent is pending');
  expect(traceparentOn(page, /api\.rum-e2e\.test/).every(t => t === null), 'no traceparent while consent is pending');
  const granted = Date.now();
  await page.evaluate(() => window.rum.setConsent('granted'));
  await waitFor('the held items after the grant', async () => postsSince(granted).length > 0, 10000);
  expect(await sessionKey(page) !== null, 'the session key is stored once consent is given');
  await leave(page);
});

await step('deny-after-grant', async () => {
  const page = await open('https://shop.rum-e2e.test/consent/denied');
  await sleep(1500);
  expect(await sessionKey(page) !== null, 'the session key is stored while consent is granted');
  await page.evaluate(() => window.rum.setConsent('denied'));
  const denied = Date.now() + 200;   // a post already under way when the denial came is not counted
  await page.evaluate(() => setTimeout(() => { throw new Error('e2e denied failure'); }));
  await sleep(2500);
  expect(await sessionKey(page) === null, 'the denial removes the session key');
  await leave(page);
  expect(postsSince(denied).length === 0, `nothing is posted after the denial (${postsSince(denied).length} posts)`);
});

await step('unsampled', async () => {
  const page = await open('https://shop.rum-e2e.test/sampled/none', { sampleRate: 0 });
  await waitFor('the API call', async () => seen.some(s => s.page === page && s.url.startsWith('https://api.rum-e2e.test/')), 10000);
  expect(traceparentOn(page, /api\.rum-e2e\.test/).every(t => t === null), 'an unsampled session sends no traceparent');
  await sleep(500);
  await leave(page);
});

await step('canary', async () => {
  const page = await open('https://shop.rum-e2e.test/account/jane.doe@example.com/reset?token=SECRET123');
  await page.fill('#password', 'hunter2-canary');
  await page.click('#sign-in');
  await waitFor('the canary API call', async () => seen.some(s => s.page === page && s.url.includes('/session?')), 10000);
  await sleep(500);
  await leave(page);
});

await step('unregistered', async () => {
  const refused = [];
  const page = await open('https://other.rum-e2e.test/unregistered-origin');
  page.on('response', r => { if (r.url().startsWith(gateway) && r.request().method() === 'POST') refused.push(r.status()); });
  await sleep(1500);
  await leave(page);
  expect(refused.every(s => s === 403), `the Gateway refused the unregistered origin: ${refused.join(', ')}`);
});

const routed = (table, r) => `SELECT count() FROM rum.${table} WHERE ${ours} AND ${table === 'rum_traces' ? 'SpanAttributes' : 'LogAttributes'}['juice.rum.route'] = '${r}'`;
const errorsAt = r => `${routed('rum_logs', r)} AND LogAttributes['juice.rum.error.kind'] = 'error'`;

await step('stored', async () => {
  await waitFor('page views in rum.rum_traces', async () =>
    await count(`SELECT count() FROM rum.rum_traces WHERE ${ours} AND SpanName = 'page_view'`) >= 2);
  const routes = (await query(`SELECT DISTINCT SpanAttributes['juice.rum.route'] FROM rum.rum_traces WHERE ${ours} AND SpanName = 'page_view' ORDER BY 1`)).split('\n');
  expect(routes.includes('/orders/:id') && routes.includes('/orders/:orderId'), `page view routes are templates: ${routes.join(', ')}`);
  await waitFor('the error in rum.rum_logs', async () => await count(errorsAt('/orders/:id')) >= 1);
  await waitFor('web vitals in rum.rum_logs', async () =>
    await count(`SELECT count() FROM rum.rum_logs WHERE ${ours} AND LogAttributes['juice.rum.vital.name'] != ''`) >= 1);
  // CLS is reported only when the page is hidden: stored, it proves the pagehide delivery.
  await waitFor('CLS, sent on pagehide', async () =>
    await count(`${routed('rum_logs', '/orders/:orderId')} AND LogAttributes['juice.rum.vital.name'] = 'CLS'`) >= 1);
  const apiCalls = await query(`SELECT SpanAttributes['url.template'], SpanAttributes['url.query'], SpanAttributes['juice.rum.propagated']
    FROM rum.rum_traces WHERE ${ours} AND SpanAttributes['server.address'] = 'api.rum-e2e.test' AND SpanAttributes['url.template'] = '/orders/:id'`);
  expect(apiCalls.split('\n').includes('/orders/:id\tpage=:id\ttrue'), `the API call is a template with the allowlisted query only: ${apiCalls}`);
  const ownPosts = await count(`SELECT count() FROM rum.rum_traces WHERE ${ours} AND SpanAttributes['server.address'] IN ('localhost', '127.0.0.1')`);
  expect(ownPosts === 0, `no span of the SDK's own posts to the Gateway is stored (${ownPosts})`);
});

await step('consent-stored', async () => {
  await waitFor('the error held until consent was given', async () => await count(errorsAt('/consent/pending')) >= 1);
  const afterDenial = await count(`SELECT count() FROM rum.rum_logs WHERE ${ours} AND LogAttributes['exception.message'] LIKE 'e2e denied%'`);
  expect(afterDenial === 0, `nothing made after the denial is stored (${afterDenial} rows)`);
});

await step('unsampled-stored', async () => {
  await waitFor('the unsampled session\'s error', async () => await count(errorsAt('/sampled/none')) >= 1);
  const views = await count(`${routed('rum_traces', '/sampled/none')} AND SpanName = 'page_view'`);
  expect(views === 0, `an unsampled session stores no page view (${views})`);
});

await step('canary-absent', async () => {
  await waitFor('the canary errors', async () => await count(errorsAt('/account/:email/reset')) >= 5);
  const canaries = ['hunter2-canary', 'SECRET123', 'jane.doe', 'canarybearer0123456789', 'canaryrel42', 'hunter2-msg', '4111 1111 1111 1111',
    '4111111111111111', 'Mozilla', 'cookie-canary'];
  const hit = (attrs, body, c) => `positionCaseInsensitive(concat(toString(ResourceAttributes), toString(${attrs})${body}), '${c}') > 0`;
  for (const [table, attrs, body] of [['rum_traces', 'SpanAttributes', ''], ['rum_logs', 'LogAttributes', ', Body']]) {
    const found = await count(`SELECT count() FROM rum.${table} WHERE ${ours} AND (${canaries.map(c => hit(attrs, body, c)).join(' OR ')})`);
    expect(found === 0, `rum.${table} holds a canary value (${found} rows)`);
  }
  const types = (await query(`SELECT DISTINCT LogAttributes['exception.type'] FROM rum.rum_logs WHERE ${ours}
    AND LogAttributes['juice.rum.route'] = '/account/:email/reset'`)).split('\n');
  expect(types.every(t => /^[A-Za-z0-9_.$]{1,64}$/.test(t)), `error types are type names only: ${types.join(', ')}`);
});

await step('unregistered-absent', async () => {
  const stored = await count(`SELECT count() FROM rum.rum_traces WHERE SpanAttributes['juice.rum.route'] = '/unregistered-origin'`);
  expect(stored === 0, `nothing from the unregistered origin is stored (${stored} rows)`);
});

await browser.close();
finish(problems);
