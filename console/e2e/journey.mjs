// Console requirements §21 acceptance: sign in through Keycloak, then the investigation journey, with no Grafana.
// Needs deploy/local up with the platform profile and demo traffic from e2e/demo-traffic.mjs (a failing payments-2),
// started at least 3 minutes before.
//   BASE=http://localhost:5180 BROWSER="C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe" node e2e/journey.mjs
// Screenshots land in e2e/shots/. Exits 1 on any failed step, browser error or failed API call.
import { localDir, localPath, localUrl, keycloakUrl } from './stack.mjs';
import { chromium } from 'playwright-core';
import { readFileSync, mkdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const env = Object.fromEntries(readFileSync((localDir + '.env'), 'utf8').split('\n')
  .filter(l => l.includes('=') && !l.startsWith('#')).map(l => [l.slice(0, l.indexOf('=')), l.slice(l.indexOf('=') + 1).trim()]));
const base = process.env.BASE ?? 'http://localhost:4200';
const out = fileURLToPath(new URL('./shots/', import.meta.url));
mkdirSync(out, { recursive: true });

const browser = await chromium.launch({ executablePath: process.env.BROWSER ?? 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true });
const page = await browser.newPage({ viewport: { width: 1500, height: 950 } });
const problems = [];
page.on('console', m => { if (m.type() === 'error') problems.push(`console: ${m.text()}`); });
page.on('pageerror', e => problems.push(`pageerror: ${e.message}`));
page.on('response', r => { if (r.url().includes('/api/') && r.status() >= 400) problems.push(`http ${r.status()} ${r.url()}`); });
let n = 0;
const shot = async name => { await page.waitForTimeout(1200); await page.screenshot({ path: `${out}${String(++n).padStart(2, '0')}-${name}.png` }); console.log('shot', name); };
const step = async (name, fn) => { try { await fn(); await shot(name); } catch (e) { problems.push(`${name}: ${e.message.split('\n')[0]}`); await shot(`${name}-FAILED`); } };

await step('signin', async () => {
  await page.goto(`${base}/services?env=production&range=15m`);
  await page.waitForURL(/realms\/juice/, { timeout: 30000 });
  await page.fill('#username', 'erin');
  await page.fill('#password', env.KEYCLOAK_DEMO_PASSWORD);
  await page.click('#kc-login');
  await page.waitForURL(u => u.toString().startsWith(base) && !u.toString().includes('login-completed'), { timeout: 30000 });
  await page.waitForSelector('text=demo-shop/payments', { timeout: 30000 });
});
await step('overview', async () => { await page.goto(`${base}/?env=production&range=15m`); await page.waitForSelector('text=Firing alerts'); });
await step('services', async () => { await page.goto(`${base}/services?env=production&range=15m`); await page.waitForSelector('text=demo-shop/payments'); });
await step('service-payments', async () => { await page.click('text=demo-shop/payments'); await page.waitForSelector('text=Instances'); });
await step('operations', async () => { await page.click('role=tab[name="Operations"]'); await page.waitForSelector('text=POST /charge'); });
await step('error-traces', async () => { await page.click('text=error traces >> nth=0'); await page.waitForSelector('text=Root operation'); });
await step('trace-waterfall', async () => { await page.click('table.jc-table tbody tr td a >> nth=0'); await page.waitForSelector('.jc-waterfall .jc-wf-row'); });
await step('trace-http-status', async () => {
  // #263: the error trace's root answered 502, in the header and as the root row's chip.
  const status = (await page.getByTestId('trace-status').textContent())?.trim();
  if (status !== '502') throw new Error(`the trace header shows HTTP status ${status}, not 502`);
  await page.locator('.jc-wf-row >> nth=0').locator('.jc-badge', { hasText: '502' }).waitFor();
});
await step('trace-cause', async () => {
  // The trace opens on its deepest failure: a failed row with no failed row below it, the rows above it marked, and the badge selects the same one.
  await page.waitForURL(/span=/);
  const selected = page.locator('.jc-wf-row.jc-selected');
  await selected.and(page.locator('.jc-wf-error')).waitFor();
  const check = await page.evaluate(() => {
    const rows = [...document.querySelectorAll('.jc-wf-row')], i = rows.findIndex(r => r.classList.contains('jc-selected')), n = Number(rows[i].getAttribute('aria-level'));
    const below = []; for (let j = i + 1; j < rows.length && Number(rows[j].getAttribute('aria-level')) > n; j++) below.push(rows[j]);
    return { failedBelow: below.filter(r => r.classList.contains('jc-wf-error')).length, pathAbove: rows.slice(0, i).some(r => r.classList.contains('jc-wf-path')) };
  });
  if (check.failedBelow || !check.pathAbove) throw new Error(`the selected failure is not the deepest, or its path is not marked: ${JSON.stringify(check)}`);
  const url = page.url();
  await page.getByRole('button', { name: 'Close' }).click();
  await page.waitForURL(u => !u.toString().includes('span='));
  await page.waitForTimeout(500);
  if (page.url().includes('span=')) throw new Error('the trace selected a span again after Close');
  await page.getByTestId('trace-failed').click();
  await page.waitForURL(u => u.toString() === url);
});
await step('trace-findings', async () => {
  // #267: the Findings panel opens the trace with its summary and the error-origin finding; its span chip selects that span.
  const panel = page.getByTestId('trace-findings');
  await panel.waitFor({ timeout: 15000 });
  const summary = (await panel.getByTestId('findings-summary').textContent()) ?? '';
  if (!summary.includes('502')) throw new Error(`the findings summary doesn't show the 502: ${summary}`);
  const error = panel.locator('[data-kind=error-origin]');
  await error.waitFor();
  await error.getByTestId('finding-span').first().click();
  await page.waitForURL(/span=/);
  await page.locator('.jc-wf-row.jc-selected').waitFor();
});
await step('span-selected', async () => { await page.click('.jc-wf-row.jc-wf-error >> text=POST /charge'); await page.waitForSelector('text=Logs of this span'); await page.waitForSelector('text=pool exhausted', { timeout: 15000 }); });
await step('log-attributes', async () => {
  // The log's template is filled from its attributes (no raw {Reason} left), and the Attributes button lists them, stack trace included.
  if (await page.getByText('{Reason}').count()) throw new Error('an unfilled {Reason} is on the page');
  await page.getByTestId('log-attrs-toggle').first().click();
  await page.getByText('exception.stacktrace').first().waitFor({ timeout: 10000 });
});
await step('trace-logs', async () => {
  // The trace's own logs, inline: the demo traffic logs 'Payment failed for order' under the checkout's root span; a click on the row selects that span.
  await page.click('[data-testid="trace-logs-toggle"]');
  await page.waitForSelector('[data-testid="trace-log-row"]:has-text("Payment failed for order")', { timeout: 20000 });
  await page.click('[data-testid="trace-log-row"]:has-text("Payment failed for order")');
  await page.waitForURL(/span=/);
  await page.waitForSelector('.jc-wf-row.jc-selected');
  await page.click('[data-testid="trace-logs-toggle"]');
  await page.waitForSelector('[data-testid="trace-logs"]', { state: 'detached' });
  await page.click('.jc-wf-row.jc-wf-error >> text=POST /charge');
});
await step('resource-usage', async () => {
  // Beside the trace: CPU, memory, GC and thread pool of each instance that served it, and the toggle survives a reload.
  await page.click('button:has-text("Resource usage")');
  await page.waitForURL(/usage=on/);
  await page.waitForSelector('.jc-trace-usage >> text=payments-2');
  await page.reload();
  for (const title of ['CPU', 'Memory', 'GC pause', 'Thread pool queue']) await page.waitForSelector(`.jc-trace-usage jc-chart figcaption:text-is("${title}")`);
  // A chart's plot stays hidden until its series loads (the frame shows loading or empty over it).
  await page.waitForFunction(() => !document.querySelector('.jc-trace-usage .juice-chart__plot--hidden'), null, { timeout: 20000 });
  await page.click('button:has-text("Resource usage")');
  await page.waitForURL(u => !u.toString().includes('usage=on'));
  await page.click('.jc-wf-row.jc-wf-error >> text=POST /charge');
});
await step('downstream-db', async () => {
  await page.click('.jc-wf-row >> text=INSERT charges'); await page.waitForSelector('text=Uses payments-db/payments');
  await page.click('text=Uses payments-db/payments'); await page.waitForSelector('text=Traces that reach it');
});
await step('metrics-around', async () => {
  await page.goBack(); await page.waitForSelector('.jc-waterfall');
  await page.click('.jc-wf-row.jc-wf-error >> text=POST /charge'); await page.click('text=Metrics around');
  await page.waitForSelector('text=payments.charges', { timeout: 20000 });
});
await step('logs-around', async () => { await page.click('role=tab[name="Logs"]'); await page.waitForSelector('text=pool exhausted'); });
await step('topology', async () => {
  // The graph's edge colours come from every edge's figures for the window.
  const stats = page.waitForResponse(r => /\/telemetry\/dependencies\?/.test(r.url()), { timeout: 20000 });
  await page.goto(`${base}/topology?env=production&range=15m`);
  const items = (await (await stats).json()).items;
  if (!items.some(i => i.errorRate >= 0.05)) throw new Error('no failing edge in the graph figures'); await page.waitForSelector('.jc-graph canvas, .jc-graph svg, .jc-graph div', { timeout: 15000 }); await page.waitForTimeout(1500); });
await step('topology-edge', async () => {
  // From a service's Dependencies tab to the edge's evidence, as an investigator would.
  await page.goto(`${base}/services?env=production&range=15m`); await page.click('text=demo-shop/checkout');
  await page.click('role=tab[name="Dependencies"]'); await page.click('a:text-is("evidence") >> nth=0');
  await page.waitForSelector('text=Representative traces', { timeout: 20000 });
});
await step('global-search', async () => {
  await page.goto(`${base}/services?env=production&range=15m`); await page.waitForSelector('text=demo-shop/payments');
  await page.fill('[data-testid=go-to]', 'checkout'); await page.press('[data-testid=go-to]', 'Enter');
  await page.waitForURL(/\/services\/[0-9a-f-]{36}/); await page.waitForSelector('text=Instances');
});
await step('alerts', async () => { await page.goto(`${base}/alerts?env=production`); await page.waitForSelector('text=service-error-rate'); });
await step('rules', async () => { await page.goto(`${base}/rules`); await page.waitForSelector('text=Service error rate'); });
await step('alert-related', async () => {
  // A change reported just now is on the alert's subject: its page lists it, with reasons, labelled as correlation.
  const token = (await (await fetch(`${keycloakUrl}/realms/juice/protocol/openid-connect/token`, { method: 'POST',
    body: new URLSearchParams({ grant_type: 'password', client_id: 'juice-platform-cli', username: 'erin', password: env.KEYCLOAK_DEMO_PASSWORD }) })).json()).access_token;
  const api = { authorization: `Bearer ${token}`, 'content-type': 'application/json' };
  const tenant = (await (await fetch(`${base}/api/v1/tenants`, { headers: api })).json()).items[0].id;
  const alerts = (await (await fetch(`${base}/api/v1/tenants/${tenant}/alerts?state=firing&environment=production&limit=50`, { headers: api })).json()).items;
  const alert = alerts.find(a => a.subjectType === 'service');
  if (!alert) throw new Error('no firing service alert: is the demo traffic running?');
  const summary = `Journey deployment ${Date.now()}`;
  const reported = await fetch(`${base}/api/v1/tenants/${tenant}/changes`, { method: 'POST', headers: api, body: JSON.stringify({
    kind: 'deployment', summary: `${summary} --password hunter2`, service: alert.subjectKey.replace(/^service:/, '').replace(/@.*$/, ''), environment: 'production',
    occurredAt: new Date(new Date(alert.breachStartedAt).getTime() - 60_000).toISOString() }) });
  if (!reported.ok) throw new Error(`POST /changes: ${reported.status}`);
  await page.goto(`${base}/alerts/${alert.id}?env=production`);
  await page.waitForSelector(`[data-testid=alert-related] >> text=${summary}`, { timeout: 20000 });
  const section = await page.textContent('[data-testid=alert-related]');
  if (section.includes('hunter2')) throw new Error('a secret reached the page');
  if (!(await page.textContent('[data-testid=alert-related-note]')).includes('not a proven cause')) throw new Error('not labelled as correlation');
  await page.click('[data-testid=alert-related] >> text=Open the timeline');
  await page.waitForSelector(`[data-testid=timeline] >> text=${summary}`, { timeout: 20000 });
});
await step('alert-why', async () => {
  // The alert says why it fired and when it resolves; the Rules page says the same rule's condition.
  await page.goto(`${base}/alerts?env=production`);
  await page.click('text=service-error-rate >> nth=0');
  await page.waitForURL(/\/alerts\/[0-9a-f-]{36}/);
  await page.getByTestId('alert-why').filter({ hasText: /requests|no usable data/ }).waitFor({ timeout: 20000 });
  await page.getByTestId('alert-resolves').filter({ hasText: 'resolves' }).waitFor();
  await page.goto(`${base}/rules`);
  await page.getByTestId('rule-condition-service-error-rate').waitFor({ timeout: 20000 });
});

console.log('\nPROBLEMS:\n' + (problems.length ? [...new Set(problems)].join('\n') : 'none'));
await browser.close();
process.exit(problems.length ? 1 : 0);
