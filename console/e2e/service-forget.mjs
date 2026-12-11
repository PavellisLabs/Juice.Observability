// Forget service (owner, 10 Dec), through the browser on a stack of its own: a service silent for 8 days (seeded in Postgres) is forgotten by an admin after
// the confirm, and the Services list says so; a service seen just now can't be (disabled, with the reason); an operator sees no forget action.
//   node e2e/service-forget.mjs   (JUICE_STACK_DEPLOY and COMPOSE_PROJECT_NAME of the stack, as run-all.sh sets them)
import { execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';

const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
if (!process.env.JUICE_STACK_DEPLOY) skip('JUICE_STACK_DEPLOY is not set: this journey writes a service into Postgres, so it needs a stack of its own');
const { launch, signIn, tokenFor, steps, expect, finish, base } = await import('./lib.mjs');
const layoutCheck = readFileSync(createRequire(import.meta.url).resolve('@juice-js/layout/testing/layout-check.mjs'), 'utf8').replace(/^export /gm, '');

const psql = sql => execFileSync('docker', ['exec', '-i', process.env.POSTGRES_CONTAINER ?? `${process.env.COMPOSE_PROJECT_NAME}-postgres-1`,
  'psql', '-U', 'juice', '-d', 'juice_observability', '-tA', '-v', 'ON_ERROR_STOP=1', '-c', sql]).toString().trim();
const token = await tokenFor('alice');
const tenant = (await (await fetch(`${base}/api/v1/tenants`, { headers: { Authorization: `Bearer ${token}` } })).json()).items[0].id;
const run = randomBytes(3).toString('hex');
const seed = (name, days) => psql(`INSERT INTO services (id, tenant_id, namespace, name, first_seen, last_seen, signal_packs)
  VALUES (gen_random_uuid(), '${tenant}', 'e2e', '${name}', now() - interval '30 days', now() - interval '${days} days', '{}') RETURNING id`).split('\n')[0];
const quiet = seed(`quiet-${run}`, 8);
const recent = seed(`recent-${run}`, 0);

const problems = [];
const browser = await launch();

const admin = await signIn(browser, 'alice', problems);
const step = steps('service-forget', problems)(admin);
const testid = (page, id) => page.locator(`[data-testid="${id}"]`);

await step('recent-is-disabled', async () => {
  await admin.goto(`${base}/services/${recent}`);
  await testid(admin, 'service-forget-why').waitFor({ timeout: 15000 });
  expect(await testid(admin, 'service-forget').isDisabled(), 'Forget service is enabled for a service seen just now');
});

await step('quiet-is-forgotten', async () => {
  await admin.goto(`${base}/services/${quiet}`);
  await testid(admin, 'service-forget').click();
  const area = testid(admin, 'service-forget-area');
  await area.getByText('can\'t be undone').waitFor({ timeout: 5000 });
  // Escape cancels the question; asked again, it goes ahead.
  await admin.keyboard.press('Escape');
  await testid(admin, 'service-forget-confirm').waitFor({ state: 'detached', timeout: 5000 });
  await testid(admin, 'service-forget').click();
  await testid(admin, 'service-forget-confirm').click();
  await admin.waitForURL(u => new URL(u).pathname.endsWith('/services'), { timeout: 15000 });
  const note = (await testid(admin, 'services-forgot').textContent()).trim();
  expect(note === `Forgot e2e/quiet-${run}.`, `the note reads "${note}"`);
  // Dismiss reads in the note's own colour (the accent fails contrast on a dark note).
  const [noteColor, dismissColor] = await Promise.all(['services-forgot', 'services-forgot-dismiss'].map(id => testid(admin, id).evaluate(e => getComputedStyle(e).color)));
  expect(noteColor === dismissColor, `Dismiss is ${dismissColor} on a note in ${noteColor}`);
  await testid(admin, 'services-forgot-dismiss').click();
  // Dismiss hides the note and drops it from the address.
  await testid(admin, 'services-forgot').waitFor({ state: 'detached', timeout: 5000 });
  await admin.waitForURL(u => !new URL(u).searchParams.has('forgot'), { timeout: 5000 });
  expect(psql(`SELECT count(*) FROM services WHERE id = '${quiet}'`) === '0', 'the service row is still there');
});


// On a phone the Services and Rules tables scroll in named regions, not in an unnamed box of their own (#429).
await step('lists-scroll-in-named-regions', async () => {
  const size = admin.viewportSize();
  await admin.setViewportSize({ width: 390, height: 844 });
  for (const path of ['/services', '/rules']) {
    await admin.goto(`${base}${path}`);
    await admin.locator('juice-table-scroll table tbody tr').first().waitFor({ timeout: 15000 });
    const found = await admin.evaluate(`${layoutCheck}\nlayoutViolations(document)`);
    expect(!found.length, `${path} at 390 px: layout ${JSON.stringify(found).slice(0, 300)}`);
  }
  await admin.setViewportSize(size);
});
const operator = await signIn(browser, 'erin', problems);
await steps('service-forget', problems)(operator)('operator-has-no-forget', async () => {
  await operator.goto(`${base}/services/${recent}`);
  await operator.locator('h1', { hasText: `e2e/recent-${run}` }).waitFor({ timeout: 15000 });
  expect(await testid(operator, 'service-forget-area').count() === 0, 'an operator sees the forget action');
});

psql(`DELETE FROM services WHERE id = '${recent}'`);
await browser.close();
finish(problems);
