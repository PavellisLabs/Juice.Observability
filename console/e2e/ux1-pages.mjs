// UX1 slice C (services-390, topology-390, service-alerts, error-retry, times), on the local stack:
//   390 px   Services, Resources and Dependencies don't scroll sideways, the toolbar avatar is fully visible, the graph's Fit button sits inside
//            the viewport, and the graph (after load and after a 1440 -> 390 resize) draws inside its canvas.
//   filter   the page's own filter narrows Services and Resources; no extra box stays in the toolbar.
//   service  a service with firing alerts shows "Firing alerts (n)" with n from the API; a 500 on /alerts shows the strip's own error while the
//            health card renders; Retry recovers.
//   errors   a 500 on the read of Service, Resource, Dependencies, Integrations shows "Couldn't load ..." and Retry recovers.
//   times    no Service, Resource, Timeline, Trace or Integrations page shows a raw ISO time or a time without its zone.
//   viewer   victor sees New instance disabled with the admin reason, and no write request is made while he clicks it.
//   node e2e/ux1-pages.mjs
// Needs the stack up with demo traffic. Screenshots land in e2e/shots/.
import { base, expect, finish, launch, shell, signIn, steps, tokenFor } from './lib.mjs';

const problems = [];
const browser = await launch();
const page = await signIn(browser, 'victor', problems, () => {});
const step = steps('ux1-pages', problems)(page);
const loaded = () => shell.loadingBar(page).waitFor({ state: 'detached', timeout: 20000 }).catch(() => {});
const text = () => page.locator('body').innerText();
/** The page's text without its charts: an axis label ("17:20") is a tick of a scale, not a time of an event. */
const textWithoutCharts = () => page.evaluate(() => {
  const copy = document.body.cloneNode(true);
  copy.querySelectorAll('jc-chart, svg, canvas').forEach(e => e.remove());
  return copy.innerText ?? copy.textContent;
});

// ─── the API, as victor, for what the pages must agree with ───
let bearer = null;
const api = async path => {
  const get = async () => fetch(`${base}/api/v1${path}`, { headers: { authorization: `Bearer ${bearer ??= await tokenFor('victor')}` } });
  let r = await get();
  if (r.status === 401) { bearer = null; r = await get(); }
  return r.json();
};
const tenant = (await api('/tenants')).items[0].id;
const firing = [];
for (let cursor = null, i = 0; i < 25; i++) {
  const p = await api(`/tenants/${tenant}/alerts?state=firing&limit=200${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ''}`);
  firing.push(...p.items);
  if (!(cursor = p.nextCursor)) break;
}

const problemBody = JSON.stringify({ title: 'Internal error', detail: 'secret-server-detail', status: 500 });
const fail500 = route => route.fulfill({ status: 500, contentType: 'application/problem+json', body: problemBody });
/** Runs `fn` with `matcher` answering 500, and removes the route whatever happens. */
async function failing(matcher, fn) {
  await page.route(matcher, fail500);
  try { await fn(); } finally { await page.unroute(matcher, fail500); }
}
const isApi = (u, tail) => u.pathname.startsWith('/api/') && (typeof tail === 'string' ? u.pathname.endsWith(tail) : tail.test(u.pathname));
const blocks = () => page.locator('[data-testid="load-error"]');

/** Whether the page scrolls sideways, and where the toolbar avatar is. */
const layout = () => page.evaluate(() => {
  const avatar = document.querySelector('juice-user-profile')?.getBoundingClientRect();
  return {
    scroll: document.documentElement.scrollWidth, inner: window.innerWidth,
    avatar: avatar ? { left: avatar.left, right: avatar.right, width: avatar.width } : null,
  };
});
const expectFits = async what => {
  const l = await layout();
  expect(l.scroll <= l.inner, `${what}: the page is ${l.scroll} px wide in ${l.inner} px`);
  expect(l.avatar && l.avatar.width > 0 && l.avatar.left >= 0 && l.avatar.right <= l.inner, `${what}: the toolbar avatar isn't fully visible (${JSON.stringify(l.avatar)})`);
};
/** No toolbar search box is left on a page that filters in itself: nothing in the toolbar is a text field but the trace lookup. */
const toolbarBoxes = () => page.evaluate(sel => [...document.querySelectorAll(`${sel}, juice-search-bar input`)].filter(i => i.getClientRects().length > 0 && !i.closest('juice-go-to')).length, shell.toolbarInput);

await page.setViewportSize({ width: 390, height: 844 });

