// Overview 2.2 (board M, docs/overview.md) through the browser:
//   operator  the status line, the four numbers, the attention list, the 24-hour chart with its caption; the platform summary is collapsed,
//             "Show details" opens it in place, and "Open Platform page" goes to /platform. `/overview` answers 200.
//   viewer    no platform summary, and no request to /api/v1/platform/ at all.
//   node e2e/overview.mjs
// Needs the stack up (with the 2.2 API) and demo traffic. Screenshots land in e2e/shots/.
import { base, expect, finish, isHubTransportError, launch, shell, signIn, steps } from './lib.mjs';

const problems = [];
// The inbox hub's transport retries by itself (see platform.mjs): its noise is not what this journey checks; any other console error is.
const onError = e => { if (!isHubTransportError(e)) problems.push(e); };
const browser = await launch();
const step = steps('overview', problems);
const loaded = page => shell.loadingBar(page).waitFor({ state: 'detached', timeout: 20000 }).catch(() => {});

const operator = await signIn(browser, 'erin', problems, onError);
const op = step(operator, 'operator');

await op('page', async () => {
  const answer = operator.waitForResponse(r => /\/api\/v1\/tenants\/[^/]+\/overview(\?|$)/.test(r.url()), { timeout: 30000 });
  await operator.goto(`${base}/?env=production`);
  expect((await answer).status() === 200, `/overview answered ${(await answer).status()}`);
  await operator.getByTestId('overview-status').locator('h2').waitFor({ timeout: 30000 });
  await loaded(operator);
  const status = (await operator.getByTestId('overview-status').innerText()).trim();
  expect(/healthy|attention|stale|firing|No services/.test(status), `the status line reads as a sentence: ${status}`);
  for (const id of ['number-healthy', 'number-firing', 'number-incidents']) {
    const value = (await operator.locator(`[data-testid="${id}"] .jc-ov-value`).innerText()).trim();
    expect(/^\d/.test(value), `${id} shows a number (${value})`);
  }
  expect(await operator.locator('jc-overview-number').count() === 1, 'the fourth number is there');
  const attention = await operator.getByTestId('attention').innerText();
  expect(/The most urgent first|Nothing needs your attention/.test(attention), 'the attention list has its footer or its empty sentence');
  expect((await operator.getByTestId('overview-scope').innerText()).includes('production · updated'), 'the scope line names the environment');
});

await op('chart', async () => {
  await operator.getByTestId('chart-caption').waitFor({ timeout: 30000 });
  const caption = await operator.getByTestId('chart-caption').innerText();
  expect(/^(No alerts fired|\d+ alerts? fired)/.test(caption), `the caption: ${caption}`);
  expect(await operator.locator('[data-testid="alerts-chart"] [data-testid="load-error"]').count() === 0, 'no load error on the chart');
});

await op('platform summary', async () => {
  const box = operator.getByTestId('platform-summary');
  await box.waitFor({ timeout: 30000 });
  const toggle = operator.getByTestId('platform-summary-toggle');
  // Open by default (owner, 10 Dec): the rows show without a click.
  expect(await toggle.getAttribute('aria-expanded') === 'true', 'open by default');
  await operator.locator('#jc-psum-rows', { hasText: 'Health and rules engine' }).waitFor({ state: 'visible', timeout: 5000 });
  await toggle.click();
  // The click returns before Angular renders: wait on the state, not on the next read.
  await operator.locator('[data-testid="platform-summary-toggle"][aria-expanded="false"]').waitFor({ timeout: 5000 });
  expect(!(await operator.locator('#jc-psum-rows').isVisible()), 'Hide details hides the rows');
  await toggle.click();
  await operator.locator('[data-testid="platform-summary-toggle"][aria-expanded="true"]').waitFor({ timeout: 5000 });
  await operator.getByTestId('open-platform').click();
  await operator.waitForURL(u => new URL(u).pathname.endsWith('/platform'), { timeout: 15000 });
});

const viewer = await signIn(browser, 'victor', problems, onError);
const view = step(viewer, 'viewer');
await view('no platform summary', async () => {
  const platformCalls = [];
  viewer.on('request', r => { if (new URL(r.url()).pathname.startsWith('/api/v1/platform/')) platformCalls.push(r.url()); });
  await viewer.goto(`${base}/`);
  await viewer.getByTestId('overview-status').locator('h2').waitFor({ timeout: 30000 });
  await loaded(viewer);
  await viewer.waitForTimeout(2000);
  expect(await viewer.getByTestId('platform-summary').count() === 0, 'a viewer has no platform summary');
  expect(platformCalls.length === 0, `a viewer asked for ${platformCalls.join(', ')}`);
});

await browser.close();
finish(problems);
