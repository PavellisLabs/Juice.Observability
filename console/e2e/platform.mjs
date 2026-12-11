// Phase 11 milestone 6 through the browser: an operator's Admin › Platform page (Overview 2.2) has the panel (workers, ingestion, ClickHouse, disk), and
// no capacity view (the capacity module's panel is its own); a viewer opening /platform gets the role it needs, and asks for nothing it would be refused. Then the health worker's lease
// is held from psql (the API's lease session ended, the advisory lock taken by a session that isn't a worker's, so no takeover ends it):
// the worker turns red, unheld, within its threshold (90 s) and a sample; released, it is green again.
//   node e2e/platform.mjs
// Needs the stack with the platform profile up. Screenshots land in e2e/shots/.
import { spawn } from 'node:child_process';
import { base, launch, signIn, steps, expect, finish, isHubTransportError, maskHubNoise } from './lib.mjs';

/** WorkerLease.KeyOf: FNV-1a over "juice.observability.worker:" + the worker, as a signed 64-bit number. */
function leaseKey(worker) {
  let hash = 14695981039346656037n;
  for (const c of 'juice.observability.worker:' + worker) hash = ((hash ^ BigInt(c.charCodeAt(0))) * 1099511628211n) & 0xFFFFFFFFFFFFFFFFn;
  return BigInt.asIntN(64, hash).toString();
}
const postgres = process.env.POSTGRES_CONTAINER ?? `${process.env.COMPOSE_PROJECT_NAME ?? 'juice-observability'}-postgres-1`;

const problems = [];
const browser = await launch();
const step = steps('platform', problems);

// The bell's hub connection (SignalR, the same for every signed-in person, a viewer's included: the inbox is each person's own) reconnects by design,
// and the client logs a console error while it is down or retrying. On a loaded machine a socket may fail (ERR_NO_BUFFER_SPACE, a refused upgrade): that is
// the hub's transport, retried by the client, not what this journey checks, so it is noted, not failed. What stays a failure: any other console error, and a
// hub that refused the person (401/403, kept by lib.mjs) or never held an open socket by the end (checked below).
const hubNoise = [];
const onError = e => (isHubTransportError(e) ? hubNoise.push(maskHubNoise(e)) : problems.push(e));
// (signIn itself sets the hub's failed WebSocket apart into page.hubNoise; allNoise() counts both.)
const pages = [];
const allNoise = () => [...hubNoise, ...pages.flatMap(p => p.hubNoise)];

// The tolerance is the hub's alone: the same words about another URL must still fail.
expect(!isHubTransportError('erin console: Failed to load resource: net::ERR_NO_BUFFER_SPACE [at http://localhost/api/v1/alerts]'), 'an /api/ load error is not hub noise');
expect(!isHubTransportError('erin console: Connection disconnected. [at http://localhost/api/v1/alerts]'), 'a /api/ "Connection disconnected" is not hub noise');
expect(isHubTransportError('erin console: Failed to load resource: net::ERR_NO_BUFFER_SPACE [at http://localhost/notifications/hubs/inbox?x=1]'), 'a hub load error is hub noise');
expect(isHubTransportError("erin console: WebSocket connection to 'ws://localhost:54448/notifications/hubs/inbox?tenant=1&id=abc&access_token=x' failed: Error in connection establishment: net::ERR_NO_BUFFER_SPACE [at http://localhost:54448/chunk-zMZmX-OM.js]"), "the browser's failed hub WebSocket line is hub noise");
expect(isHubTransportError("erin console: [2026-12-03T14:09:32.534Z] Error: Failed to start the transport 'WebSockets': Error: WebSocket failed to connect. [at http://localhost:54448/chunk-zMZmX-OM.js]"), "SignalR's failed-transport line is hub noise");
expect(!isHubTransportError("erin console: WebSocket connection to 'ws://localhost:54448/other/socket' failed: Error in connection establishment: net::ERR_NO_BUFFER_SPACE [at http://localhost:54448/main.js]"), 'a failed non-hub WebSocket is not hub noise');
expect(!isHubTransportError("erin console: WebSocket connection to 'ws://localhost:54448/notifications/hubs/inbox?id=a' failed: Error during WebSocket handshake: Unexpected response code: 401 [at http://localhost:54448/main.js]"), 'a rejected handshake (401) is not hub noise');
expect(!isHubTransportError("erin console: WebSocket connection to 'ws://localhost:54448/notifications/hubs/inbox?id=a' failed: Error in connection establishment: net::ERR_CONNECTION_REFUSED [at http://localhost:54448/main.js]"), 'a refused connection is not hub noise');
expect(!isHubTransportError("erin console: [2026-12-03T14:09:32.534Z] Error: Failed to start the transport 'ServerSentEvents': Error: x [at http://localhost:54448/main.js]"), 'a failed SSE transport is not hub noise');
expect(!isHubTransportError("erin console: WebSocket connection to 'ws://localhost:54448/notifications/hubs-other/x' failed: Error in connection establishment: net::ERR_NO_BUFFER_SPACE [at http://localhost:54448/main.js]"), 'another path is not hub noise');
expect(isHubTransportError('victor console: [2026-11-30T17:23:35.051Z] Error: Failed to start the connection: Error: x [at http://localhost/main.js]'), "SignalR's own line is hub noise");

