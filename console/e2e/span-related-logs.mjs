// A span's related logs (owner, 10 Dec), through the browser on a stack of its own: a trace whose log carries the parent's span id (an app that doesn't
// export its client spans writes it there). Selecting the child span shows the log under "Related logs", labelled as the parent's; the label selects it.
//   node e2e/span-related-logs.mjs   (JUICE_STACK_DEPLOY of the stack, as run-all.sh sets it)
import { randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { request } from 'node:https';

const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
if (!process.env.JUICE_STACK_DEPLOY) skip('JUICE_STACK_DEPLOY is not set: this journey sends its own telemetry, so it needs a stack of its own');
const { launch, signIn, tokenFor, steps, expect, finish, base } = await import('./lib.mjs');
const { collectorPort, localDir } = await import('./stack.mjs');

const run = randomBytes(3).toString('hex');
const SERVICE = `e2e-related-${run}`;
const traceId = randomBytes(16).toString('hex'), parent = randomBytes(8).toString('hex'), child = randomBytes(8).toString('hex');
const end = BigInt(Date.now()) * 1000000n;
const resource = { attributes: [{ key: 'service.name', value: { stringValue: SERVICE } }, { key: 'deployment.environment.name', value: { stringValue: 'production' } }] };
const send = (path, body) => new Promise((resolve, reject) => {
  const req = request(`https://localhost:${collectorPort}${path}`, { method: 'POST', ca: readFileSync(`${localDir}secrets/tls/ca.crt`),
    headers: { authorization: `Bearer ${readFileSync(`${localDir}secrets/otlp-tokens`, 'utf8').split(/\s/)[0]}`, 'content-type': 'application/json' } },
    res => { res.resume(); res.on('end', () => (res.statusCode === 200 ? resolve() : reject(new Error(`${path}: HTTP ${res.statusCode}`)))); });
  req.on('error', reject);
  req.end(JSON.stringify(body));
});
await send('/v1/traces', { resourceSpans: [{ resource, scopeSpans: [{ spans: [
  { traceId, spanId: parent, name: 'Menu.Grpc', kind: 1, startTimeUnixNano: `${end - 600000000n}`, endTimeUnixNano: `${end}`, status: { code: 1 } },
  { traceId, spanId: child, parentSpanId: parent, name: 'POST', kind: 3, startTimeUnixNano: `${end - 100000000n}`, endTimeUnixNano: `${end - 75000000n}`,
    status: { code: 2 }, attributes: [{ key: 'http.request.method', value: { stringValue: 'POST' } }] }] }] }] });
await send('/v1/logs', { resourceLogs: [{ resource, scopeLogs: [{ logRecords: [{ timeUnixNano: `${end - 80000000n}`, severityNumber: 13, severityText: 'Warning',
  body: { stringValue: `Token refresh failed ${run}` }, traceId, spanId: parent }] }] }] });

const token = await tokenFor('alice');
const tenant = (await (await fetch(`${base}/api/v1/tenants`, { headers: { Authorization: `Bearer ${token}` } })).json()).items[0].id;
for (const until = Date.now() + 120000; ;) {
  const r = await fetch(`${base}/api/v1/tenants/${tenant}/telemetry/traces/${traceId}`, { headers: { Authorization: `Bearer ${token}` } });
  if (r.ok && (await r.json()).spans?.length === 2) break;
  if (Date.now() > until) { console.log('the trace never arrived'); process.exit(1); }
  await new Promise(res => setTimeout(res, 3000));
}

const problems = [];
const browser = await launch();
const page = await signIn(browser, 'alice', problems);
await steps('span-related-logs', problems)(page)('parent-log-shows-on-the-child', async () => {
  // The log reaches its table a moment after the spans: the page is opened again until it is there.
  const related = page.locator('[data-testid=span-related-log]', { hasText: `Token refresh failed ${run}` });
  for (const until = Date.now() + 60000; ;) {
    await page.goto(`${base}/traces/${traceId}?span=${child}`);
    await page.locator('.jc-span-detail').waitFor({ timeout: 15000 });
    if (await related.waitFor({ timeout: 5000 }).then(() => true, () => false)) break;
    if (Date.now() > until) throw new Error('the parent\'s log never showed under Related logs');
  }
  const label = (await related.locator('[data-testid=related-log-span]').textContent()).trim();
  expect(label === 'parent · Menu.Grpc', `the log is labelled "${label}"`);
  await related.locator('[data-testid=related-log-span]').click();
  await page.waitForURL(u => new URL(u).searchParams.get('span') === parent, { timeout: 10000 });
});
await browser.close();
finish(problems);
