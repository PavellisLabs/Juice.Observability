// RUM-0 C through the browser, on a stack with the rum profile (RUM=1 deploy/local/e2e/run-all.sh): the Browser entry is in the side menu,
// opens its overview, and the page raises no console error (no NG0201 from the lazy chunk).
//   node e2e/rum-smoke.mjs
import { base, expect, finish, launch, shell, signIn, steps } from './lib.mjs';

const problems = [];
const browser = await launch();
const page = await signIn(browser, 'erin', problems);
const step = steps('rum-smoke', problems)(page);

await step('menu-entry', async () => {
  await shell.navItems(page).first().waitFor({ timeout: 15000 });
  const entry = shell.navItems(page).filter({ hasText: /(^|\s)Browser\s*$/ }).first();
  await entry.waitFor({ timeout: 15000 });
  await entry.click();
  await page.waitForURL(/\/browser$/, { timeout: 10000 });
});

await step('empty-state', async () => {
  await page.waitForSelector('h1:has-text("Browser")', { timeout: 15000 });
  // The overview's table, empty (with how to start) or listing apps when another journey seeded some.
  await page.locator('[data-testid="browser-empty"], [data-testid="browser-app"]').first().waitFor({ timeout: 15000 });
  expect(await page.title() === 'Browser · Pavellis Observability', `title is "${await page.title()}"`);
});

await browser.close();
finish(problems);
