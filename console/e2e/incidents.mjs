// Hardening H1 (W-30): the incident assignee and the Timeline through the browser.
//   1. erin (operator) opens an incident (the API), opens its page, assigns it to herself ("Assign to me"): her name shows as text, the event line says so.
//   2. Incidents: the Assignee column shows her, "Mine" lists the incident, and a second one nobody has is not in "Mine".
//   3. Timeline: the incident's opened and assigned entries are there and link to the incident.
//   4. victor (viewer): the incident page reads, the assignment is refused (403) and the people list too.
//   5. erin resolves the incident: the page offers no assignment, and the API answers 409.
//   node e2e/incidents.mjs                 (BASE=http://localhost:5180 by default)
// Exits 0 with "skipped" when the stack (or deploy/local/.env) isn't there. Leaves two resolved incidents behind (incidents are never deleted).
import { randomBytes } from 'node:crypto';
const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
let lib;
try { lib = await import('./lib.mjs'); } catch (e) { skip(`the local stack's deploy/local/.env can't be read (${e.code ?? e.message})`); }
const { launch, signIn, tokenFor, steps, expect, finish, base, keycloak } = lib;
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const run = randomBytes(3).toString('hex');
const title = `e2e assignee ${run}`;
const other = `e2e unassigned ${run}`;
const hostile = `e2e <b>bold</b> ${run}`;
const problems = [];
const expected = [];   // refusals the journey causes on purpose (the viewer's), so they aren't problems
const onError = e => { if (/http 40[39] \S*\/incidents/.test(e) || /Failed to load resource.*status of 40[39]/.test(e)) expected.push(e); else problems.push(e); };
const step = steps('incidents', problems);

