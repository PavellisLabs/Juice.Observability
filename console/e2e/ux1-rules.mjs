// UX1 slice D (rule numbers) through the browser.
//   1. alice (admin) makes two disabled rules through the API (an ErrorRate 0.05/0.02 and a LatencyP95 1000/800 ms, both waiting 2 minutes). The Rules table shows
//      "5 %" / "2 %", "1.00 s" / "800 ms" and "2 m 00 s", never the raw 0.05; and the editor shows a readout beside each seconds field that follows what is typed.
//   2. victor (viewer) sees New rule disabled, with "Needs the admin role." linked by aria-describedby, and clicking it sends no write.
//   node e2e/ux1-rules.mjs                 (BASE=http://localhost:5180 by default)
// There is no rule DELETE API: each run leaves two disabled `e2e-ux1-*` rules behind. Exits 0 with "skipped" when the stack isn't there.
import { randomBytes } from 'node:crypto';
const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
let lib;
try { lib = await import('./lib.mjs'); } catch (e) { skip(`the local stack's deploy/local/.env can't be read (${e.code ?? e.message})`); }
const { launch, signIn, tokenFor, steps, expect, finish, base, keycloak } = lib;
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const run = randomBytes(3).toString('hex');
const errKey = `e2e-ux1-err-${run}`;
const latKey = `e2e-ux1-lat-${run}`;
const problems = [];
const step = steps('ux1-rules', problems);

const tokens = {};
const api = async (user, method, path, body) => {
  tokens[user] ??= await tokenFor(user);
  const r = await fetch(`${base}/api/v1${path}`, { method, headers: { Authorization: `Bearer ${tokens[user]}`, 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await r.text();
  return { status: r.status, text };
};
const tenant = JSON.parse((await api('alice', 'GET', '/tenants')).text).items[0].id;
const rules = `/tenants/${tenant}/rules`;
const definition = { severity: 'Warning', service: '', environment: '', host: '', minimumSamples: 10, schedule: '00:01:00', window: '00:05:00', forDuration: '00:02:00', recoveryDuration: '00:02:00', cooldown: '00:10:00', enabled: false };
for (const body of [
  { ...definition, key: errKey, name: `E2E error rate ${run}`, template: 'ErrorRate', threshold: 0.05, recoveryThreshold: 0.02 },
  { ...definition, key: latKey, name: `E2E latency ${run}`, template: 'LatencyP95', threshold: 1000, recoveryThreshold: 800 },
]) {
  const r = await api('alice', 'POST', rules, body);
  expect(r.status === 201 || r.status === 200, `creating ${body.key} answered ${r.status}: ${r.text.slice(0, 200)}`);
}

const browser = await launch();
/** The cells of the rule's row: Rule, Template, Severity, Threshold, Recovery, Wait, Open alerts, Last evaluation. */
const row = async (page, key) => {
  const tr = page.locator('[data-testid=rules] tbody tr', { hasText: key });
  await tr.first().waitFor({ timeout: 15000 });
  return (await tr.first().locator('td').allTextContents()).map(t => t.replace(/\s+/g, ' ').trim());
};

const alice = await signIn(browser, 'alice', problems);
{
  const s = step(alice, 'alice');
  await s('numbers-with-units', async () => {
    await alice.goto(`${base}/rules`);
    await alice.getByTestId('rules').waitFor({ timeout: 15000 });
    const e = await row(alice, errKey);
    expect(e[3] === '5 %' && e[4] === '2 %', `ErrorRate 0.05/0.02 shows as ${e[3]} / ${e[4]}`);
    expect(e[5] === '2 m 00 s', `a wait of 00:02:00 shows as ${e[5]}`);
    const l = await row(alice, latKey);
    expect(l[3] === '1.00 s' && l[4] === '800 ms', `LatencyP95 1000/800 shows as ${l[3]} / ${l[4]}`);
    // No raw TimeSpan or fraction is left in any rule's numbers.
    const raw = await alice.locator('[data-testid=rules] tbody tr').evaluateAll(trs => trs.map(tr => [...tr.querySelectorAll('td')].slice(3, 6).map(td => td.textContent.trim()).join(' | ')).filter(t => /\d\d:\d\d:\d\d|^0\.\d+ /.test(t)));
    expect(raw.length === 0, `a rule shows a raw number or TimeSpan: ${raw.join('; ')}`);
  });
  await s('new-rule-enabled', async () => {
    const b = alice.getByTestId('rule-new');
    expect(await b.isEnabled(), 'New rule is disabled for an admin');
    expect(await alice.getByTestId('needs-role').count() === 0, 'an admin sees a role reason');
  });
  await s('seconds-readout', async () => {
    await alice.getByTestId(`rule-edit-${errKey}`).click();
    const form = alice.getByTestId('rule-form');
    await form.waitFor();
    // A readout follows the field after the next render, not at the keystroke: each check waits (3 s) for the text instead of reading it once.
    const readout = async (testid, want, what) => {
      try { await alice.waitForFunction(([id, text]) => document.querySelector(`[data-testid="${id}"]`)?.textContent?.trim() === text, [testid, want], { timeout: 3000 }); }
      catch { throw new Error(`${what}: ${JSON.stringify((await alice.getByTestId(testid).textContent()).trim())}, want ${JSON.stringify(want)}`); }
    };
    await readout('rule-readout-for', '2 m 00 s', 'the Fire after readout');
    await readout('rule-readout-window', '5 m 00 s', 'the Window readout');
    await form.locator('.jc-duration-field:has(input[name=window]) select').selectOption('s');   // Window is "5 min"; 90 seconds is typed with the unit s
    await form.locator('input[name=window]').fill('90');
    await readout('rule-readout-window', '1 m 30 s', 'the Window readout does not follow what is typed');
    await form.locator('input[name=window]').fill('');   // empty: no readout, and nothing throws
    await readout('rule-readout-window', '', 'an empty Window has a readout');
  });
}

const victor = await signIn(browser, 'victor', problems);
{
  const s = step(victor, 'victor');
  const writes = [];
  victor.on('request', r => { if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method()) && r.url().includes('/api/')) writes.push(`${r.method()} ${r.url()}`); });
  await s('new-rule-disabled-with-reason', async () => {
    await victor.goto(`${base}/rules`);
    await victor.getByTestId('rules').waitFor({ timeout: 15000 });
    const b = victor.getByTestId('rule-new');
    await b.waitFor({ timeout: 15000 });
    expect(await b.isDisabled(), 'a viewer has New rule enabled');
    const why = victor.locator('[data-testid="needs-role"]#rule-new-needs');   // the row's Silence… has its own (#163)
    expect((await why.textContent()).includes('Needs the admin role.'), 'the reason does not name the admin role');
    expect((await b.getAttribute('aria-describedby')) === (await why.getAttribute('id')), 'aria-describedby does not point at the reason');
    await b.click({ force: true, timeout: 3000 }).catch(() => undefined);
    expect(await victor.getByTestId('rule-form').count() === 0, 'clicking a disabled New rule opened the form');
    expect(writes.length === 0, `a viewer's clicks sent writes: ${writes.join(', ')}`);
  });
  await s('numbers-at-390', async () => {
    await victor.setViewportSize({ width: 390, height: 844 });
    await victor.goto(`${base}/rules`);
    await victor.getByTestId('rule-new').waitFor({ timeout: 15000 });
    const box = await victor.getByTestId('rule-new').boundingBox();
    expect(box && box.x >= 0 && box.x + box.width <= 390 + 1, `New rule is off the screen at 390 px: ${JSON.stringify(box)}`);
  });
}

await browser.close();
finish(problems);