for (const path of ['services', 'resources?type=host']) {
  await step(`390-${path.split('?')[0]}`, async () => {
    await page.goto(`${base}/${path}`);
    await page.locator('table.jc-table tbody tr').first().waitFor({ timeout: 30000 });
    await loaded();
    await expectFits(path);
    const filter = page.locator('[data-testid=page-filter]');
    expect(await filter.count() === 1, `${path}: the page has its own filter`);
    const box = await filter.boundingBox();
    expect(box && box.x >= 0 && box.x + box.width <= 390, `${path}: the filter is inside the viewport (${JSON.stringify(box)})`);
    expect(await toolbarBoxes() === 0, `${path}: a search box is left in the toolbar`);
  });
}

await step('390-filter-narrows-the-lists', async () => {
  await page.goto(`${base}/services`);
  const rows = page.locator('table.jc-table tbody tr a');
  await rows.first().waitFor({ timeout: 30000 });
  await loaded();
  const all = await rows.count();
  const first = (await rows.first().textContent()).trim();
  await page.fill('[data-testid=page-filter]', first.toUpperCase().slice(0, 4));
  await page.waitForTimeout(300);
  const narrowed = await rows.count();
  expect(narrowed <= all && narrowed >= 1, `a filter on "${first.slice(0, 4)}" keeps ${narrowed} of ${all} rows`);
  await page.fill('[data-testid=page-filter]', '<b>zzz</b>.*');
  await page.locator('table.jc-table tbody td', { hasText: 'No services match "<b>zzz</b>.*".' }).waitFor({ timeout: 5000 });
  expect(await page.locator('table.jc-table tbody b').count() === 0, 'markup in the filter stays text');
  await page.fill('[data-testid=page-filter]', '');
  await page.waitForTimeout(300);
  expect(await rows.count() === all, 'an empty filter shows every row again');
});

await step('390-dependencies', async () => {
  await page.goto(`${base}/topology`);
  await page.locator('.jc-graph canvas').first().waitFor({ timeout: 30000 });
  await loaded();
  await page.waitForTimeout(1000);
  await expectFits('topology');
  const fit = await page.locator('button', { hasText: 'Fit' }).boundingBox();
  expect(fit && fit.x >= 0 && fit.x + fit.width <= 390 && fit.y >= 0, `Fit is inside the viewport (${JSON.stringify(fit)})`);
});

/** The graph's drawn pixels: whether anything is drawn, and whether any of it touches the canvas's outer 6 px (a node cut off by the edge). */
const graphInk = () => page.evaluate(() => {
  const host = document.querySelector('.jc-graph');
  const canvases = [...host.querySelectorAll('canvas')];
  let ink = 0, edge = 0;
  for (const c of canvases) {
    const ctx = c.getContext('2d', { willReadFrequently: true });
    const { width, height } = c;
    const data = ctx.getImageData(0, 0, width, height).data;
    const band = 6 * (width / c.getBoundingClientRect().width || 1);
    for (let y = 0; y < height; y++) {
      for (let x = 0; x < width; x++) {
        if (data[(y * width + x) * 4 + 3] === 0) continue;
        ink++;
        if (x < band || y < band || x >= width - band || y >= height - band) edge++;
      }
    }
  }
  const r = host.getBoundingClientRect();
  return { ink, edge, left: r.left, right: r.right, width: r.width };
});

await step('graph-draws-inside-its-canvas-after-load-and-resize', async () => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`${base}/topology`);
  await page.locator('.jc-graph canvas').first().waitFor({ timeout: 30000 });
  await loaded();
  await page.waitForTimeout(1000);
  let g = await graphInk();
  expect(g.ink > 0, 'the graph draws something at 1440');
  expect(g.edge === 0, `at 1440 ${g.edge} drawn pixels touch the canvas edge`);
  await page.setViewportSize({ width: 390, height: 844 });
  await page.waitForTimeout(1200);   // the resize watch settles (100 ms), then fits
  g = await graphInk();
  expect(g.ink > 0, 'the graph still draws after the resize to 390');
  expect(g.left >= 0 && g.right <= 390, `the graph's box is inside the viewport (${g.left}..${g.right})`);
  // #249: when fitting the whole graph would shrink its labels below a readable size, the graph shows part of it at a readable
  // size and says so; Fit then shows all of it, inside the canvas.
  if ((await page.locator('[data-testid=graph-status]').innerText()).includes('Shown at a readable size')) {
    await page.click('[data-testid=graph-fit]');
    await page.waitForTimeout(500);
    g = await graphInk();
  }
  expect(g.edge === 0, `after 1440 -> 390 ${g.edge} drawn pixels touch the canvas edge (nodes cut off)`);
  await expectFits('topology after the resize');
});

