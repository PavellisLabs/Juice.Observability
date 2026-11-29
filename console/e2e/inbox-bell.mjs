// M56: decide from the bell. With the embedded inbox on (deploy/local: Notifications:Inbox:Enabled=true, config.json "inbox": true), an action
// request that needs an admin becomes an inbox item for the admins, and an alert item offers Acknowledge to an operator:
//   - erin (operator) requests a Medium action: alice and adam (admins) each hold an approval item with Approve and Reject and no
//     Acknowledge; erin holds none;
//   - alice approves from the bell: the request's own record reads issued by alice, and adam's item turns resolved without a reload;
//   - a second request: alice rejects from the bell while adam's panel can't refresh (his item reads are held back), and adam's stale
//     Approve is refused, with the server's detail under that item and nowhere else;
//   - a firing alert: erin's item offers Acknowledge, and clicking it acknowledges the alert.
// Needs the stack to run the merged release/2.0 (platform-api rebuilt) with an enrolled agent; each run uses its own rule and requests.
//
//   node e2e/inbox-bell.mjs        (CONSOLE_DIST=<ng build output>/browser to try a console build first; see e2e/lib.mjs)
import { launch, signIn, steps, expect, finish, base } from './lib.mjs';
import { fireAlert, must, platformPath, until } from './notifications-admin/lib.mjs';

const run = Date.now().toString(36);
const hostname = process.env.JUICE_HOST_NAME ?? 'local-docker-host';
const problems = [];
const browser = await launch();
const bell = page => page.locator('juice-notification-bell button');
const itemOf = (page, text) => page.locator('.inbox-item', { hasText: text });
const openBell = async page => {
  if (!await page.locator('.inbox').isVisible().catch(() => false)) await bell(page).click();
  await page.locator('.inbox').waitFor({ timeout: 10000 });
};

/** erin asks to clean up old files on the agent's host (a real run, not a dry run: Medium risk, an admin must approve). */
async function request(erin, reason) {
  await erin.goto(`${base}/agents`);
  await erin.click(`[data-testid=agent-${hostname}]`);
  await erin.click('mat-select[name=action]');
  await erin.click('mat-option:has-text("Clean up old files")');
  await erin.waitForSelector('[data-testid=request-reason]', { timeout: 10000 });
  await erin.fill('[data-testid=request-reason]', reason);
  await erin.click('[data-testid=command-issue]');
  await erin.waitForSelector('[data-testid=command-issued] >> text=runs once approved', { timeout: 20000 });
}

const prefix = 'm56 bell ';

/**
 * This journey's own requests still waiting (from an earlier or interrupted run, by the reason's prefix): withdrawn by erin, so a new one isn't
 * refused as a duplicate. Another journey's waiting request for the same action is not ours to cancel: with `strict`, it fails the run
 * with its id, since it would make this run's own request a duplicate.
 */
async function withdrawPending({ strict = false } = {}) {
  const waiting = ((await must('erin', 'GET', await platformPath('action-requests?limit=100'))).items ?? []).filter(r => r.state === 'Pending' && r.requestedBy === 'erin');
  const own = waiting.filter(r => r.reason?.startsWith(prefix));
  for (const r of own) await must('erin', 'POST', await platformPath(`action-requests/${r.id}/cancellation`), {}, { allow: [409] });
  const others = waiting.filter(r => !r.reason?.startsWith(prefix) && r.action === 'files.cleanup');
  if (strict && others.length) {
    throw new Error(`erin has a waiting files.cleanup request of another journey (${others[0].id}, "${others[0].reason}"): decide or cancel it, it would make this run's request a duplicate`);
  }
  return own.length;
}

