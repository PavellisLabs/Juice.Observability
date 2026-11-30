// UX audit (high): when the API fails, the Overview must not show six "0 services" tiles, "Nothing firing." or "Every evaluated service is healthy.".
// Each failed read shows "Couldn't load <thing>" with Retry in place of its panel; the panels whose reads worked render normally; Retry reads again,
// also when the very first read failed (the platform panel) and when the Retry fails again too.
// The failures are injected with page.route (500), the way the UX audit did, and always removed in a finally.
//   node e2e/load-error.mjs
// Needs the stack up. Screenshots land in e2e/shots/.
import { launch, signIn, steps, expect, finish, base } from './lib.mjs';

const problems = [];
const browser = await launch();
// The injected 500s are expected: they show up as console errors and HTTP answers >= 400 and aren't problems here.
const page = await signIn(browser, 'erin', problems, () => {});
const step = steps('load-error', problems)(page);

const isApi = (u, name) => u.pathname.startsWith('/api/') && u.pathname.endsWith(`/${name}`);
const healthUrl = u => isApi(u, 'health');
const alertsUrl = u => isApi(u, 'alerts');
const platformUrl = u => isApi(u, 'platform/overview');
const problem = route => route.fulfill({ status: 500, contentType: 'application/problem+json', body: JSON.stringify({ title: 'Internal error', detail: 'secret-server-detail', status: 500 }) });
const blocks = () => page.locator('[data-testid="load-error"]');
const retry = () => blocks().first().locator('[data-testid="load-error-retry"]');
const text = () => page.locator('body').innerText();

/** Runs `fn` with `matcher` answering 500, and removes the route whatever happens. */
async function failing(matcher, fn) {
  await page.route(matcher, problem);
  try { await fn(); } finally { await page.unroute(matcher, problem); }
}

await step('overview-health-fails', async () => {
  await failing(healthUrl, async () => {
    await page.goto(`${base}/`);
    await blocks().first().waitFor({ timeout: 30000 });
    const t = await text();
    expect((await blocks().count()) === 1, 'one error block (the alerts panel read worked)');
    expect(t.includes("Couldn't load service health"), "says it couldn't load service health");
    expect(t.includes('Internal error') && !t.includes('secret-server-detail'), 'shows the problem title, not its detail');
    expect(await page.locator('.jc-tile').count() === 0, 'no tiles');
    expect(!t.includes('0 services') && !t.includes('Every evaluated service is healthy'), 'no counts and no all-good sentence');
    expect(t.includes('Firing alerts'), 'the alerts panel still renders');
    // Retry while it still fails: the block stays.
    await retry().click();
    await page.waitForTimeout(1500);
    expect((await blocks().count()) === 1 && await page.locator('.jc-tile').count() === 0, 'Retry that fails again keeps the block');
  });
  await retry().click();
  await page.locator('.jc-tile').first().waitFor({ timeout: 30000 });
  expect(await page.locator('.jc-tile').count() === 6, 'six tiles after Retry');
  expect((await blocks().count()) === 0, 'no error block after Retry');
});

await step('overview-alerts-fail-then-retry', async () => {
  await failing(alertsUrl, async () => {
    await page.goto(`${base}/`);
    await blocks().first().waitFor({ timeout: 30000 });
    const t = await text();
    expect(t.includes("Couldn't load firing alerts"), "says it couldn't load firing alerts");
    expect(!t.includes('Nothing firing'), 'no "Nothing firing"');
    await page.locator('.jc-tile').first().waitFor({ timeout: 30000 });
    expect(await page.locator('.jc-tile').count() === 6, 'the service tiles still render');
  });
  await retry().click();
  await page.locator('text=service-error-rate').first().waitFor({ timeout: 30000 });
  expect((await blocks().count()) === 0, 'the alerts after Retry');
});

await step('platform-first-read-fails-then-retry', async () => {
  await failing(platformUrl, async () => {
    await page.goto(`${base}/`);
    await page.locator('#jc-platform-title').waitFor({ timeout: 30000 });
    await blocks().first().waitFor({ timeout: 30000 });
    expect((await blocks().first().innerText()).includes("Couldn't load platform status"), "says it couldn't load platform status");
  });
  await retry().click();
  await page.locator('.jc-platform h3:has-text("Disk")').waitFor({ timeout: 45000 });
  expect((await blocks().count()) === 0, 'the platform figures after Retry');
});

await step('services-fail', async () => {
  await failing(healthUrl, async () => {
    await page.goto(`${base}/services`);
    await blocks().first().waitFor({ timeout: 30000 });
    const t = await text();
    expect(t.includes("Couldn't load services"), "says it couldn't load services");
    expect(!t.includes('No services'), 'no empty row');
  });
  await retry().click();
  await page.locator('table.jc-table tbody tr').first().waitFor({ timeout: 30000 });
  expect((await blocks().count()) === 0, 'the list after Retry');
});

await browser.close();
finish(problems);