// ─── Service: Operations tab (owner, 10 Dec): a row click selects; the name opens Traces filtered to it ───
await step('service-operations-select-and-open', async () => {
  const shop = (await api(`/tenants/${tenant}/resources?type=service&limit=200`)).items.find(s => s.key === 'demo-shop/orders');
  await page.goto(`${base}/services/${shop.id}?tab=operations`);
  const row = page.locator('[data-testid=operation-row]').first();
  await row.waitFor({ timeout: 30000 });
  const name = (await row.locator('[data-testid=operation-traces]').textContent()).trim();
  await row.locator('td').nth(2).click();
  await page.waitForURL(u => new URL(u).searchParams.get('op') === name && new URL(u).searchParams.get('tab') === 'operations', { timeout: 10000 });
  // The row re-renders after the URL changes.
  await page.locator('[data-testid=operation-row][aria-current=true]', { hasText: name }).waitFor({ timeout: 5000 })
    .catch(() => expect(false, 'the clicked row is not shown as selected'));
  await row.locator('[data-testid=operation-traces]').click();
  await page.waitForURL(u => new URL(u).searchParams.get('tab') === 'traces' && new URL(u).searchParams.get('op') === name, { timeout: 10000 });
  await page.locator('.jc-chip', { hasText: `operation: ${name}` }).waitFor({ timeout: 10000 });
});

// ─── Service: firing alerts ───
const byService = new Map();
for (const a of firing.filter(a => a.subjectType === 'service' && a.subjectId)) byService.set(a.subjectId, (byService.get(a.subjectId) ?? 0) + 1);
const [busyId, busyCount] = [...byService.entries()].sort((a, b) => b[1] - a[1])[0] ?? [null, 0];