try {
  const withdrawn = await withdrawPending({ strict: true });
  if (withdrawn) console.log(`withdrew ${withdrawn} of this journey's waiting request(s) from earlier runs`);
  const step = steps('inbox-bell', problems);
  // Everyone signs in first: only people who have signed in are recorded with their roles, and so reached.
  const erin = await signIn(browser, 'erin', problems);
  const alice = await signIn(browser, 'alice', problems);
  // adam's stale Approve is refused on purpose, and only that: a 409 on /inbox/<id>/actions/approve (and the browser's console line for it),
  // only while the refusal step runs. Anything else on his page is a problem.
  let refusalExpected = false;
  const refused = [];
  const adam = await signIn(browser, 'adam', problems, e => {
    if (refusalExpected && /^adam http 409 \S*\/inbox\/[0-9a-f-]{36}\/actions\/approve$/.test(e)) return;
    if (refusalExpected && /^adam console: Failed to load resource: the server responded with a status of 409/.test(e)) return;
    problems.push(e);
  });
  adam.on('response', async r => {
    if (/\/inbox\/[0-9a-f-]{36}\/actions\/approve$/.test(r.url()) && r.request().method() === 'POST') {
      refused.push({ status: r.status(), body: await r.json().catch(() => null) });
    }
  });
  for (const page of [erin, alice, adam]) await bell(page).waitFor({ timeout: 15000 });

  // A: approve.
  const reasonA = `${prefix}approve ${run}`;
  await step(erin, 'erin')('request-a-medium-action', () => request(erin, reasonA));

  for (const [name, page] of [['alice', alice], ['adam', adam]]) {
    await step(page, name)('approval-item-with-approve-and-reject', async () => {
      await openBell(page);
      const item = itemOf(page, reasonA);
      await item.first().waitFor({ timeout: 60000 });
      const labels = await item.first().locator('.inbox-item-action').allTextContents();
      expect(labels.map(l => l.trim()).sort().join() === 'Approve,Reject', `${name}'s item offers Approve and Reject (got ${labels})`);
      expect(await item.first().locator('.inbox-item-acknowledge').count() === 0, `${name}'s approval item has no Acknowledge`);
    });
  }
  await step(erin, 'erin')('no-item-for-the-requester', async () => {
    await openBell(erin);
    expect(await itemOf(erin, reasonA).count() === 0, 'erin holds no approval item for her own request');
  });

  await step(alice, 'alice')('approves-from-the-bell', async () => {
    await itemOf(alice, reasonA).first().locator('.inbox-item-action', { hasText: 'Approve' }).click();
    await itemOf(alice, reasonA).first().locator('.inbox-item-chosen, .inbox-item-outcome').first().waitFor({ timeout: 20000 });
  });
  await step(adam, 'adam')('item-turns-resolved-live', async () => {
    const outcome = itemOf(adam, reasonA).first().locator('.inbox-item-outcome');
    await outcome.waitFor({ timeout: 30000 });
    expect((await outcome.textContent()).includes('Approved by alice'), `adam's item reads "Approved by alice" (got ${(await outcome.textContent()).trim()})`);
    expect(await itemOf(adam, reasonA).first().locator('.inbox-item-action').count() === 0, 'adam can no longer decide it');
  });
  await step(alice, 'alice')('request-is-issued-by-alice', async () => {
    // This request's own record, by its reason: the Approvals page's decided list shows no ids or reasons (only the minute asked), so a page
    // row couldn't be told from an earlier run's. The API's record is what the page lists.
    const asked = (await must('alice', 'GET', await platformPath('action-requests?limit=100'))).items.find(r => r.reason === reasonA);
    expect(asked && asked.state === 'Issued' && asked.decidedBy === 'alice', `the request is issued by alice (got ${asked?.state} by ${asked?.decidedBy})`);
    expect(asked.requestedBy === 'erin', 'asked by erin');
  });

  // B: alice rejects from the bell while adam's panel can't refresh: his stale Approve is refused under his item only.
  const reasonB = `${prefix}race ${run}`;
  await step(erin, 'erin')('request-another', () => request(erin, reasonB));
  await step(adam, 'adam')('stale-panel', async () => {
    await openBell(adam);
    await itemOf(adam, reasonB).first().waitFor({ timeout: 60000 });
    // Item reads are held back for 20 s: the hub tells adam, but his panel can't learn what changed.
    await adam.route(/\/me\/inbox\/[0-9a-f-]{36}$/, async route => { await new Promise(r => setTimeout(r, 20000)); await route.continue().catch(() => {}); });
  });
  await step(alice, 'alice')('rejects-from-the-bell', async () => {
    await openBell(alice);
    await itemOf(alice, reasonB).first().waitFor({ timeout: 60000 });
    await itemOf(alice, reasonB).first().locator('.inbox-item-action', { hasText: 'Reject' }).click();
    await itemOf(alice, reasonB).first().locator('.inbox-item-chosen, .inbox-item-outcome').first().waitFor({ timeout: 20000 });
  });
  await step(adam, 'adam')('refusal-under-that-item-only', async () => {
    const item = itemOf(adam, reasonB).first();
    refused.length = 0;
    const error = item.locator('.inbox-item-error');
    // The expected 409 is allowed only while the click is answered, whatever happens in it.
    refusalExpected = true;
    try {
      await item.locator('.inbox-item-action', { hasText: 'Approve' }).click();
      await error.waitFor({ timeout: 15000 });
      await until(async () => refused.length, n => n > 0, 10);
    } finally {
      refusalExpected = false;
    }
    // The server's own answer: already decided, not some other failure.
    expect(refused.length === 1, `adam's click posted once (${refused.length})`);
    expect(refused[0].status === 409 && refused[0].body?.code === 'correlation_closed',
      `the server answered 409 correlation_closed (got ${refused[0].status} ${JSON.stringify(refused[0].body)?.slice(0, 200)})`);
    expect((await error.textContent()).includes(refused[0].body.detail), 'the sentence under the item is the server\'s detail');
    expect(await adam.locator('.inbox-item-error').count() === 1, 'the refusal shows under one item only');
    expect(await adam.locator('.inbox-error').count() === 0, 'the list-level error is not shown');
    console.log(`refusal under adam's item: ${(await error.textContent()).trim()}`);
    await adam.unroute(/\/me\/inbox\/[0-9a-f-]{36}$/);
  });

  // C: an operator acknowledges an alert from the bell.
  let alertId;
  await step(erin, 'erin')('fire-an-alert', async () => { alertId = await fireAlert(run); });
  await step(erin, 'erin')('acknowledge-from-the-bell', async () => {
    await erin.goto(`${base}/agents`);
    await openBell(erin);
    const item = itemOf(erin, `E2E ${run}`).first();
    await item.waitFor({ timeout: 90000 });
    expect(await item.locator('.inbox-item-action:not(.inbox-item-acknowledge)').count() === 0, 'an alert item has no type actions (Approve, Reject)');
    await item.locator('.inbox-item-acknowledge').click();
    // The alert as the list reads it (the rule's alerts): acknowledged by erin, through the same path as the Alert page.
    const mine = async () => ((await must('alice', 'GET', await platformPath(`alerts?rule=e2e-${run}`))).items ?? []).find(a => a.id === alertId);
    const alert = await until(mine, a => a?.acknowledgedBy, 30);
    expect(alert?.acknowledgedBy === 'erin', `the alert is acknowledged by erin (by ${alert?.acknowledgedBy})`);
    await item.locator('.inbox-item-acknowledge').waitFor({ state: 'detached', timeout: 15000 });
  });

} catch (e) {
  problems.push(e.message.split('\n')[0]);
} finally {
  await browser.close();
  // Cleanup, whatever happened: the rule this run made stops (rules can't be deleted, only disabled), and erin's requests still waiting are
  // withdrawn so the next run's request isn't refused as a duplicate.
  try {
    await must('alice', 'PUT', `${await platformPath('rules')}/e2e-${run}`, { name: `E2E ${run}`, template: 'ErrorRate', severity: 'Critical',
      service: `e2e-m48/svc-${run}`, threshold: 0.05, forDuration: '00:00:00', enabled: false }, { allow: [404] });
    await withdrawPending();
  } catch (e) {
    problems.push(`cleanup: ${e.message.split('\n')[0]}`);
  }
}
finish(problems);
