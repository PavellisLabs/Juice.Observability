// Checks paging and the trace page's scrolling against the running stack (needs telemetry in "local" over the last 24 h).
import { localDir, localPath, localUrl, keycloakUrl, collectorPort } from './stack.mjs';
import { request } from 'node:https';
import { randomBytes } from 'node:crypto';
import { chromium } from 'playwright-core';
// The scrolling content region: this journey has no lib.mjs import (it reads the .env itself), so the name is kept here; see `shell.content` in lib.mjs.
const CONTENT = '#main-content';
import { readFileSync, mkdirSync } from 'node:fs';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

const env = Object.fromEntries(readFileSync((localDir + '.env'), 'utf8').split('\n')
  .filter(l => l.includes('=') && !l.startsWith('#')).map(l => [l.slice(0, l.indexOf('=')), l.slice(l.indexOf('=') + 1).trim()]));
const layoutCheck = readFileSync(createRequire(import.meta.url).resolve('@juice-js/layout/testing/layout-check.mjs'), 'utf8').replace(/^export /gm, '');
const base = process.env.BASE ?? 'http://localhost:5180';
const out = fileURLToPath(new URL('./shots/paging/', import.meta.url));
mkdirSync(out, { recursive: true });
const browser = await chromium.launch({ executablePath: process.env.BROWSER ?? 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true });
const page = await browser.newPage({ viewport: { width: 1500, height: 900 } });
const problems = [];
page.on('console', m => { if (m.type() === 'error') problems.push(`console: ${m.text()}`); });
page.on('pageerror', e => problems.push(`pageerror: ${e.message}`));
page.on('response', r => { if (r.url().includes('/api/') && r.status() >= 400) problems.push(`http ${r.status()} ${r.url()}`); });
const check = (ok, what) => { console.log(`${ok ? 'ok  ' : 'FAIL'} ${what}`); if (!ok) problems.push(what); };
const more = async (label) => {
  const before = await page.locator('table.jc-table tbody tr').count();
  await page.click(`button:has-text("${label}")`);
  await page.waitForFunction(n => document.querySelectorAll('table.jc-table tbody tr').length > n, before, { timeout: 20000 });
  return [before, await page.locator('table.jc-table tbody tr').count()];
};

await page.goto(`${base}/traces?env=local&range=24h`);
await page.waitForURL(/realms\/juice/, { timeout: 30000 });
await page.fill('#username', 'erin'); await page.fill('#password', env.KEYCLOAK_DEMO_PASSWORD); await page.click('#kc-login');
await page.waitForSelector('table.jc-table tbody tr', { timeout: 30000 });

// Traces: older pages append, and no trace appears twice.
let [a, b] = await more('Older traces');
[, b] = await more('Older traces');
const ids = await page.$$eval('table.jc-table tbody tr td a', as => as.map(x => x.getAttribute('href')));
check(b > a && new Set(ids).size === ids.length, `traces: ${a} → ${b} rows after two "Older traces", ${ids.length - new Set(ids).size} repeated`);
check(await page.locator('.jc-more').innerText().then(t => t.includes(`${b} traces`)), 'traces: the count under the table matches');
await page.screenshot({ path: `${out}01-traces.png` });

// Logs: "Older logs" appends 200 more.
await page.goto(`${base}/logs?env=local&range=24h`);
await page.waitForSelector('table.jc-table tbody tr', { timeout: 30000 });
[a, b] = await more('Older logs');
check(a === 200 && b === 400, `logs: ${a} → ${b} rows after "Older logs"`);

// Alerts: resolved alerts page through 100 at a time when there are more.
await page.goto(`${base}/alerts?state=resolved`);
await page.waitForSelector('table.jc-table tbody tr', { timeout: 30000 });
const resolved = await page.locator('table.jc-table tbody tr').count();
if (await page.locator('button:has-text("Load more")').count()) {
  [a, b] = await more('Load more');
  check(a === 100 && b > 100, `alerts: ${a} → ${b} resolved alerts after "Load more"`);
} else {
  console.log(`info alerts: ${resolved} resolved alerts, one page`);
}

