// Operations kinds (owner, 10 Dec; spec operations-kinds §5 C), through the browser on a stack of its own. A service of its own sends a request, a
// RabbitMQ.Client delivery with its Juice processing and handler, a 244-character SQL root and a measurement poll:
//   1. its Operations tab groups them as Requests, Messages and Background; Background starts collapsed, its filter finds the SQL, and selecting it
//      draws its chart;
//   2. the message's error traces open a trace; its process span's card shows the handler, outcome and attempt, and the correlation link opens the
//      traces search for that correlation id.
// Every page passes the layout check (`@juice-js/layout/testing`), with no browser error or failed API call.
//   node e2e/operations-messages.mjs   (JUICE_STACK_DEPLOY of the stack, as run-all.sh sets it)
import { randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { request } from 'node:https';
import { createRequire } from 'node:module';

const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
if (!process.env.JUICE_STACK_DEPLOY) skip('JUICE_STACK_DEPLOY is not set: this journey sends its own telemetry, so it needs a stack of its own');
const { launch, signIn, tokenFor, steps, expect, finish, base } = await import('./lib.mjs');
const { collectorPort, localDir } = await import('./stack.mjs');
const layoutCheck = readFileSync(createRequire(import.meta.url).resolve('@juice-js/layout/testing/layout-check.mjs'), 'utf8').replace(/^export /gm, '');

const run = randomBytes(3).toString('hex');
const NAME = `opsmsg-${run}`;
const MESSAGE = `m-${run}`, CORRELATION = `corr-${run}`;
const SQL = `SELECT o.Id, o.Status FROM Outbox o WHERE o.Status = @status AND o.Attempts < @max ORDER BY o.CreatedAt ${'/* padding to the demo length */ '.repeat(6)}`.slice(0, 244);
const hex = n => randomBytes(n).toString('hex');
const str = (key, value) => ({ key, value: { stringValue: value } });
const resource = { attributes: [str('service.name', NAME), str('service.namespace', 'e2e'), str('deployment.environment.name', 'production'), str('service.instance.id', `${NAME}-1`)] };
const ids = { process: hex(8) };
const send = (path, body) => new Promise((resolve, reject) => {
  const req = request(`https://localhost:${collectorPort}${path}`, { method: 'POST', ca: readFileSync(`${localDir}secrets/tls/ca.crt`),
    headers: { authorization: `Bearer ${readFileSync(`${localDir}secrets/otlp-tokens`, 'utf8').split(/\s/)[0]}`, 'content-type': 'application/json' } },
    res => { res.resume(); res.on('end', () => (res.statusCode === 200 ? resolve() : reject(new Error(`${path}: HTTP ${res.statusCode}`)))); });
  req.on('error', reject);
  req.end(JSON.stringify(body));
});
/** One of each kind, now; sent again until discovery knows the service (the first pass may come before it). */
let messageTrace;
async function report() {
  const end = BigInt(Date.now()) * 1000000n, t = ms => `${end - BigInt(ms) * 1000000n}`;
  const span = (name, kind, from, to, extra = {}) => ({ traceId: extra.traceId ?? hex(16), spanId: extra.spanId ?? hex(8), name, kind, startTimeUnixNano: t(from), endTimeUnixNano: t(to), status: { code: 1 }, ...extra });
  messageTrace = hex(16);
  const deliver = hex(8), handle = hex(8);
  ids.process = hex(8);
  const message = [str('messaging.message.id', MESSAGE)];
  await send('/v1/traces', { resourceSpans: [{ resource, scopeSpans: [
    { scope: { name: 'Microsoft.AspNetCore' }, spans: [span('GET /orders', 2, 900, 880)] },
    { scope: { name: 'RabbitMQ.Client.Subscriber' }, spans: [span('deliver orders', 5, 800, 700, { traceId: messageTrace, spanId: deliver, attributes: message })] },
    { scope: { name: 'Juice' }, spans: [
      span('process orders', 5, 795, 705, { traceId: messageTrace, spanId: ids.process, parentSpanId: deliver, status: { code: 2, message: 'handler failed' }, attributes: [...message,
        str('messaging.destination.name', 'orders'), str('juice.message_type', 'OrderPlaced'), str('juice.correlation_id', CORRELATION),
        str('juice.dispatch.result', 'Failed'), { key: 'juice.delivery.attempt', value: { intValue: '2' } }, { key: 'juice.delivery.redelivered', value: { boolValue: true } }] }),
      span('handle OrderPlacedHandler', 1, 790, 710, { traceId: messageTrace, spanId: handle, parentSpanId: ids.process, status: { code: 2 }, attributes: [str('juice.handler', 'OrderPlacedHandler')] }),
    ] },
    { scope: { name: 'Microsoft.Data.SqlClient' }, spans: [span(SQL, 3, 600, 590)] },
    { scope: { name: 'Juice.Measurement' }, spans: [span('Poll', 1, 500, 499)] },
  ] }] });
}

const token = await tokenFor('alice');
const tenant = (await (await fetch(`${base}/api/v1/tenants`, { headers: { Authorization: `Bearer ${token}` } })).json()).items[0].id;
const get = async path => (await fetch(`${base}/api/v1/tenants/${tenant}${path}`, { headers: { Authorization: `Bearer ${token}` } })).json();
let service;
for (const until = Date.now() + 4 * 60000; !service; await new Promise(r => setTimeout(r, 15000))) {
  await report();
  service = ((await get('/resources?type=service&limit=200')).items ?? []).find(r => r.key === `e2e/${NAME}`);
  if (!service && Date.now() > until) { console.log(`e2e/${NAME} was never discovered`); process.exit(1); }
}
// The last report's spans are the ones the steps open: wait until its trace is stored.
for (const until = Date.now() + 120000; (await get(`/telemetry/traces/${messageTrace}`)).spans?.length !== 3;) {
  if (Date.now() > until) { console.log('the message trace never arrived'); process.exit(1); }
  await new Promise(r => setTimeout(r, 3000));
}

const problems = [];
const browser = await launch();
const page = await signIn(browser, 'alice', problems);
const layout = async where => {
  const found = await page.evaluate(`${layoutCheck}\nlayoutViolations(document)`);
  expect(!found.length, `${where}: layout ${JSON.stringify(found).slice(0, 300)}`);
};
const step = steps('operations-messages', problems)(page);

await step('operations-in-groups', async () => {
  await page.goto(`${base}/services/${service.id}?tab=operations&env=production&range=1h`);
  const group = key => page.locator(`[data-testid="operations-${key}"]`);
  await group('request').locator('[data-testid=operation-traces]', { hasText: 'GET /orders' }).waitFor({ timeout: 30000 });
  await group('message').locator('[data-testid=operation-traces]', { hasText: 'process orders' }).waitFor({ timeout: 10000 });
  expect(await group('message').locator('[data-testid=operation-traces]', { hasText: 'deliver orders' }).count() === 0, 'the RabbitMQ delivery is listed beside its processing');
  expect(!(await group('background').evaluate(d => d.open)), 'Background starts open');
  await group('background').locator('summary').click();
  await page.locator('[data-testid=background-filter]').fill('SELECT');
  // The filter applies on input: the poll's row goes, the SQL's stays.
  await group('background').locator('[data-testid=operation-row]', { hasText: 'Poll' }).waitFor({ state: 'detached', timeout: 5000 });
  const sql = group('background').locator('[data-testid=operation-row]');
  expect(await sql.count() === 1, `the filter leaves ${await sql.count()} background rows`);
  await sql.locator('td').nth(2).click();
  await page.waitForURL(u => new URL(u).searchParams.get('op') === SQL, { timeout: 10000 });
  await page.locator('jc-service-stats svg').first().waitFor({ timeout: 20000 });
  await layout('Operations tab');
  const filter = await page.locator('[data-testid=background-filter]').evaluate(e => e.getBoundingClientRect().width);
  expect(filter <= 320, `the Background name filter is ${filter}px wide (at most 320, #408)`);
  // At 1200 px and below the tables scroll in their named juice-table-scroll, not in a box of their own inside it (#415).
  const size = page.viewportSize();
  // The shell reflows to the new width a moment after the resize: check once the page fits again.
  for (const width of [1024, 390]) {
    await page.setViewportSize({ width, height: 844 });
    await page.waitForFunction(() => [document.scrollingElement, document.querySelector('#main-content')].every(e => !e || e.scrollWidth <= e.clientWidth), null, { timeout: 5000 }).catch(() => {});
    await layout(`Operations tab at ${width} px`);
  }
  await page.setViewportSize(size);
});

await step('message-card', async () => {
  const errors = page.locator('[data-testid="operations-message"] [data-testid=operation-row]', { hasText: 'process orders' }).getByRole('link', { name: 'error traces' });
  await errors.click();
  await page.waitForURL(u => new URL(u).searchParams.get('entry') === '1', { timeout: 10000 });
  await page.getByText('operation: process orders (entry)').waitFor({ timeout: 10000 });
  await page.locator(`jc-trace-table a[href*="${messageTrace}"]`).first().click();
  await page.locator(`.jc-wf-row[data-span-id="${ids.process}"]`).click();
  const card = page.locator('[data-testid=message-card]');
  await card.waitFor({ timeout: 10000 });
  const text = (await card.textContent()).replace(/\s+/g, ' ');
  for (const want of ['OrderPlacedHandler', 'Failed', '2 · redelivered', 'RabbitMQ.Client.Subscriber · deliver orders']) expect(text.includes(want), `the card lacks "${want}": ${text.slice(0, 300)}`);
  expect(await page.locator('.jc-wf-row').count() === 2, 'the RabbitMQ delivery has its own waterfall row');
  await layout('trace with the message card');
  // The folded delivery opens with the focus on its heading and its process row marked; "Processed by" leads back.
  await card.locator('[data-testid=message-transport]').click();
  await page.waitForFunction(() => document.activeElement?.getAttribute('data-testid') === 'span-detail-title', null, { timeout: 10000 });
  expect(await page.locator(`.jc-wf-row.jc-selected[data-span-id="${ids.process}"]`).count() === 1, 'the process row isn\'t marked while its delivery is open');
  await page.locator('[data-testid=message-processed-by]').click();
  await page.waitForURL(u => new URL(u).searchParams.get('span') === ids.process, { timeout: 10000 });
  await card.locator('[data-testid=message-correlation]').click();
  await page.waitForURL(u => new URL(u).pathname.endsWith('/traces'), { timeout: 10000 });
  await page.getByText(`juice.correlation_id=${CORRELATION}`).first().waitFor({ timeout: 10000 });
  await layout('traces by correlation id');
});

await browser.close();
finish(problems);
