// Phase 2a through the browser (#198, #199): a baseline rule's normal range on the charts, the rules list and the alert page.
//   1. alice makes an ErrorRate rule on demo-shop/payments in the editor with Threshold from: Baseline (minimum history 1 day); the list says "Not computed yet".
//   2. A day of learned history is put in Postgres (below), and a LatencyP95 baseline rule that is still learning and was last computed 4 hours ago.
//   3. The service page: the Error rate chart says the latest value is above the normal range, and "Show as table" has a Normal range column;
//      the p95 chart says "Learning · 1 of 7 days". The rules list shows the error rule ready and the p95 rule Stale.
//   4. payments-2 fails every charge, so the error rule fires: its alert page shows the normal range with the change made 10 minutes before,
//      whose marker opens from the keyboard and closes with Escape, focus back on it.
//   node e2e/baselines-2a.mjs                 (BASE=http://localhost:5180 by default)
// A fresh stack can't learn a baseline in a journey's time (a day of 5-minute values), so step 2 writes what the baselines worker would have:
// the samples, the cursor (its hash is BaselineSettings.SourceHash) and the learned rows computed from those samples. A worker pass that runs
// in between recomputes the same rows from the same samples. Runs only against a stack of its own (run-all.sh); needs demo-traffic.mjs running (run-all.sh starts it) and Postgres by container name.
// There is no rule DELETE API: each run leaves two disabled `e2e-band-*` rules behind.
import { createHash, randomBytes } from 'node:crypto';
import { execFileSync } from 'node:child_process';
const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
if (!process.env.JUICE_STACK_DEPLOY) skip('JUICE_STACK_DEPLOY is not set: this journey writes baseline rows into Postgres, so it needs a stack of its own');
const { launch, signIn, tokenFor, steps, expect, finish, base, keycloak } = await import('./lib.mjs');
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const SERVICE = 'demo-shop/payments';
const ENV = 'production';
const SUBJECT = `service:${SERVICE}@${ENV}`;
const run = randomBytes(3).toString('hex');
const errKey = `e2e-band-err-${run}`;
const p95Key = `e2e-band-p95-${run}`;
const problems = [];
const step = steps('baselines-2a', problems);

