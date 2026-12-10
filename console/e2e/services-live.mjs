// Live Services and service page (owner, 10 Dec), through the browser on a stack of its own: a service's health changes in Postgres while the page is open,
// and it shows the new state within one refresh (15 s), without a reload; a fixed time range is paused.
//   node e2e/services-live.mjs   (JUICE_STACK_DEPLOY and COMPOSE_PROJECT_NAME of the stack, as run-all.sh sets them)
import { execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';

const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
if (!process.env.JUICE_STACK_DEPLOY) skip('JUICE_STACK_DEPLOY is not set: this journey writes health into Postgres, so it needs a stack of its own');
const { launch, signIn, tokenFor, steps, expect, finish, base } = await import('./lib.mjs');

const psql = sql => execFileSync('docker', ['exec', '-i', process.env.POSTGRES_CONTAINER ?? `${process.env.COMPOSE_PROJECT_NAME}-postgres-1`,
  'psql', '-U', 'juice', '-d', 'juice_observability', '-tA', '-v', 'ON_ERROR_STOP=1', '-c', sql]).toString().trim();
const token = await tokenFor('alice');
const tenant = (await (await fetch(`${base}/api/v1/tenants`, { headers: { Authorization: `Bearer ${token}` } })).json()).items[0].id;
const name = `live-${randomBytes(3).toString('hex')}`;
const id = psql(`INSERT INTO services (id, tenant_id, namespace, name, first_seen, last_seen, signal_packs)
  VALUES (gen_random_uuid(), '${tenant}', 'e2e', '${name}', now() - interval '2 days', now() - interval '1 day', '{}') RETURNING id`).split('\n')[0];
psql(`INSERT INTO health_snapshots (id, tenant_id, subject_type, subject_id, state, since, evaluated_at, evidence_from, evidence_to, policy_version, reason_codes)
  VALUES (gen_random_uuid(), '${tenant}', 'Service', '${id}', 'Healthy', now(), now(), now() - interval '5 minutes', now(), 'e2e', '{}')`);

const problems = [];
const browser = await launch();
const page = await signIn(browser, 'alice', problems);
const step = steps('services-live', problems)(page);

// The evaluator judges this never-seen service Unknown every 30 s, overwriting what the journey writes. So the journey writes Critical
// just after one of its runs: the page's next read (within 15 s) comes well before the next run.
const evaluated = () => psql(`SELECT evaluated_at || policy_version FROM health_snapshots WHERE subject_id = '${id}'`);
async function followsTheStore(health, announcement) {
  await health.waitFor({ timeout: 15000 });
  const before = evaluated();
  for (const deadline = Date.now() + 45000; (evaluated() === before || evaluated().endsWith('e2e')) && Date.now() < deadline;) await page.waitForTimeout(250);
  await page.waitForTimeout(1000); // the page may be reading the evaluator's answer
  let reloaded = false;
  const onNav = f => { if (f === page.mainFrame()) reloaded = true; };
  page.on('framenavigated', onNav);
  psql(`UPDATE health_snapshots SET state = 'Critical', since = now(), evaluated_at = now(), policy_version = 'e2e' WHERE subject_id = '${id}'`);
  await health.filter({ hasText: 'Critical' }).waitFor({ timeout: 20000 });
  page.off('framenavigated', onNav);
  expect(!reloaded, 'the page reloaded to show the change');
  // The live region is written just after the row or card changes.
  const said = await announcement.filter({ hasText: `e2e/${name} is now Critical.` }).waitFor({ timeout: 2000 }).then(() => '', async () => (await announcement.textContent()).trim());
  expect(!said, `the live region says "${said}"`);
}

await step('state-changes-without-reload', async () => {
  await page.goto(`${base}/services`);
  await followsTheStore(page.locator('tbody tr', { hasText: `e2e/${name}` }).locator('jc-health').first(), page.locator('[data-testid="services-live"]'));
});

await step('service-page-changes-without-reload', async () => {
  await page.goto(`${base}/services/${id}`);
  await page.locator('[data-testid="service-live"]', { hasText: /^Live$/ }).waitFor({ timeout: 15000 });
  await followsTheStore(page.locator('.jc-health-card jc-health').first(), page.locator('[data-testid="service-live-change"]'));
});

await step('fixed-range-is-paused', async () => {
  const to = new Date(), from = new Date(to.getTime() - 3_600_000);
  await page.goto(`${base}/services/${id}?from=${from.toISOString()}&to=${to.toISOString()}`);
  await page.locator('[data-testid="service-live"]', { hasText: 'Paused · fixed time range' }).waitFor({ timeout: 15000 });
});
psql(`DELETE FROM health_snapshots WHERE subject_id = '${id}'; DELETE FROM services WHERE id = '${id}'`);
await browser.close();
finish(problems);