// Trace page: only the panes scroll, not the layout as well.
await page.goto(`${base}/traces?env=local&range=24h&status=error`);
// The seeded service's traces (6 spans): other journeys add shorter error traces to this environment.
await page.click('table.jc-table tbody tr:has-text("e2e-local-app") td a >> nth=0');
await page.waitForSelector('.jc-waterfall .jc-wf-row');
await page.click('.jc-wf-row >> nth=3');
await page.waitForSelector('.jc-span-detail');
await page.waitForTimeout(1500);
const scroll = await page.evaluate(sel => {
  const content = document.querySelector(sel);
  const detail = document.querySelector('.jc-span-detail'), host = document.querySelector('.jc-fill-page'), wf = document.querySelector('.jc-waterfall');
  wf.scrollTop = wf.scrollHeight;
  const r = wf.getBoundingClientRect();
  return {
    host: host.scrollHeight - host.clientHeight, top: Math.round(r.top), bottom: Math.round(r.bottom),
    layout: content ? content.scrollHeight - content.clientHeight : -1,
    window: document.documentElement.scrollHeight - document.documentElement.clientHeight,
    detail: detail.scrollHeight > detail.clientHeight, detailBottom: Math.round(detail.getBoundingClientRect().bottom), viewport: innerHeight,
  };
}, CONTENT);
check(scroll.layout <= 0 && scroll.window <= 0, `trace page: layout overflow ${scroll.layout}px, window overflow ${scroll.window}px`);
check(scroll.detailBottom <= scroll.viewport, `trace page: span pane ends at ${scroll.detailBottom}px of ${scroll.viewport}px, scrolls itself: ${scroll.detail}`);
// The rows' visually hidden text stays inside the waterfall: the page box doesn't scroll, and the waterfall at its end is still in view (#342).
check(scroll.host <= 1 && scroll.top >= 0 && scroll.bottom <= scroll.viewport, `trace page: page box overflow ${scroll.host}px; scrolled to its end, the waterfall spans y=${scroll.top}–${scroll.bottom}`);
// The waterfall and the detail reach the bottom of the splits, a short trace's too, and each separator's band sits in the middle of the
// gap between its panes (owner, 12 Dec).
const panes = await page.evaluate(() => {
  const box = sel => document.querySelector(sel)?.getBoundingClientRect();
  const v = box('.jc-trace-v'), wf = box('.jc-waterfall'), detail = box('.jc-span-detail'), sep = box('.jc-trace > .juice-split-panel__separator');
  const findings = box('.jc-trace-top > jc-trace-findings > .jc-findings'), vsep = box('.jc-trace-v > .juice-split-panel__separator');
  return { fill: [wf.bottom, detail.bottom].map(b => Math.round(v.bottom - b)), side: [sep.left - wf.right, detail.left - sep.right].map(Math.round),
    stack: findings && vsep.height ? [vsep.top - findings.bottom, wf.top - vsep.bottom].map(Math.round) : null };
});
check(panes.fill.every(d => Math.abs(d) <= 1), `trace page: the waterfall and the detail end ${panes.fill.join(' and ')}px above the splits' bottom`);
check(Math.abs(panes.side[0] - panes.side[1]) <= 1, `trace page: the waterfall's separator has ${panes.side.join(' and ')}px on its sides`);
if (panes.stack) check(Math.abs(panes.stack[0] - panes.stack[1]) <= 1, `trace page: the findings' separator has ${panes.stack.join(' and ')}px above and below`);
await page.screenshot({ path: `${out}02-trace.png` });
// The findings' separator moves with the arrow keys and is remembered in this browser, as the waterfall's is.
if (panes.stack) {
  const vsep = page.locator('.jc-trace-v > [role=separator]');
  const before = Number(await vsep.getAttribute('aria-valuenow'));
  await vsep.focus();
  await page.keyboard.press('ArrowDown');
  await page.waitForFunction(v => Number(document.querySelector('.jc-trace-v > [role=separator]').getAttribute('aria-valuenow')) !== v, before, { timeout: 3000 }).catch(() => {});
  const moved = Number(await vsep.getAttribute('aria-valuenow'));
  await page.reload();
  await page.waitForSelector('.jc-trace-v.jc-with-top > [role=separator]');
  const kept = Number(await page.locator('.jc-trace-v > [role=separator]').getAttribute('aria-valuenow'));
  check(moved > before && Math.abs(kept - moved) <= 0.1, `trace page: the findings' separator went ${before} → ${moved} with ArrowDown, ${kept} after a reload`);
  await page.evaluate(() => localStorage.removeItem('pavellis.observability.trace.vsplit'));
}