const tokens = {};
const api = async (user, method, path, body) => {
  tokens[user] ??= await tokenFor(user);
  const r = await fetch(`${base}/api/v1${path}`, { method, headers: { Authorization: `Bearer ${tokens[user]}`, 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await r.text();
  let json = null; try { json = JSON.parse(text); } catch { /* not JSON */ }
  return { status: r.status, body: json, text };
};
const tenant = (await api('erin', 'GET', '/tenants')).body.items[0].id;
const root = `/tenants/${tenant}/incidents`;
const open = async t => (await api('erin', 'POST', root, { title: t })).body;
const mine = await open(title);
const unassigned = await open(other);
const hostileIncident = await open(hostile);
expect(mine?.id && unassigned?.id && hostileIncident?.id, 'the incidents were opened');

const browser = await launch();
try {
  const erin = await signIn(browser, 'erin', problems, onError);
  const as = step(erin, 'erin');

  await as('assign-to-me', async () => {
    await erin.goto(`${base}/incidents/${mine.id}`);
    await erin.locator('[data-testid=incident-assignee]').waitFor({ timeout: 20000 });
    expect((await erin.locator('[data-testid=incident-assignee-name]').innerText()).includes('Unassigned'), 'nobody is assigned yet');
    await erin.click('[data-testid=incident-assign-me]');
    await erin.locator('[data-testid=incident-assignee-name]').filter({ hasText: 'erin' }).waitFor({ timeout: 20000 });
    await erin.locator('[data-testid=incident-events]').getByText('Assigned to erin').waitFor({ timeout: 20000 });
    const detail = (await api('erin', 'GET', `${root}/${mine.id}`)).body;
    expect(detail.incident.assignee?.name === 'erin', `the API says erin is the assignee: ${JSON.stringify(detail.incident.assignee)}`);
  });
  await as('hostile-title-is-text', async () => {
    await erin.goto(`${base}/incidents/${hostileIncident.id}`);
    await erin.locator('[data-testid=incident-assignee]').waitFor({ timeout: 20000 });
    expect(await erin.locator('h1 b').count() === 0, 'a title with markup is shown as text');
  });
  await as('list-and-mine', async () => {
    await erin.goto(`${base}/incidents`);
    await erin.locator('[data-testid=incidents]').getByText(title).waitFor({ timeout: 20000 });
    const row = erin.locator('[data-testid=incidents] tr', { hasText: title });
    expect((await row.locator('[data-testid=incident-assignee-cell]').innerText()).includes('erin'), 'the Assignee column shows her');
    await erin.locator('[data-testid=incidents-mine] input').click();
    await erin.locator('[data-testid=incidents]').getByText(title).waitFor({ timeout: 20000 });
    await erin.waitForFunction(other => !document.querySelector('[data-testid=incidents]')?.textContent?.includes(other), other, { timeout: 20000 });
  });
  await as('timeline', async () => {
    await erin.goto(`${base}/timeline`);
    await erin.locator('[data-testid=timeline]').waitFor({ timeout: 20000 });
    const links = erin.locator('[data-testid=timeline-incident]', { hasText: title });
    await links.first().waitFor({ timeout: 20000 });
    expect(await links.count() >= 2, 'the opened and the assigned entries of the incident');
    await links.first().click();
    await erin.waitForURL(new RegExp(`incidents/${mine.id}`), { timeout: 20000 });
  });

  const victor = await signIn(browser, 'victor', problems, onError);
  const vs = step(victor, 'victor');
  // The side menu follows the roles of the configured role claim (notifications-admin's menu guard): a viewer has no notifications
  // entry (each would land on "No access here"), an operator has them.
  const menuText = async page => {
    await page.goto(`${base}/`);
    await page.locator('mat-sidenav mat-list-item').first().waitFor({ timeout: 15000 });
    await page.waitForTimeout(800);
    return page.locator('mat-sidenav').first().innerText();
  };
  await vs('menu-has-no-notifications', async () => {
    const menu = await menuText(victor);
    expect(menu.includes('Overview'), `victor's menu is shown (${menu.slice(0, 60).replace(/\s+/g, ' ')})`);
    expect(!menu.includes('Alert notifications'), 'a viewer has no notifications entry in the menu');
  });
  await as('menu-has-notifications', async () => {
    expect((await menuText(erin)).includes('Alert notifications'), 'an operator has the notifications entry in the menu');
  });
  await vs('read-only', async () => {
    await victor.goto(`${base}/incidents/${mine.id}`);
    await victor.locator('[data-testid=incident-assignee-name]').filter({ hasText: 'erin' }).waitFor({ timeout: 20000 });
    const refused = await api('victor', 'PUT', `${root}/${unassigned.id}/assignee`, { subject: 'me' });
    expect(refused.status === 403, `a viewer's assignment is refused: ${refused.status}`);
    const people = await api('victor', 'GET', `${root}/assignees`);
    expect(people.status === 403, `a viewer's people list is refused: ${people.status}`);
    expect((await api('victor', 'GET', `${root}/${unassigned.id}`)).body.incident.assignee == null, 'nothing was assigned');
    // UX1: the assign form is not hidden from a viewer: its buttons are disabled and say which role they need.
    await victor.goto(`${base}/incidents/${unassigned.id}`);
    await victor.locator('[data-testid=incident-assign-me]').waitFor({ timeout: 20000 });
    expect(await victor.locator('[data-testid=incident-assign-me]').isDisabled(), 'a viewer sees "Assign to me" disabled');
    expect(await victor.locator('[data-testid=incident-assign]').isDisabled(), 'a viewer sees "Assign" disabled');
    expect((await victor.locator('[data-testid=needs-role]').first().innerText()).includes('Needs the operator or admin role.'), 'and the role it needs');
  });

  await as('resolved-is-not-assigned', async () => {
    const done = await api('erin', 'POST', `${root}/${mine.id}/transitions`, { to: 'resolved', comment: 'e2e done' });
    expect(done.status === 200, `resolved: ${done.status}`);
    await erin.goto(`${base}/incidents/${mine.id}`);
    await erin.locator('[data-testid=incident-assignee-name]').waitFor({ timeout: 20000 });
    expect(await erin.locator('[data-testid=incident-assign-me]').count() === 0, 'a resolved incident offers no assignment');
    const refused = await api('erin', 'PUT', `${root}/${mine.id}/assignee`, { subject: null });
    expect(refused.status === 409, `assigning a resolved incident: ${refused.status}`);
  });
} finally {
  // Incidents can't be deleted: leave none open.
  for (const i of [unassigned, hostileIncident]) {
    try { await api('erin', 'POST', `${root}/${i.id}/transitions`, { to: 'resolved', comment: 'e2e cleanup' }); } catch { /* best effort */ }
  }
  await browser.close();
}
if (expected.length) console.log(`expected refusals: ${expected.length}`);
finish(problems);
