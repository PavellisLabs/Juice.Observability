// RUM-4 through the browser, on a stack with the rum profile (RUM=1 deploy/local/e2e/run-all.sh): fixture rows in rum.* (the rollup and the raw tables),
// then the overview lists the app with rated vitals, a page opens its API requests (trace column waiting for RUM-5), the errors tab opens a group's
// stack, the API tab a host's URL templates, Core Web Vitals draws its charts; the context's environment stays on every link. No console error.
//   node e2e/rum-views.mjs
import { execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { env, expect, finish, launch, signIn, steps, base } from './lib.mjs';

const tenantKey = env.JUICE_PLATFORM_TENANT_ID;
const service = `web-${randomBytes(4).toString('hex')}`;
const container = process.env.CLICKHOUSE_CONTAINER ?? `${process.env.COMPOSE_PROJECT_NAME ?? env.COMPOSE_PROJECT_NAME}-clickhouse-1`;
const clickhouse = sql => execFileSync('docker', ['exec', '-i', container, 'sh', '-c', 'clickhouse client --user "$CLICKHOUSE_USER" --password "$CLICKHOUSE_PASSWORD" -n'],
  { input: sql }).toString().trim();

const rollup = (metric, target, count, errors, [good, ni, poor], values) => `INSERT INTO rum.rum_rollup_1m SELECT toStartOfMinute(now() - 600), '${tenantKey}', '${service}',
  'shop', '${service}', 'prod', '/cart/:id', 0, '${metric}', '${target}', 'Chrome', 'desktop', '4g', ${count}, ${errors}, ${good}, ${ni}, ${poor},
  quantileTDigestState(toFloat64(arrayJoin([${values}])));`;
const resource = `map('juice.platform_tenant_id', '${tenantKey}', 'service.namespace', 'shop', 'service.name', '${service}', 'deployment.environment.name', 'prod', 'browser.family', 'Chrome', 'device.type', 'desktop')`;
const span = `map('server.address', 'api.shop', 'http.request.method', 'GET', 'url.template', '/api/cart/{id}', 'juice.rum.route', '/cart/:id', 'http.response.status_code', '200')`;
clickhouse([
  rollup('page_view', '', 4, 0, [0, 0, 0], '0'), rollup('lcp', '', 3, 0, [0, 0, 3], '4500, 5000, 6000'), rollup('inp', '', 1, 0, [1, 0, 0], '120'),
  rollup('cls', '', 1, 0, [1, 0, 0], '0.05'), rollup('js_error', '', 1, 1, [0, 0, 0], '0'), rollup('api_duration', 'api.shop', 1, 0, [0, 0, 0], '150'),
  `INSERT INTO rum.rum_logs (Timestamp, ServiceName, Body, ResourceAttributes, LogAttributes) VALUES (now() - 300, '${service}', '', ${resource},
     map('juice.rum.error.kind', 'error', 'exception.type', 'TypeError', 'exception.message', 'cart is undefined', 'exception.stacktrace', 'at cart.js:12:3', 'juice.rum.route', '/cart/:id'));`,
  `INSERT INTO rum.rum_traces (Timestamp, TraceId, SpanId, ServiceName, SpanName, SpanKind, Duration, StatusCode, ResourceAttributes, SpanAttributes)
     VALUES (now() - 300, 'f1', 'f2', '${service}', 'GET', 'Client', 150000000, 'Unset', ${resource}, ${span});`,
].join('\n'));

const problems = [];
const browser = await launch();
const page = await signIn(browser, 'erin', problems);
const step = steps('rum-views', problems)(page);
const app = `shop/${service}`;
const testid = id => page.locator(`[data-testid="${id}"]`);

await step('overview', async () => {
  await page.goto(`${base}/browser?env=prod&range=1h`);
  const row = testid('browser-app').filter({ hasText: app });
  await row.waitFor({ timeout: 20000 });
  expect((await row.locator('[data-testid="vital-rating"]').first().textContent()).trim() === 'Poor', 'LCP p75 over 4 s is not rated Poor');
  await row.getByRole('link', { name: app }).click();
  await page.waitForURL(u => u.pathname.endsWith(`/browser/${encodeURIComponent(app)}`) && u.searchParams.get('env') === 'prod', { timeout: 10000 });
  expect(await page.title() === 'Browser application · Pavellis Observability', `title is "${await page.title()}"`);
});

await step('page-to-api', async () => {
  await testid('browser-page').filter({ hasText: '/cart/:id' }).getByRole('link').click();
  await testid('browser-route').waitFor({ timeout: 10000 });
  const request = testid('browser-request').first();
  await request.waitFor({ timeout: 15000 });
  expect((await request.textContent()).includes('GET /api/cart/{id}'), 'the page\'s API request is not listed');
  expect(new URL(page.url()).searchParams.get('env') === 'prod', 'the environment was dropped on the drill');
});

await step('errors', async () => {
  await page.getByRole('tab', { name: 'JavaScript errors' }).click();
  await testid('browser-error-group').filter({ hasText: 'cart is undefined' }).getByRole('link').click();
  await testid('browser-error-stack').waitFor({ timeout: 15000 });
  expect((await testid('browser-error-stack').textContent()).includes('at cart.js:12:3'), 'the stack trace is not shown');
});

await step('api-hosts', async () => {
  await page.getByRole('tab', { name: 'Browser API' }).click();
  await testid('browser-api-host').filter({ hasText: 'api.shop' }).getByRole('link').click();
  await testid('browser-host').waitFor({ timeout: 10000 });
  await testid('browser-request').first().waitFor({ timeout: 15000 });
});

await step('vitals', async () => {
  await page.getByRole('tab', { name: 'Core Web Vitals' }).click();
  await testid('browser-vitals-split').locator('tbody tr').first().waitFor({ timeout: 15000 });
  expect(await testid('browser-vitals-breakdown').getByText('Chrome').count() > 0, 'the browser breakdown is missing');
});

await browser.close();
finish(problems);