// Long lists (#342): 24 findings and, with the Logs open, 200 logs (both stubbed, so the lists are long on any trace). At a desktop and a phone
// size the window never scrolls. Above 900 px the content area doesn't either, the waterfall fills the splits to their bottom with at least half their height (the findings fitted above it, at most half), and with findings and logs
// open it starts on screen.
const traceUrl = page.url();
await page.route('**/findings*', async route => {
  const real = await (await route.fetch()).json();
  const finding = i => ({ kind: 'telemetry', severity: i % 3 ? 'warning' : 'info', text: `Service svc-${i} sends no telemetry: its calls are timed only from outside.`, evidence: [] });
  await route.fulfill({ json: { ...real, findings: Array.from({ length: 24 }, (_, i) => finding(i)) } });
});
await page.route('**/telemetry/logs*', route => route.fulfill({ json: { truncated: false, nextCursor: null, items: Array.from({ length: 200 }, (_, i) => ({
  timestamp: new Date(Date.now() - i * 1000).toISOString(), severity: 'Information', severityNumber: 9, service: 'e2e-local-app', environment: 'local',
  instance: null, body: `Handled step ${i} of the order`, bodyTruncated: false, traceId: null, spanId: null, attributes: {} })) } }));
for (const [width, height] of [[1280, 720], [1024, 768], [390, 844]]) {
  await page.setViewportSize({ width, height });
  for (const open of [[], ['Logs'], ['Logs', 'Resource usage']]) {
    await page.goto(traceUrl);
    await page.waitForSelector('.jc-waterfall .jc-wf-row');
    await page.locator('[data-testid=finding]').nth(12).waitFor({ timeout: 15000 });
    for (const label of open) await page.locator('.jc-summary button', { hasText: label }).click();
    if (open.length) await page.locator('#jc-trace-logs tbody tr').nth(20).waitFor({ state: 'attached', timeout: 15000 });
    await page.waitForTimeout(1500);
    const m = await page.evaluate(sel => {
      const content = document.querySelector(sel), host = document.querySelector('.jc-fill-page'), wf = document.querySelector('.jc-waterfall');
      wf.scrollTop = wf.scrollHeight;
      const r = wf.getBoundingClientRect();
      return { window: document.scrollingElement.scrollHeight - innerHeight, layout: content.scrollHeight - content.clientHeight,
        host: host.scrollHeight - host.clientHeight, split: (s => ({ bottom: Math.round(s.bottom), height: Math.round(s.height) }))(document.querySelector('.jc-trace-v').getBoundingClientRect()),
        top: Math.round(r.top), bottom: Math.round(r.bottom), waterfall: Math.round(r.height),
        label: Math.round([...wf.querySelectorAll('.jc-wf-row')].at(-1)?.querySelector('.jc-wf-time')?.getBoundingClientRect().bottom ?? 0) - Math.round(r.bottom),
        lists: [...document.querySelectorAll('.jc-findings, #jc-trace-logs')].map(e => Math.round(e.getBoundingClientRect().height)),
        // A capped card scrolls, so a keyboard reaches it as one stop (#415).
        stops: [...document.querySelectorAll('.jc-findings, #jc-trace-logs')].map(e => e.tabIndex),
        // Stacked (a name above its bar), each span's duration label stays in its own row (#415). Side by side it may hang into the next row's top, clear of its bar.
        overlap: getComputedStyle(wf.querySelector('.jc-wf-head > span')).display !== 'none' ? 0 : Math.max(0, ...[...wf.querySelectorAll('.jc-wf-row')].map(row => Math.round((row.querySelector('.jc-wf-time')?.getBoundingClientRect().bottom ?? 0) - row.getBoundingClientRect().bottom))),
        // The usage region is a tab stop exactly while it overflows (Safari makes no scroller one by itself, #415).
        usage: [...document.querySelectorAll('.jc-trace-usage juice-scroll-region')].map(e => (e.scrollHeight > e.clientHeight + 1) === (e.tabIndex === 0)),
        // Scrolled, the Logs card keeps its column headings at its top, opaque over the rows (#415). A phone's stacked logs have none.
        head: (() => {
          const logs = document.querySelector('#jc-trace-logs'), th = logs?.querySelector('thead th');
          if (!th?.offsetHeight) return null;
          logs.scrollTop = 400;
          const head = { gap: Math.round(th.getBoundingClientRect().top - logs.getBoundingClientRect().top), bg: getComputedStyle(th).backgroundColor };
          logs.scrollTop = 0;
          return head;
        })(),
        // The Logs card, scrolling sideways, draws the scroll-edge shadows (#429).
        shadow: (() => { const logs = document.querySelector('#jc-trace-logs'); return !logs || getComputedStyle(logs).backgroundAttachment.startsWith('local'); })() };
    }, CONTENT);
    const what = `trace page ${width}×${height} with 24 findings${open.length ? ', ' + open.join(' and ') + ' open (200 logs)' : ''}`;
    check(m.window <= 0, `${what}: window overflow ${m.window}px`);
    if (width > 900) {
      // The findings' pane, fitted, takes at most half the splits (less the separator and its clearance), so the waterfall starts on screen.
      check(m.layout <= 0 && Math.abs(m.split.bottom - m.bottom) <= 1 && m.waterfall >= m.split.height / 2 - 24,
        `${what}: content overflow ${m.layout}px, waterfall ${m.waterfall}px tall ending at y=${m.bottom} (splits ${m.split.height}px ending at y=${m.split.bottom})`);
      check(m.top <= height - 120, `${what}: the waterfall starts at y=${m.top}, at least 120 px of it on screen`);
    }
    // Stacked, the page scrolls as a whole, but long findings and logs scroll in their cards (at most 60vh each), so the waterfall stays within reach.
    else check(m.lists.every(h => h <= 0.6 * height + 1), `${what}: findings and logs cards ${m.lists.join(', ')}px tall (at most ${Math.round(0.6 * height)})`);
    const found = await page.evaluate(`${layoutCheck}\nlayoutViolations(document)`);
    check(!found.length, `${what}: layout ${JSON.stringify(found).slice(0, 300)}`);
    check(m.label <= 0, `${what}: the last duration label ends ${m.label}px past the waterfall`);
    check(m.stops.every(t => t === 0), `${what}: findings and logs tab indexes ${m.stops.join(', ')}`);
    check(m.overlap <= 0, `${what}: a duration label hangs ${m.overlap}px into the next row`);
    check(m.usage.every(Boolean) && m.usage.length === (open.includes('Resource usage') ? 1 : 0), `${what}: usage region tab stop matches its overflow: ${m.usage}`);
    check(m.shadow, `${what}: the Logs card has no scroll-edge shadows`);
    if (m.head) check(m.head.gap <= 1 && !/, 0\)$|transparent/.test(m.head.bg), `${what}: scrolled, the Logs headings sit ${m.head.gap}px below the card top on ${m.head.bg}`);
    await page.screenshot({ path: `${out}03-trace-${width}-${open.length}.png` });
  }
}
// A long trace whose failing span is near its end: opened at 1440 with the findings fitted above, that span is selected and in the
// waterfall's view, not left below the pane the separator shrank (#481).
const traceId = randomBytes(16).toString('hex'), rootId = randomBytes(8).toString('hex'), t0 = BigInt(Date.now() - 120_000) * 1000000n, ms = 1000000n;
const spans = [{ spanId: rootId, name: 'POST /orders', kind: 2, start: 0n, end: 1300n }];
for (let i = 1; i < 60; i++) spans.push({ spanId: randomBytes(8).toString('hex'), parentSpanId: i < 4 ? rootId : spans[1 + ((i - 4) % 3)].spanId,
  name: `call step ${i}`, kind: 3, start: BigInt(i * 20), end: BigInt(i * 20 + 15), error: i === 58 });
