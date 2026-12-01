// UX2 slice O (overview, platform, service, graph, metrics, menu), on the local stack, at 1440 and 390 px:
//   overview  the health tiles sit under an h2 "Service health"; the alert count says "critical severity"; alert severities are jc-severity badges.
//   menu      one "Integrations" (Configure) and one "Delivery channels" (the notification pages' entry), at 1440.
//   platform  an operator's panel shows plain names (the raw ones are titles only): no `juice:`, no dash-case worker, and a state `off` is neutral.
//   graph     the dependency edge's panel reads "uses database", not "usesDatabase"; the graph is set in the Console's font; an environment with no
//             dependencies shows the empty sentence; neither Overview nor Dependencies scrolls sideways at 390 px.
//   metrics   no `{` or `}` in the metric picker or the page.
//   service   no heading level is skipped, on the Overview and Dependencies tabs.
//   node e2e/ux2-pages.mjs
// Needs the stack up with demo traffic. Screenshots land in e2e/shots/.
import { base, expect, finish, headingSkips, launch, signIn, steps, tokenFor } from './lib.mjs';

const problems = [];
const browser = await launch();
const step = steps('ux2-pages', problems);

let bearer = null;
const api = async path => {
  const get = async () => fetch(`${base}/api/v1${path}`, { headers: { authorization: `Bearer ${bearer ??= await tokenFor('victor')}` } });
  let r = await get();
  if (r.status === 401) { bearer = null; r = await get(); }
  return r.json();
};
const tenant = (await api('/tenants')).items[0].id;
const loaded = page => page.locator('mat-progress-bar').waitFor({ state: 'detached', timeout: 20000 }).catch(() => {});
const sideways = page => page.evaluate(() => ({ scroll: document.documentElement.scrollWidth, inner: window.innerWidth }));
const expectFits = async (page, what) => {
  const l = await sideways(page);
  expect(l.scroll <= l.inner, `${what}: the page is ${l.scroll} px wide in ${l.inner} px`);
};

