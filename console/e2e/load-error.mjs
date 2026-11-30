// UX audit (high): when the API fails, the Overview must not show six "0 services" tiles, "Nothing firing." or "Every evaluated service is healthy.".
// Each failed read shows "Couldn't load <thing>" with Retry in place of its panel; the panels whose reads worked render normally; Retry reads again.
// The failures are injected with page.route (500), the way the UX audit did. Services is checked too: its failure replaces "No services".
//   node e2e/load-error.mjs
// Needs the stack up. Screenshots land in e2e/shots/.
import { launch, signIn, steps, expect, finish, base } from './lib.mjs';

const problems = [];
const browser = await launch();
// The injected 500s are expected: they show up as console errors and HTTP answers >= 400 and aren't problems here.
const page = await signIn(browser, 'erin', problems, () => {});
const step = steps('load-error', problems)(page);

const isApi = (u, name) => u.pathname.startsWith('/api/') && u.pathname.endsWith(`/${name}`);
const problem = route => route.fulfill({ status: 500, contentType: 'application/problem+json', body: JSON.stringify({ title: 'Internal error', status: 500 }) });
const healthUrl = u => isApi(u, 'health');
const alertsUrl = u => isApi(u, 'alerts');
const blocks = () => page.locator('[data-testid="load-error"]');
const text = () => page.locator('body').innerText();

await step('overview-health-fails', async () => {
  await page.route(healthUrl, problem);
  await page.goto(`${base}/`);
  await blocks().first().waitFor({ timeout: 30000 });
  const t = await text();
  expect((await blocks().count()) === 1, 'one error block (the alerts panel read worked)');
  expect(t.includes("Couldn't load service health"), "says it couldn't load service health");
  expect(await page.locator('.jc-tile').count() === 0, 'no tiles');
  expect(!t.includes('0 services') && !t.includes('Every evaluated service is healthy'), 'no counts and no all-good sentence');
  expect(t.includes('Firing alerts'), 'the alerts panel still renders');
});

await step('overview-retry-recovers', async () => {
  await page.unroute(healthUrl, problem);
  await blocks().first().locator('[data-testid="load-error-retry"]').click();
  await page.locator('.jc-tile').first().waitFor({ timeout: 30000 });
  expect(await page.locator('.jc-tile').count() === 6, 'six tiles after Retry');
  expect((await blocks().count()) === 0, 'no error block after Retry');
});

await step('overview-alerts-fail', async () => {
  await page.route(alertsUrl, problem);
  await page.goto(`${base}/`);
  await blocks().first().waitFor({ timeout: 30000 });
  const t = await text();
  expect(t.includes("Couldn't load firing alerts"), "says it couldn't load firing alerts");
  expect(!t.includes('Nothing firing'), 'no "Nothing firing"');
  await page.locator('.jc-tile').first().waitFor({ timeout: 30000 });
  expect(await page.locator('.jc-tile').count() === 6, 'the service tiles still render');
  await page.unroute(alertsUrl, problem);
});

await step('services-fail', async () => {
  await page.route(healthUrl, problem);
  await page.goto(`${base}/services`);
  await blocks().first().waitFor({ timeout: 30000 });
  const t = await text();
  expect(t.includes("Couldn't load services"), "says it couldn't load services");
  expect(!t.includes('No services'), 'no empty row');
  await page.unroute(healthUrl, problem);
  await blocks().first().locator('[data-testid="load-error-retry"]').click();
  await page.locator('table.jc-table tbody tr').first().waitFor({ timeout: 30000 });
  expect((await blocks().count()) === 0, 'the list after Retry');
});

await browser.close();
finish(problems);