const tokens = {};
const api = async (method, path, body) => {
  tokens.alice ??= await tokenFor('alice');
  const r = await fetch(`${base}/api/v1${path}`, { method, headers: { Authorization: `Bearer ${tokens.alice}`, 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await r.text();
  let json = null; try { json = JSON.parse(text); } catch { /* not JSON */ }
  return { status: r.status, body: json, text };
};
const waitFor = async (what, test, ms) => {
  for (const until = Date.now() + ms; ;) {
    const v = await test();
    if (v) return v;
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await new Promise(r => setTimeout(r, 5000));
  }
};
const psql = sql => execFileSync('docker', ['exec', '-i', process.env.POSTGRES_CONTAINER ?? `${process.env.COMPOSE_PROJECT_NAME}-postgres-1`,
  'psql', '-U', 'juice', '-d', 'juice_observability', '-tA', '-v', 'ON_ERROR_STOP=1', '-c', sql]).toString().trim();

const tenant = (await api('GET', '/tenants')).body.items[0].id;
const root = `/tenants/${tenant}`;
const ruleOf = async key => ((await api('GET', `${root}/rules?limit=200`)).body?.items ?? []).find(r => r.key === key) ?? null;
const service = await waitFor(`${SERVICE} discovered`, async () => ((await api('GET', `${root}/resources?type=service&limit=200`)).body?.items ?? []).find(r => r.key === SERVICE), 120000)
  .catch(() => skip(`${SERVICE} isn't discovered: start e2e/demo-traffic.mjs`));

/** BaselineSettings.SourceHash: SHA-256 of the definition's learning inputs, serialized as System.Text.Json writes the anonymous object, with the query mark of #383. */
const sourceHash = d => createHash('sha256').update(JSON.stringify({ Template: d.template, Service: d.service, Environment: d.environment, Host: d.host,
  Metric: d.metric ?? null, Window: d.window, MinimumSamples: d.minimumSamples })
  + (['ErrorRate', 'LatencyP95'].includes(d.template) ? '|messages counted once (#383)' : '')).digest('hex');

/** Writes a learned day (all of yesterday, UTC, and today so far) of a constant value, as the worker stores and computes it. */
const learn = (rule, value, computedAgo) => {
  const sampledTo = new Date(Math.floor(Date.now() / 300000) * 300000);
  const today = new Date(Date.UTC(sampledTo.getUTCFullYear(), sampledTo.getUTCMonth(), sampledTo.getUTCDate()));
  const yesterday = new Date(today - 86400000);
  const slotsToday = (sampledTo - today) / 300000;
  const day = filled => `'{${Array.from({ length: 288 }, (_, i) => (i < filled ? value : 'NaN')).join(',')}}'::double precision[]`;
  const [tenantId, ruleId] = psql(`SELECT tenant_id, id FROM rules WHERE key = '${rule.key}'`).split('|');
  const ids = `'${tenantId}', '${ruleId}'`;
  psql(`BEGIN;
    INSERT INTO rule_baseline_cursors (tenant_id, rule_id, source_hash, learning_from, sampled_to) VALUES (${ids}, '${sourceHash(rule.definition)}', '${yesterday.toISOString()}', '${sampledTo.toISOString()}')
      ON CONFLICT (tenant_id, rule_id) DO UPDATE SET source_hash = excluded.source_hash, learning_from = excluded.learning_from, sampled_to = excluded.sampled_to;
    DELETE FROM rule_baseline_samples WHERE rule_id = '${ruleId}';
    INSERT INTO rule_baseline_samples (tenant_id, rule_id, subject_key, day, values) VALUES
      (${ids}, '${SUBJECT}', '${yesterday.toISOString().slice(0, 10)}', ${day(288)}), (${ids}, '${SUBJECT}', '${today.toISOString().slice(0, 10)}', ${day(slotsToday)});
    DELETE FROM rule_baselines WHERE rule_id = '${ruleId}';
    INSERT INTO rule_baselines (tenant_id, rule_id, subject_key, bucket, centre, mad, count, learned_days, computed_at)
      VALUES (${ids}, '${SUBJECT}', -1, ${value}, 0, ${288 + slotsToday}, 1, now() - interval '${computedAgo}');
    COMMIT;`);
};
/** Last computed 4 hours ago: past the worker's 3 intervals (an hour each), so stale. */
const age = rule => psql(`UPDATE rule_baselines SET computed_at = now() - interval '4 hours' WHERE rule_id = (SELECT id FROM rules WHERE key = '${rule.key}')`);

const form = page => page.getByTestId('rule-form');
const chart = (page, title) => page.locator('jc-chart').filter({ hasText: title }).first();
const summary = async (page, title) => (await chart(page, title).locator('juice-chart-frame p').allTextContents()).join(' ');

const browser = await launch();
let errRule = null, p95Rule = null;
try {
  const alice = await signIn(browser, 'alice', problems);
  const s = step(alice);
  await s('editor-saves-a-baseline-rule', async () => {
    await alice.goto(`${base}/rules`);
    await alice.getByTestId('rule-new').click();
    await form(alice).waitFor();
    await form(alice).locator('input[name=key]').fill(errKey);
    await form(alice).locator('input[name=name]').fill(`E2E band ${run}`);
    await form(alice).getByTestId('rule-template').click();
    await alice.getByRole('option').filter({ hasText: /^\s*Error rate\s*$/ }).first().click();
    await form(alice).locator('input[name=service]').fill(SERVICE);
    await form(alice).locator('input[name=environment]').fill(ENV);
    await form(alice).getByTestId('rule-threshold-kind').getByText('Baseline', { exact: true }).click();
    await form(alice).getByTestId('rule-direction').waitFor();
    await form(alice).locator('input[name=minimumHistory]').fill('1');
    await form(alice).locator('.jc-duration-field:has(input[name=for]) select').selectOption('s');
    await form(alice).locator('input[name=for]').fill('0');
    const [saved] = await Promise.all([alice.waitForResponse(r => r.request().method() === 'POST' && r.url().endsWith('/rules')), alice.getByTestId('rule-save').click()]);
    expect(saved.status() === 201, `saving the baseline rule: ${saved.status()} ${(await saved.text()).slice(0, 400)}`);
    await alice.getByTestId(`rule-baseline-${errKey}`).filter({ hasText: 'Not computed yet' }).waitFor({ timeout: 15000 });
    errRule = await ruleOf(errKey);
    expect(errRule?.definition.thresholdSource?.provider === 'baseline', `the saved rule isn't a baseline rule: ${JSON.stringify(errRule?.definition.thresholdSource)}`);
  });
  await s('learned-history', async () => {
    const p95 = { name: `E2E band p95 ${run}`, template: 'LatencyP95', severity: 'Warning', service: SERVICE, environment: ENV, host: '', threshold: 1000,
      window: '00:05:00', minimumSamples: 10, thresholdSource: { provider: 'baseline', settings: { minimumHistory: 7 } } };
    const created = await api('POST', `${root}/rules`, { key: p95Key, ...p95 });
    expect(created.status === 201, `creating ${p95Key}: ${created.status} ${created.text.slice(0, 200)}`);
    p95Rule = await ruleOf(p95Key);
    learn(errRule, 0.002, '0 seconds');
    learn(p95Rule, 50, '4 hours');
    const bands = (await api('GET', `${root}/baselines?serviceId=${service.id}&environment=${ENV}&from=${new Date(Date.now() - 3600000).toISOString()}&to=${new Date().toISOString()}`)).body?.items ?? [];
    expect(bands.find(b => b.ruleKey === errKey)?.state === 'Ready', `the error rule's band isn't Ready (a wrong source hash hides it): ${JSON.stringify(bands.map(b => [b.ruleKey, b.state]))}`);
  });
  await s('service-charts-show-the-band', async () => {
    await alice.goto(`${base}/services/${service.id}?env=${ENV}&range=1h`);
    await waitFor('the error chart to compare with the normal range', async () => /above the normal range/.test(await summary(alice, 'Error rate')), 30000);
    await chart(alice, 'p95 latency').getByTestId('chart-band-state').filter({ hasText: 'Learning · 1 of 7 days' }).waitFor({ timeout: 15000 });
    const toggle = chart(alice, 'Error rate').getByTestId('chart-table-toggle');
    await toggle.click();
    await chart(alice, 'Error rate').locator('[data-testid="chart-table-toggle"][aria-expanded="true"]').waitFor({ timeout: 5000 });   // Show as table is expanded
    const table = alice.locator('jc-chart').filter({ hasText: 'Error rate' }).getByTestId('chart-table');
    await table.getByRole('columnheader', { name: 'Normal range' }).waitFor({ timeout: 5000 });
    // Its figures don't break across lines (#415).
    const wrapped = await table.locator('td[juiceNum]').evaluateAll(cells => cells.filter(c => getComputedStyle(c).whiteSpace !== 'nowrap').length);
    expect(wrapped === 0, `${wrapped} chart-table figures may wrap`);
  });
  await s('rules-list-ready-and-stale', async () => {
    age(p95Rule);   // a worker pass since step 2 would have refreshed it
    await alice.goto(`${base}/rules`);
    await alice.getByTestId(`rule-baseline-${errKey}`).filter({ hasText: 'Ready on 1 of 1 subject' }).waitFor({ timeout: 15000 });
    await alice.getByTestId(`rule-baseline-${p95Key}`).filter({ hasText: 'Stale' }).waitFor({ timeout: 5000 });
  });
  await s('alert-page-band-and-marker', async () => {
    const change = await api('POST', `${root}/changes`, { kind: 'Configuration', summary: `e2e band ${run}: pool size 20 → 40`, service: SERVICE, environment: ENV,
      occurredAt: new Date(Date.now() - 600000).toISOString(), externalKey: `e2e-band-${run}` });
    expect(change.status === 201 || change.status === 200, `reporting the change: ${change.status} ${change.text.slice(0, 200)}`);
    const alert = await waitFor(`a firing alert of ${errKey}`, async () =>
      ((await api('GET', `${root}/alerts?state=firing&limit=200`)).body?.items ?? []).find(a => a.rule === errKey), 4 * 60000);
    await alice.goto(`${base}/alerts/${alert.id}`);
    const section = alice.getByTestId('alert-baseline');
    await section.getByTestId('chart-marker').first().waitFor({ timeout: 30000 });
    await section.getByTestId('alert-changes-before').filter({ hasText: `e2e band ${run}` }).waitFor({ timeout: 5000 });
    const marker = section.getByTestId('chart-marker').last();
    await marker.focus();
    await alice.keyboard.press('Enter');
    const list = alice.locator('.jc-chart-glyph-list').filter({ hasText: `e2e band ${run}` });
    await list.waitFor({ timeout: 5000 });
    await alice.keyboard.press('Escape');
    await list.waitFor({ state: 'hidden', timeout: 5000 });
    expect(await marker.evaluate(el => el === document.activeElement), 'Escape did not return focus to the marker');
  });
} finally {
  for (const r of [errRule, p95Rule].filter(Boolean)) await api('PUT', `${root}/rules/${r.key}`, { ...r.definition, enabled: false }).catch(() => {});
  await browser.close();
}
finish(problems);
