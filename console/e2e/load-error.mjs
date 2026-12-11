// UX audit (high): when the API fails, the Overview must not show zero counts, "Nothing firing." or an all-healthy status line.
// Each failed read shows "Couldn't load <thing>" with Retry in place of its panel; the panels whose reads worked render normally; Retry reads again,
// also when the very first read failed (the platform summary) and when the Retry fails again too.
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

const healthBar = () => page.locator('.jc-hbar a');
const firingValue = () => page.locator('[data-testid="number-firing"] .jc-ov-value');

await step('overview-health-fails', async () => {
  await failing(healthUrl, async () => {
    await page.goto(`${base}/`);
    await blocks().first().waitFor({ timeout: 30000 });
    await firingValue().waitFor({ timeout: 30000 });
    const t = await text();
    expect((await blocks().count()) === 1, 'one error block (the other reads worked)');
    expect(t.includes("Couldn't load service health"), "says it couldn't load service health");
    expect(t.includes('Internal error') && !t.includes('secret-server-detail'), 'shows the problem title, not its detail');
    expect(await healthBar().count() === 0, 'no health bar');
    expect(!(await page.getByTestId('overview-status').innerText()).includes('healthy') && !t.includes('Nothing needs your attention'), 'no all-good sentence');
    expect(t.includes('Firing alerts'), 'the firing alerts card still renders');
    // Retry while it still fails: the block stays.
    await retry().click();
    await page.waitForTimeout(1500);
    expect((await blocks().count()) === 1 && await healthBar().count() === 0, 'Retry that fails again keeps the block');
  });
  await retry().click();
  await healthBar().first().waitFor({ timeout: 30000 });
  expect((await page.getByTestId('overview-status').innerText()).trim().length > 0, 'the status line after Retry');
  expect((await blocks().count()) === 0, 'no error block after Retry');
});

await step('overview-alerts-fail-then-retry', async () => {
  await failing(alertsUrl, async () => {
    await page.goto(`${base}/`);
    await blocks().first().waitFor({ timeout: 30000 });
    const t = await text();
    expect(t.includes("Couldn't load firing alerts"), "says it couldn't load firing alerts");
    expect(!t.includes('Nothing firing') && !t.includes('No alerts are firing'), 'nothing said about alerts');
    await healthBar().first().waitFor({ timeout: 30000 });
  });
  await retry().click();
  await firingValue().waitFor({ timeout: 30000 });
  expect((await blocks().count()) === 0, 'the firing alerts after Retry');
});

await step('platform-summary-read-fails-then-retry', async () => {
  await failing(platformUrl, async () => {
    await page.goto(`${base}/`);
    await page.getByTestId('platform-summary').waitFor({ timeout: 30000 });
    await blocks().first().waitFor({ timeout: 30000 });
    expect((await blocks().first().innerText()).includes("Couldn't load platform status"), "says it couldn't load platform status");
    expect(await page.getByTestId('platform-summary-toggle').count() === 0, 'no "Hide details" with nothing to hide');
  });
  await retry().click();
  // While the read fails the title already says "Platform", so wait for the status itself (OK, degraded or failing), then for the block to go.
  await page.locator('#jc-psum-title', { hasText: /OK|degraded|failing/ }).waitFor({ timeout: 30000 });
  await blocks().first().waitFor({ state: 'detached', timeout: 10000 });
  expect((await blocks().count()) === 0, 'the platform status after Retry');
  // The Retry button went with the error: focus is on the summary's heading, not the page.
  await page.waitForFunction(() => document.activeElement?.id === 'jc-psum-title', null, { timeout: 5000 }).catch(() => {});
  expect(await page.evaluate(() => document.activeElement?.id) === 'jc-psum-title', 'focus after Retry is on the Platform heading');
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