await step('service-firing-alerts', async () => {
  await page.setViewportSize({ width: 1440, height: 900 });
  if (!busyId) { console.log('  no service has a firing alert in the demo data: the count is checked as 0'); }
  const id = busyId ?? (await api(`/tenants/${tenant}/resources?type=service&limit=1`)).items[0].id;
  await page.goto(`${base}/services/${id}`);
  await page.locator('[data-testid=service-alerts-count]').waitFor({ timeout: 30000 });
  const n = Number((await page.locator('[data-testid=service-alerts-count]').textContent()).replace(/\D/g, ''));
  expect(n === busyCount, `the card says ${n} firing alert(s), the API has ${busyCount} for this service`);
  expect(await page.locator('[data-testid=service-alert]').count() === busyCount, 'one row per alert');
  if (busyCount) expect(await page.locator('[data-testid=service-alert] a').first().getAttribute('href').then(h => /\/alerts\//.test(h ?? '')), 'each row links to its alert');
  else expect((await text()).includes('No firing alerts.'), 'says "No firing alerts."');

  await failing(u => isApi(u, '/alerts'), async () => {
    await page.reload();
    await blocks().first().waitFor({ timeout: 30000 });
    const t = await text();
    expect(t.includes("Couldn't load firing alerts"), "the strip says it couldn't load firing alerts");
    expect(!t.includes('secret-server-detail') && !t.includes('No firing alerts.'), 'no detail and no "No firing alerts."');
    expect(await page.locator('.jc-health-card').count() > 0 || (await text()).includes('No health evaluated'), 'the health area still renders');
  });
  await blocks().first().locator('[data-testid=load-error-retry]').click();
  await page.locator('[data-testid=service-alerts-count]').waitFor({ timeout: 30000 });
  expect(await blocks().count() === 0, 'no error block after Retry');
});

// ─── errors: each read fails, Retry recovers ───
async function readFails(name, path, tail, what, ready) {
  await step(`error-${name}`, async () => {
    await failing(u => isApi(u, tail), async () => {
      await page.goto(`${base}/${path}`);
      await blocks().first().waitFor({ timeout: 30000 });
      const t = await text();
      expect(t.includes(`Couldn't load ${what}`), `says it couldn't load ${what}`);
      expect(!t.includes('secret-server-detail'), 'shows no server detail');
    });
    await blocks().first().locator('[data-testid=load-error-retry]').click();
    await blocks().first().waitFor({ state: 'detached', timeout: 30000 });
    await ready().waitFor({ timeout: 30000 });
    expect(await blocks().count() === 0, `no error block after Retry (${name})`);
  });
}
const someService = (await api(`/tenants/${tenant}/resources?type=service&limit=1`)).items[0];
const someHost = (await api(`/tenants/${tenant}/resources?type=host&limit=1`)).items[0];
await readFails('service', `services/${someService.id}`, `/resources/${someService.id}`, 'the service', () => page.locator('.jc-health-strip'));
if (someHost) await readFails('resource', `resources/${someHost.id}`, `/resources/${someHost.id}`, 'the resource', () => page.locator('h2', { hasText: 'Identity' }));
await readFails('dependencies', 'topology', '/topology', 'the dependency graph', () => page.locator('.jc-graph canvas').first());
await readFails('integrations', 'integrations', /\/integrations\/plugins$/, 'integrations', () => page.locator('[data-testid=integrations], [data-testid=integrations-none]').first());

// ─── times: a zone on every time, no raw ISO ───
const RAW_ISO = /\d{4}-\d{2}-\d{2}T\d{2}:\d{2}/;
// "Nov 30, 20:50 GMT+7" / "Dec 31 2025, 23:59:59 UTC", and with milliseconds in the trace and log tables: "Dec 2, 05:52:12.868 GMT+7": a clock time with its zone. A clock time with no zone after it is the defect.
const CLOCK_NO_ZONE = /\b\d{2}:\d{2}(:\d{2}(\.\d{3})?)?(?![\d:.]|\s+(UTC|GMT))/;
async function noBareTimes(name, path, ready) {
  await step(`times-${name}`, async () => {
    await page.goto(`${base}/${path}`);
    await ready().waitFor({ timeout: 30000 });
    await loaded();
    const t = await textWithoutCharts();
    expect(!RAW_ISO.test(t), `${name}: a raw ISO time is on the page: ${RAW_ISO.exec(t)?.[0]}`);
    const bare = CLOCK_NO_ZONE.exec(t);
    expect(!bare, `${name}: a clock time without a zone: "${t.slice(Math.max(0, bare?.index - 20), (bare?.index ?? 0) + 20).replace(/\s+/g, ' ')}"`);
  });
}
await noBareTimes('service', `services/${someService.id}`, () => page.locator('.jc-health-strip'));
if (someHost) await noBareTimes('resource', `resources/${someHost.id}`, () => page.locator('h2', { hasText: 'Identity' }));
await noBareTimes('timeline', 'timeline', () => page.locator('[data-testid=timeline] tbody tr').first());
await noBareTimes('integrations', 'integrations', () => page.locator('[data-testid=integrations], [data-testid=integrations-none]').first());
await step('times-trace', async () => {
  const traces = await api(`/tenants/${tenant}/telemetry/traces?limit=1&from=${encodeURIComponent(new Date(Date.now() - 3_600_000).toISOString())}&to=${encodeURIComponent(new Date().toISOString())}`);
  const id = traces.items?.[0]?.traceId;
  if (!id) { console.log('  no recent trace: skipped'); return; }
  await page.goto(`${base}/traces/${id}`);
  await page.locator('.jc-summary').waitFor({ timeout: 30000 });
  const t = await text();
  expect(!RAW_ISO.test(t), `trace: a raw ISO time is on the page: ${RAW_ISO.exec(t)?.[0]}`);
  expect(/\b(UTC|GMT)/.test(await page.locator('.jc-summary time').first().textContent()), 'the trace start carries its zone');
});

// ─── viewer: New instance is disabled, names the role, and no write is made ───
await step('viewer-integrations-new', async () => {
  const writes = [];
  const watch = r => { if (/\/api\//.test(r.url()) && ['POST', 'PUT', 'DELETE', 'PATCH'].includes(r.method())) writes.push(`${r.method()} ${r.url()}`); };
  page.on('request', watch);
  try {
    await page.goto(`${base}/integrations`);
    await page.locator('[data-testid=integrations], [data-testid=integrations-none]').first().waitFor({ timeout: 30000 });
    const button = page.locator('[data-testid=integration-new]');
    if (!await button.count()) {
      // No plugin is installed in this stack, so there is nothing to create: the list says so, and the disabled button is the unit test's.
      console.log("  no integration plugin installed: the New instance button isn't shown");
      return;
    }
    expect(await button.isDisabled(), 'New instance is disabled for a viewer');
    const describedBy = await button.getAttribute('aria-describedby');
    expect(describedBy && (await page.locator(`#${describedBy}`).textContent()).includes('Needs the admin role.'), 'it names the role it needs');
    await button.click({ force: true }).catch(() => {});
    await page.waitForTimeout(500);
  } finally { page.off('request', watch); }
  expect(writes.length === 0, `a viewer's click made write request(s): ${writes.join(', ')}`);
});

await browser.close();
finish(problems);
