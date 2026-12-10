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
// Quiet for a day, so the evaluator leaves its snapshot to this journey.
const id = psql(`INSERT INTO services (id, tenant_id, namespace, name, first_seen, last_seen, signal_packs)
  VALUES (gen_random_uuid(), '${tenant}', 'e2e', '${name}', now() - interval '2 days', now() - interval '1 day', '{}') RETURNING id`).split('\n')[0];
psql(`INSERT INTO health_snapshots (id, tenant_id, subject_type, subject_id, state, since, evaluated_at, evidence_from, evidence_to, policy_version, reason_codes)
  VALUES (gen_random_uuid(), '${tenant}', 'Service', '${id}', 'Healthy', now(), now(), now() - interval '5 minutes', now(), 'e2e', '{}')`);

const problems = [];
const browser = await launch();
const page = await signIn(browser, 'alice', problems);
const step = steps('services-live', problems)(page);
const row = page.locator('tbody tr', { hasText: `e2e/${name}` });

await step('state-changes-without-reload', async () => {
  await page.goto(`${base}/services`);
  await row.locator('jc-health', { hasText: 'Healthy' }).waitFor({ timeout: 15000 });
  let reloaded = false;
  page.on('framenavigated', f => { if (f === page.mainFrame()) reloaded = true; });
  psql(`UPDATE health_snapshots SET state = 'Critical', since = now(), evaluated_at = now() WHERE subject_id = '${id}'`);
  await row.locator('jc-health', { hasText: 'Critical' }).waitFor({ timeout: 25000 });
  expect(!reloaded, 'the page reloaded to show the change');
  const said = (await page.locator('[data-testid="services-live"]').textContent()).trim();
  expect(said === `e2e/${name} is now Critical.`, `the live region says "${said}"`);
});

await step('service-page-changes-without-reload', async () => {
  await page.goto(`${base}/services/${id}`);
  const card = page.locator('.jc-health-card jc-health');
  await card.filter({ hasText: 'Critical' }).waitFor({ timeout: 15000 });
  expect((await page.locator('[data-testid="service-live"]').textContent()).trim() === 'Live', 'the page doesn\'t say it is live');
  let reloaded = false;
  page.on('framenavigated', f => { if (f === page.mainFrame()) reloaded = true; });
  psql(`UPDATE health_snapshots SET state = 'Healthy', since = now(), evaluated_at = now() WHERE subject_id = '${id}'`);
  await card.filter({ hasText: 'Healthy' }).waitFor({ timeout: 25000 });
  expect(!reloaded, 'the page reloaded to show the change');
  const said = (await page.locator('[data-testid="service-live-change"]').textContent()).trim();
  expect(said === `e2e/${name} is now Healthy.`, `the live region says "${said}"`);
});

await step('fixed-range-is-paused', async () => {
  const to = new Date(), from = new Date(to.getTime() - 3_600_000);
  await page.goto(`${base}/services/${id}?from=${from.toISOString()}&to=${to.toISOString()}`);
  await page.locator('[data-testid="service-live"]', { hasText: 'Paused · fixed time range' }).waitFor({ timeout: 15000 });
});

psql(`DELETE FROM health_snapshots WHERE subject_id = '${id}'; DELETE FROM services WHERE id = '${id}'`);
await browser.close();
finish(problems);
