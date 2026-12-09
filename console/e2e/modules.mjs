// Core 2.0 M3 A through the browser: the menu is built from /api/v1/modules and the libraries compiled into the Console.
//   1. every menu link opens a page of its own, never the not-found page;
//   2. with /modules stubbed to [core], no Agents or Approvals link is left on the Overview, a service page or an alert page, and
//      their routes are not found, and so is /slos: it is no longer a core page.
//   node e2e/modules.mjs          (CONSOLE_DIST=dist/juice-console/browser node e2e/modules.mjs to try a build before deploying it)
// Needs the local stack and the demo traffic (e2e/demo-traffic.mjs) for a service page; an alert page is visited when an alert exists.
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { base, expect, finish, launch, shell, signIn, steps } from './lib.mjs';

const problems = [];
const browser = await launch();
const viewer = await signIn(browser, 'victor', problems);
const step = steps('modules', problems)(viewer);

const manifests = JSON.parse(readFileSync(fileURLToPath(new URL('../projects/juice-js/observability/src/lib/modules/builtin-manifests.json', import.meta.url)), 'utf8'));
const NOT_FOUND = /page (was )?not found|not found\s+your requested resource|\b404\b/i;   // the Console's not-found page: "Not found / Your requested resource could not be found"

const GROUPS = ['Alert notifications', 'Explore', 'Automation', 'Configure', 'Admin'];   // entries that open a group of their own
let page = viewer;
const entries = () => shell.navItems(page);
const escape = s => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
/** An entry by its label. The items have no href (the router link is on the item), so they're found by their text, after the icon's ligature. */
const entry = label => entries().filter({ hasText: new RegExp(`(^|\\s)${escape(label)}\\s*$`) }).first();
const visibleLabels = () => entries().evaluateAll((els, icons) => els.filter(e => e.getClientRects().length > 0).map(e => {
  const copy = e.cloneNode(true);
  copy.querySelectorAll(icons).forEach(i => i.remove());
  return copy.textContent.replace(/\s+/g, ' ').trim();
}).filter(Boolean), shell.decoration);

/** The labels of the side menu's entries (groups included), each group opened in turn. */
async function menuEntries() {
  await entries().first().waitFor({ timeout: 15000 });
  await page.waitForTimeout(500);
  const labels = new Set(await visibleLabels());
  for (const group of GROUPS) {
    if (!labels.has(group)) continue;
    await entry(group).click({ timeout: 3000 }).catch(() => undefined);
    await page.waitForTimeout(300);
    for (const l of await visibleLabels()) labels.add(l);
  }
  return [...labels];
}

/** Opens the entry named `label` from the Overview, opening the group that holds it, and says where it went. */
async function openEntry(label) {
  await page.goto(`${base}/`);
  await entries().first().waitFor({ timeout: 15000 });
  await page.waitForTimeout(400);
  for (const group of [null, ...GROUPS]) {
    if (group && (await entry(group).count())) { await entry(group).click({ timeout: 3000 }).catch(() => undefined); await page.waitForTimeout(300); }
    const item = entry(label);
    if (await item.count() && await item.isVisible()) { await item.click({ timeout: 5000 }); await page.waitForTimeout(500); return new URL(page.url()).pathname; }
  }
  throw new Error(`no menu entry "${label}" to open`);
}

const gone = ['/slos', '/agents', '/approvals'];
const linksTo = async paths => (await page.locator('a[href]').evaluateAll(links => links.map(a => a.getAttribute('href')))).filter(h => paths.some(p => h === p || h?.startsWith(`${p}/`)));

await step('menu-links', async () => {
  await page.goto(`${base}/`);
  const labels = await menuEntries();
  expect(labels.length >= 10, `the menu has ${labels.length} entries: ${labels.join(', ')}`);
  console.log(`  ${labels.length} menu entries: ${labels.join(', ')}`);
  const opened = new Map();
  for (const label of labels.filter(l => !GROUPS.includes(l))) {
    const path = await openEntry(label);
    const text = await page.locator('body').innerText();
    expect(!NOT_FOUND.test(text.slice(0, 600)) && (await page.locator('h1').count()) > 0, `"${label}" (${path}) shows no page of its own`);
    // Each entry goes to a page of its own, never the same one as another (Overview is the root).
    expect(label === 'Overview' ? path === '/' : path !== '/', `"${label}" went to ${path}`);
    // (victor, a viewer, is sent to the notification pages' no-access page by each of them.)
    expect(path.endsWith('/no-access') || !opened.has(path), `"${label}" and "${opened.get(path)}" both go to ${path}`);
    opened.set(path, label);
  }
  // Admin › Platform is for operators only (Overview 2.2): a viewer has no Admin group.
  expect(!labels.includes('Admin') && !labels.includes('Platform'), 'a viewer sees the Admin group');
});

await step('admin-platform', async () => {
  page = await signIn(browser, 'erin', problems);
  try {
    await page.goto(`${base}/`);
    const labels = await menuEntries();
    expect(labels.includes('Admin') && labels.includes('Platform'), `an operator's menu has no Admin › Platform: ${labels.join(', ')}`);
    expect(labels.indexOf('Admin') > labels.indexOf('Configure'), 'the Admin group comes after Configure');
    expect(await openEntry('Platform') === '/platform', 'Platform opens /platform');
    await page.locator('h1:has-text("Platform")').first().waitFor({ timeout: 15000 });
  } finally { page = viewer; }
});

await step('core-only', async () => {
  const core = { coreVersion: '2.0.0', items: manifests.items.filter(m => m.name === 'core').map(m => ({ ...m, version: '2.0.0', supportedCore: '[2.0.0]' })) };
  await page.route('**/api/v1/modules', route => route.fulfill({ json: core }));
  await page.goto(`${base}/`);
  const labels = await menuEntries();
  const absent = ['SLOs', 'Agents', 'Approvals', 'Automation'];
  expect(!labels.some(l => absent.includes(l)), `the menu still has ${labels.filter(l => absent.includes(l)).join(', ')}`);
  expect((await linksTo(gone)).length === 0, `the Overview still links to ${(await linksTo(gone)).join(', ')}`);

  await page.goto(`${base}/services`);
  const service = page.locator('a[href^="/services/"]').first();
  await service.waitFor({ timeout: 15000 });
  await service.click();
  await page.locator('h1').first().waitFor();
  await page.waitForTimeout(500);
  expect((await linksTo(gone)).length === 0, `a service page still links to ${(await linksTo(gone)).join(', ')}`);

  await page.goto(`${base}/alerts`);
  await page.waitForTimeout(800);
  const alert = page.locator('a[href^="/alerts/"]:not([href^="/alerts/notifications"])').first();
  if (await alert.count()) {
    await alert.click();
    await page.locator('h1').first().waitFor();
    await page.waitForTimeout(500);
    expect((await linksTo(gone)).length === 0, `an alert page still links to ${(await linksTo(gone)).join(', ')}`);
  } else console.log('  no alert to open: the alert page is covered by the Console specs');

  for (const path of gone) {
    await page.goto(`${base}${path}`);
    await page.waitForTimeout(500);
    expect(NOT_FOUND.test((await page.locator('body').innerText()).slice(0, 600)), `${path} should not be found when Agents and Approvals aren't installed, or at all for SLOs`);
  }
});

await browser.close();
finish(problems);