await new Promise((resolve, reject) => {
  const req = request(`https://localhost:${collectorPort}/v1/traces`, { method: 'POST', ca: readFileSync(`${localDir}secrets/tls/ca.crt`),
    headers: { authorization: `Bearer ${readFileSync(`${localDir}secrets/otlp-tokens`, 'utf8').split(/\s/)[0]}`, 'content-type': 'application/json' } },
    res => { res.resume(); res.on('end', () => (res.statusCode === 200 ? resolve() : reject(new Error(`OTLP HTTP ${res.statusCode}`)))); });
  req.on('error', reject);
  req.end(JSON.stringify({ resourceSpans: [{ resource: { attributes: [{ key: 'service.name', value: { stringValue: 'e2e-paging-long' } },
    { key: 'deployment.environment.name', value: { stringValue: 'production' } }] }, scopeSpans: [{ spans: spans.map(x => ({ traceId, spanId: x.spanId,
    parentSpanId: x.parentSpanId, name: x.name, kind: x.kind, startTimeUnixNano: `${t0 + x.start * ms}`, endTimeUnixNano: `${t0 + x.end * ms}`,
    status: { code: x.error ? 2 : 1 } })) }] }] }));
});
await page.setViewportSize({ width: 1440, height: 900 });
// Listed once it is stored: opened before, the trace page would find nothing.
for (let tries = 0; tries < 20; tries++) {
  await page.goto(`${base}/traces?env=production&range=24h&trace=${traceId}`);
  if (await page.waitForSelector(`a[href*="${traceId}"]`, { timeout: 6000 }).catch(() => null)) break;
}
await page.goto(`${base}/traces/${traceId}?env=production&range=24h`);
await page.waitForSelector('.jc-wf-row.jc-selected');
await page.locator('[data-testid=finding]').nth(12).waitFor({ timeout: 15000 });
await page.waitForTimeout(2000);
const opened = await page.evaluate(() => {
  const row = document.querySelector('.jc-wf-row.jc-selected')?.getBoundingClientRect(), wf = document.querySelector('.jc-waterfall').getBoundingClientRect();
  return row ? { row: [row.top, row.bottom].map(Math.round), pane: [wf.top, wf.bottom].map(Math.round) } : null;
});
check(opened && opened.row[0] >= opened.pane[0] && opened.row[1] <= opened.pane[1],
  `trace page 1440: the opened failing span is at y=${opened?.row.join('–')}, the waterfall at y=${opened?.pane.join('–')}`);
await page.screenshot({ path: `${out}04-trace-opened-1440.png` });
// The findings' separator: Enter puts back the fitted size, the one a first load computes, and forgets the stored one.
const before = Number(await page.locator('.jc-trace-v > [role=separator]').getAttribute('aria-valuenow'));
await page.locator('.jc-trace-v > [role=separator]').focus();
await page.keyboard.press('ArrowUp');
await page.keyboard.press('ArrowUp');
await page.keyboard.press('Enter');
await page.waitForTimeout(800);
const reset = Number(await page.locator('.jc-trace-v > [role=separator]').getAttribute('aria-valuenow'));
const stored = await page.evaluate(() => localStorage.getItem('pavellis.observability.trace.vsplit'));
check(Math.abs(reset - before) <= 0.1 && stored === null, `trace page: Enter on the findings' separator reset it to ${reset} (fitted ${before}), stored ${stored}`);
await page.unroute('**/findings*');
await page.unroute('**/telemetry/logs*');

console.log('\nPROBLEMS:\n' + (problems.length ? [...new Set(problems)].join('\n') : 'none'));
await browser.close();
process.exit(problems.length ? 1 : 0);