const operator = await signIn(browser, 'erin', problems, onError);
pages.push(operator);
const op = step(operator, 'operator');
await op('panel', async () => {
  await operator.goto(`${base}/platform`);
  await operator.waitForSelector('h1:has-text("Platform")', { timeout: 30000 });
  expect(await operator.title() === 'Platform · Pavellis Observability', `the tab reads "${await operator.title()}"`);
  await operator.waitForSelector('#jc-platform-title', { timeout: 30000 });
  // The first sample may still be on its way: the panel fills within one (15 s) plus the API's cache.
  await operator.waitForSelector('.jc-platform h3:has-text("Disk")', { timeout: 45000 });
  const text = await operator.locator('.jc-platform').innerText();
  for (const part of ['workers', 'ingestion', 'clickhouse', 'disk', 'discovery']) expect(text.toLowerCase().includes(part), `the panel shows ${part}`);
  // Scrolled from the keyboard too (#429, axe scrollable-region-focusable): a short window makes the page scroll, and the content is then a tab
  // stop unless something in it already is.
  const size = operator.viewportSize();
  await operator.setViewportSize({ width: 1280, height: 480 });
  await operator.waitForFunction(() => { const c = document.querySelector('#main-content'); return c.scrollHeight > c.clientHeight && c.tabIndex === 0 || !!c.querySelector('a[href], button:not([disabled]), input, select, textarea, summary, [tabindex="0"]'); }, null, { timeout: 5000 }).catch(() => {});
  const reach = await operator.evaluate(() => { const c = document.querySelector('#main-content'); return { scrolls: c.scrollHeight > c.clientHeight, tab: c.tabIndex, inside: !!c.querySelector('a[href], button:not([disabled]), input, select, textarea, summary, [tabindex="0"]') }; });
  expect(!reach.scrolls || reach.tab === 0 || reach.inside, `the Platform page scrolls with no keyboard stop: ${JSON.stringify(reach)}`);
  await operator.setViewportSize(size);
});

const viewer = await signIn(browser, 'victor', problems, onError);
pages.push(viewer);
const view = step(viewer, 'viewer');
await view('no panel', async () => {
  const asked = [];
  viewer.on('request', r => { if (new URL(r.url()).pathname.startsWith('/api/v1/platform/')) asked.push(r.url()); });
  await viewer.goto(`${base}/platform`);
  await viewer.waitForSelector('[data-testid="needs-role"]', { timeout: 30000 });
  await viewer.waitForTimeout(2000);
  expect(await viewer.locator('#jc-platform-title').count() === 0, 'a viewer has no Platform panel');
  expect(asked.length === 0, `a viewer asked ${asked.join(', ')}`);
});

// The viewer has an inbox like everyone (its roles are the inbox's), so its hub connection is meant to be there: never refused, and held open (a dropped
// socket is reopened by the client; the wait covers its slow retries).
await view('hub held', async () => {  const until = Date.now() + 90000;
  while (viewer.hub.open === 0 && Date.now() < until && viewer.hub.refused.length === 0) await viewer.waitForTimeout(1000);
  expect(viewer.hub.refused.length === 0, `the hub refused the viewer: ${viewer.hub.refused.join(', ')}`);
  expect(viewer.hub.open > 0, `the viewer's hub has no open socket (${viewer.hub.opened} opened, ${allNoise().length} transport errors, last: ${allNoise().at(-1) ?? 'none'})`);
});

// (A worker's row is found by its title, the raw name: the visible name is plain words, "Health evaluation".)
// The health worker held from psql: red (unheld), then green once let go.
const worker = 'health';
/** Waits until the worker's row in the panel has a badge of this class. */
const rowIs = cls => operator.waitForFunction(([w, c]) => [...document.querySelectorAll('.jc-platform .jc-list-row')].some(r =>
  r.title === w && r.querySelector('.jc-badge')?.classList.contains(c)), [worker, cls], { timeout: 150000, polling: 2000 });
let psql;
await op('lease held from psql', async () => {
  psql = spawn('docker', ['exec', '-i', postgres, 'psql', '-U', 'juice', '-d', 'juice_observability', '-v', 'ON_ERROR_STOP=1'], { stdio: ['pipe', 'inherit', 'inherit'] });
  psql.stdin.write("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name LIKE 'juice-worker:" + worker + ":%';\n");
  psql.stdin.write('SELECT pg_advisory_lock(' + leaseKey(worker) + ');\n');
  await rowIs('jc-health-unhealthy');
  const state = await operator.evaluate(w => [...document.querySelectorAll('.jc-platform .jc-list-row')]
    .find(r => r.title === w)?.querySelector('.jc-badge')?.textContent?.trim(), worker);
  expect(state === 'unheld', `the worker reads unheld (read ${state})`);
});
await op('lease released', async () => {
  psql.stdin.end();
  await new Promise(resolve => psql.exitCode === null ? psql.on('exit', resolve) : resolve());
  await rowIs('jc-health-healthy');
});
if (psql && psql.exitCode === null) psql.kill();

// Whole journey, every signed-in user: the hub never refused anyone.
for (const [who, page] of [['erin', operator], ['victor', viewer]]) {
  if (page.hub.refused.length) problems.push(`the hub refused ${who}: ${page.hub.refused.join(', ')}`);
}

await browser.close();
if (allNoise().length) console.log(`hub transport errors tolerated (the client reconnects): ${allNoise().length}\n  ${allNoise().map(e => e.replace(/access_token=[^&' ]*/g, 'access_token=…').slice(0, 220)).join('\n  ')}`);
finish(problems);