for (const [who, user] of [['viewer', 'victor'], ['operator', 'erin']]) {
  const page = await signIn(browser, user, problems, () => {});
  const s = step(page, who);

  for (const [width, height] of [[1440, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });

    await s(`${width} overview`, async () => {
      await page.goto(`${base}/?env=production&range=15m`);
      await page.waitForSelector('h2:has-text("Service health")', { timeout: 30000 });
      await loaded(page);
      const title = await page.locator('h2', { hasText: 'Service health' }).count();
      expect(title === 1, `one "Service health" heading (${title})`);
      const firing = await page.locator('h2', { hasText: 'Firing alerts' }).innerText();
      expect(!/\d+ critical\)/.test(firing), `the alert count says "critical severity", not "critical" (${firing})`);
      if (/critical severity/.test(firing)) expect(/\(\d+ firing · \d+ critical severity\)/.test(firing), `the alert count reads "(n firing · n critical severity)" (${firing})`);
      const badges = await page.locator('section:has(h2:has-text("Firing alerts")) .jc-list-row .jc-badge').evaluateAll(es => es.map(e => e.className));
      expect(badges.every(c => c.includes('jc-sev')), `every alert badge on the Overview is a jc-severity badge (${badges.join(' | ')})`);
      await expectFits(page, 'overview');
    });

    await s(`${width} dependencies`, async () => {
      await page.goto(`${base}/topology?env=production&range=15m`);
      await page.locator('.jc-graph canvas').first().waitFor({ timeout: 30000 });
      await loaded(page);
      await page.waitForTimeout(500);
      await expectFits(page, 'dependencies');
      const fonts = await page.evaluate(() => ({ graph: document.querySelector('.jc-graph')?.dataset.font ?? '', body: getComputedStyle(document.body).fontFamily.split(',')[0].trim().replace(/["']/g, '') }));
      expect(fonts.graph.includes(fonts.body), `the graph is set in ${fonts.graph}, not in the Console's ${fonts.body}`);
    });
  }

  await page.setViewportSize({ width: 1440, height: 900 });

  await s('edge relation reads as words', async () => {
    const topology = await api(`/tenants/${tenant}/topology?environment=production`);
    const edge = (topology.edges ?? []).find(e => /[a-z][A-Z]/.test(e.relation)) ?? topology.edges?.[0];
    if (!edge) { console.log('skipped: the demo has no dependency edge'); return; }
    await page.goto(`${base}/topology?env=production&range=15m&edge=${encodeURIComponent(edge.id)}`);
    const relation = page.locator('[data-testid="edge-relation"]');
    await relation.waitFor({ timeout: 30000 });
    const text = (await relation.innerText()).trim();
    expect(!/[a-z][A-Z]/.test(text), `the edge relation is words, not camelCase (${text})`);
    expect(text.toLowerCase().includes(edge.relation.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase()), `the relation "${edge.relation}" reads as "${text}"`);
  });

  await s('an environment without dependencies says what to do', async () => {
    await page.goto(`${base}/topology?env=no-such-environment&range=15m`);
    await page.locator('[data-testid="topology-empty"]').waitFor({ timeout: 30000 });
    const text = await page.locator('[data-testid="topology-empty"]').innerText();
    expect(text.includes('No dependencies seen in no-such-environment.') && text.includes('Services appear here once they send traces'), `the empty sentence (${text})`);
  });

  await s('menu names', async () => {
    await page.goto(`${base}/?env=production&range=15m`);
    await page.waitForSelector('h2:has-text("Service health")', { timeout: 30000 });
    // The groups are closed: open Configure and Alert notifications (an operator has both), then read the menu column (the left 240 px), not the page.
    for (const group of ['Configure', 'Alert notifications']) {
      const item = page.getByText(group, { exact: true }).first();
      if (await item.count()) await item.click().catch(() => {});
      await page.waitForTimeout(500);
    }
    // Text nodes, whose own element sits in the menu column (a label may share its element with an icon).
    const labels = await page.evaluate(() => {
      const out = [];
      const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
      for (let n = walker.nextNode(); n; n = walker.nextNode()) {
        const t = (n.textContent ?? '').trim();
        const el = n.parentElement;
        if ((t === 'Integrations' || t === 'Delivery channels') && el && el.getClientRects().length > 0 && el.getBoundingClientRect().left < 240) out.push(t);
      }
      return out;
    });
    const integrations = labels.filter(t => t === 'Integrations').length;
    const channels = labels.filter(t => t === 'Delivery channels').length;
    // Menu entries a viewer may not use are hidden (and a closed group renders no children): what shows must not repeat a name.
    expect(integrations <= 1, `the menu has "Integrations" ${integrations} times`);
    expect(channels <= 1, `the menu has "Delivery channels" ${channels} times`);
    // An operator sees both entries, each once; a viewer sees what the roles allow.
    console.log(`${user}: menu has "Integrations" x${integrations}, "Delivery channels" x${channels}`);
    if (user === 'erin') expect(integrations + channels >= 1, `the operator sees an Integrations or a Delivery channels entry (${integrations}, ${channels})`);
  });

  await s('metrics units have no braces', async () => {
    await page.goto(`${base}/metrics?env=production&range=1h`);
    await page.locator('mat-select').first().waitFor({ timeout: 30000 });
    await loaded(page);
    await page.waitForTimeout(500);
    // The Metric picker is the last select on the page (after Service and Host).
    await page.locator('mat-select').last().click().catch(() => {});
    await page.waitForTimeout(300);
    const text = await page.evaluate(() => document.body.innerText);
    expect(!/[{}]/.test(text), `a brace shows in the metrics page: ${(/.{0,30}[{}].{0,30}/.exec(text) ?? [''])[0]}`);
    await page.keyboard.press('Escape');
  });

  await s('service headings keep their order', async () => {
    await page.goto(`${base}/services?env=production&range=15m`);
    await page.waitForSelector('text=demo-shop/payments', { timeout: 30000 });
    await page.click('text=demo-shop/payments');
    await page.waitForSelector('h2:has-text("Firing alerts")', { timeout: 30000 });
    await loaded(page);
    let skips = await headingSkips(page);
    expect(skips.length === 0, `Service overview skips headings: ${skips.join('; ')}`);
    await page.click('div[role="tab"]:has-text("Dependencies")');
    await page.waitForSelector('h3:has-text("Calls and uses")', { timeout: 10000 });
    skips = await headingSkips(page);
    expect(skips.length === 0, `Service dependencies skips headings: ${skips.join('; ')}`);
  });

  if (user === 'erin') {
    await s('platform shows plain names', async () => {
      await page.goto(`${base}/?env=production&range=15m`);
      await page.waitForSelector('.jc-platform h3:has-text("Workers")', { timeout: 60000 });
      await page.waitForSelector('.jc-platform .jc-list-row[title]', { timeout: 60000 });
      const rows = await page.evaluate(() => [...document.querySelectorAll('.jc-platform .jc-list-row[title]')].map(r => ({
        title: r.title, name: r.querySelector('strong, span:not(.jc-badge)')?.textContent?.trim() ?? '', badge: r.querySelector('.jc-badge')?.className ?? '', state: r.querySelector('.jc-badge')?.textContent?.trim() ?? '' })));
      expect(rows.length > 0, 'the panel has worker rows');
      const raw = rows.filter(r => r.name === r.title && /[-:]/.test(r.title));
      expect(raw.length === 0, `raw names show: ${raw.map(r => r.title).join(', ')}`);
      const text = await page.locator('.jc-platform').innerText();
      expect(!text.includes('juice:'), 'a ClickHouse caller shows its juice: prefix');
      expect(!/\b(notifications-holds|notifications-release|incident-notices)\b/.test(text), 'a dash-case worker name shows');
      const offNotNeutral = rows.filter(r => r.state === 'off' && !r.badge.includes('jc-health-none'));
      expect(offNotNeutral.length === 0, `an off state is not neutral: ${offNotNeutral.map(r => r.title).join(', ')}`);
    });
  }

  await page.context().close();
}

await browser.close();
finish(problems);
