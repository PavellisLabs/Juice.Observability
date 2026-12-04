// M56: acknowledge from the bell. With the embedded inbox on (deploy/local: Notifications:Inbox:Enabled=true, config.json "inbox": true), a firing
// alert becomes an inbox item for the operators and admins, and the item offers Acknowledge:
//   - a firing alert: erin's (operator) item offers Acknowledge and no type action, and clicking it acknowledges the alert through the Alert page's own path.
// The approval items (Approve and Reject on an action request) are the agents module's since core 2.0 M5 D2 (W-29): their bell journey is not covered here;
// the agents repository is to add it (a separate PR there).
// Needs the stack to run the merged release/2.0 (platform-api rebuilt); each run uses its own rule.
//
//   node e2e/inbox-bell.mjs        (CONSOLE_DIST=<ng build output>/browser to try a console build first; see e2e/lib.mjs)
import { launch, signIn, steps, expect, finish, base } from './lib.mjs';
import { fireAlert, must, platformPath, until } from './notifications-admin/lib.mjs';

const run = Date.now().toString(36);
const problems = [];
const browser = await launch();
const bell = page => page.locator('[data-testid="notification-bell"]');
const itemOf = (page, text) => page.locator('.inbox-item', { hasText: text });
const openBell = async page => {
  if (!await page.locator('.inbox').isVisible().catch(() => false)) await bell(page).click();
  await page.locator('.inbox').waitFor({ timeout: 10000 });
};

try {
  const step = steps('inbox-bell', problems);
  // Everyone signs in first: only people who have signed in are recorded with their roles, and so reached.
  const erin = await signIn(browser, 'erin', problems);
  await bell(erin).waitFor({ timeout: 15000 });

  // An operator acknowledges an alert from the bell.
  let alertId;
  await step(erin, 'erin')('fire-an-alert', async () => { alertId = await fireAlert(run); });
  await step(erin, 'erin')('acknowledge-from-the-bell', async () => {
    await erin.goto(`${base}/alerts`);
    await openBell(erin);
    const item = itemOf(erin, `E2E ${run}`).first();
    await item.waitFor({ timeout: 90000 });
    expect(await item.locator('.inbox-item-action:not(.inbox-item-acknowledge)').count() === 0, 'an alert item has no type actions');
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
  // Cleanup, whatever happened: the rule this run made stops (rules can't be deleted, only disabled).
  try {
    await must('alice', 'PUT', `${await platformPath('rules')}/e2e-${run}`, { name: `E2E ${run}`, template: 'ErrorRate', severity: 'Critical',
      service: `e2e-m48/svc-${run}`, threshold: 0.05, forDuration: '00:00:00', enabled: false }, { allow: [404] });
  } catch (e) {
    problems.push(`cleanup: ${e.message.split('\n')[0]}`);
  }
}
finish(problems);
