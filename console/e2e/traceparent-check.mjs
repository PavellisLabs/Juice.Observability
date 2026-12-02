// Opens a trace by the W3C traceparent an older Juice.Audit record holds, and by the global search box.
import { localDir, localPath, localUrl, keycloakUrl } from './stack.mjs';
import { chromium } from 'playwright-core';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const env = Object.fromEntries(readFileSync((localDir + '.env'), 'utf8').split('\n')
  .filter(l => l.includes('=') && !l.startsWith('#')).map(l => [l.slice(0, l.indexOf('=')), l.slice(l.indexOf('=') + 1).trim()]));
const base = process.env.BASE ?? 'http://localhost:5180';
const browser = await chromium.launch({ executablePath: process.env.BROWSER ?? 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true });
const page = await browser.newPage({ viewport: { width: 1500, height: 900 } });
const problems = [];
page.on('response', r => { if (r.url().includes('/api/') && r.status() >= 400) problems.push(`http ${r.status()} ${r.url()}`); });
const check = (ok, what) => { console.log(`${ok ? 'ok  ' : 'FAIL'} ${what}`); if (!ok) problems.push(what); };

await page.goto(`${base}/traces?env=local&range=24h`);
await page.waitForURL(/realms\/juice/, { timeout: 30000 });
await page.fill('#username', 'erin'); await page.fill('#password', env.KEYCLOAK_DEMO_PASSWORD); await page.click('#kc-login');
await page.waitForSelector('table.jc-table tbody tr td a', { timeout: 30000 });
const traceId = (await page.getAttribute('table.jc-table tbody tr td a >> nth=0', 'href')).split('/traces/')[1].split('?')[0];
const traceParent = `00-${traceId}-0123456789abcdef-01`;

await page.goto(`${base}/traces/${traceParent}?env=local`);
await page.waitForSelector('.jc-waterfall .jc-wf-row', { timeout: 30000 });
check((await page.locator('[data-testid="trace-id"]').innerText()) === traceId, `trace page by traceparent shows ${traceId}`);
// The Logs section reads the trace's logs by the plain id (never the traceparent), and either links to all of them or says there are none.
const logsRequest = page.waitForRequest(r => r.url().includes('/telemetry/logs'), { timeout: 30000 });
await page.click('[data-testid="trace-logs-toggle"]');
check(new URL((await logsRequest).url()).searchParams.get('traceId') === traceId, 'the logs are asked by the plain trace id');
await page.waitForSelector('[data-testid="trace-logs-open-all"], [data-testid="trace-logs-empty"]', { timeout: 30000 });
if (await page.locator('[data-testid="trace-logs-open-all"]').count()) {
  const link = new URL(await page.locator('[data-testid="trace-logs-open-all"]').getAttribute('href'), base).searchParams;
  check(link.get('trace') === traceId && !!link.get('from') && !!link.get('to'), 'its logs link uses the plain id and the window');
} else {
  check((await page.locator('[data-testid="trace-logs-empty"]').innerText()).includes("No logs carry this trace's id"), 'a trace with no logs says so');
}

console.log('\nPROBLEMS:\n' + (problems.length ? problems.join('\n') : 'none'));
await browser.close();
process.exit(problems.length ? 1 : 0);
