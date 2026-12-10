// W-60 (single-tenant local console): no tenant reaches a user of a local deployment.
//   1. alice (admin) opens every core page, a service and an alert with the stack's real data, every embedded Alert notifications page, and a
//      notification's and a delivery's own page.
//   2. On each: neither "tenant" nor the deployment's tenant Id in the visible text, a title, a label, a placeholder, or the address.
//   node e2e/single-tenant.mjs
// Needs the stack up (BASE, KEYCLOAK as for the other journeys).
import { launch, signIn, steps, expect, finish, base, env } from './lib.mjs';

const TENANT = (env.JUICE_PLATFORM_TENANT_ID ?? '').toLowerCase();
// The embedded notification pages the menu lists (app-routing's NOTIFICATIONS_PAGES).
const NOTIFICATION_PAGES = ['overview', 'deliveries', 'notifications', 'correlations', 'storms', 'integrations', 'routes', 'mutes', 'allowlist', 'types', 'settings'];
const PAGES = ['', 'services', 'traces', 'logs', 'metrics', 'alerts', 'incidents', 'topology', 'resources', 'timeline', 'rules', 'silences', 'integrations'];

const problems = [];
const browser = await launch();
const page = await signIn(browser, 'alice', problems);
const step = steps('single-tenant', problems)(page);

/** What a user can read on the page, and where they are. */
const said = () => page.evaluate(() => [document.body.innerText, location.href,
  ...Array.from(document.querySelectorAll('[title],[aria-label],[placeholder]')).flatMap(e => ['title', 'aria-label', 'placeholder'].map(a => e.getAttribute(a) ?? ''))]);
async function noTenant(where) {
  // The page has rendered (its heading) and finished loading: a page that never loads fails here rather than being checked half-drawn.
  await page.locator('[role="main"] h1').first().waitFor({ timeout: 15000 });
  await page.locator('.jc-loading-bar').first().waitFor({ state: 'detached', timeout: 15000 });
  for (const s of await said()) {
    // Names in the telemetry (tenant.mjs sends service tenant-control-…, scope tenant-check) are the data, not the product's words.
    const at = s.replace(/tenant[-.][\w.-]+/gi, m => '_'.repeat(m.length)).search(/tenant/i);
    expect(at < 0, `${where}: "tenant" in "…${s.slice(Math.max(0, at - 60), at + 40)}…"`);
    expect(!TENANT || !s.toLowerCase().includes(TENANT), `${where}: the tenant Id in "${s.slice(0, 120)}…"`);
  }
}

try {
  expect(TENANT, 'the stack\'s .env names its tenant');
  for (const p of PAGES) {
    await step(`page-${p || 'overview'}`, async () => { await page.goto(`${base}/${p}`); await noTenant(`/${p}`); });
  }
  for (const [list, row] of [['services', 'a[href*="/services/"]'], ['alerts', 'a[href*="/alerts/"]:not([href*="/alerts/notifications"])']]) {
    await step(`first-of-${list}`, async () => {
      await page.goto(`${base}/${list}`);
      const link = page.locator(`[role="main"] ${row}`).first();
      await link.waitFor({ timeout: 30000 });
      await link.click();
      await page.waitForURL(new RegExp(`/${list}/.+`));
      await noTenant(page.url());
    });
  }
  for (const p of NOTIFICATION_PAGES) {
    await step(`notifications-${p}`, async () => { await page.goto(`${base}/alerts/notifications/${p}`); await noTenant(`/alerts/notifications/${p}`); });
  }
  // A notification's and a delivery's own page (the escalation policies aren't offered in this Console: app-routing's NOTIFICATIONS_PAGES).
  for (const list of ['notifications', 'deliveries']) {
    await step(`first-of-notifications-${list}`, async () => {
      await page.goto(`${base}/alerts/notifications/${list}`);
      const link = page.locator(`[role="main"] a[href*="/alerts/notifications/${list}/"]`).first();
      await link.waitFor({ timeout: 30000 });
      await link.click();
      await page.waitForURL(new RegExp(`/alerts/notifications/${list}/.+`));
      await noTenant(page.url());
    });
  }
} finally {
  await browser.close();
}
finish(problems);
