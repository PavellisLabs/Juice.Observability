// UX2 slice R (alerts, incidents, silences, rules) through the browser, at 1440 and 390 px, as a viewer (victor), an operator (erin) and an admin (alice), in light and dark.
//   1. alert-evidence: the Alert page is titled with its rule's name and links to the rule; its Evidence has no camelCase label and no unformatted float, History has its four headers, no "(+n)" is left in the related reasons,
//      and the page has its second slot outlet right after "Around this alert".
//   2. status-colours: a severity badge is the same colour on Alerts, Alert, Incident, Incidents and Rules (per tone), and Rules shows the template by name.
//   3. incident-buttons: an incident in each state shows exactly one flat button, the verbs, and "Unassigned" once; a viewer sees the moves disabled and makes no write.
//   4. empty-states: Rules and Incidents with nothing in them (the list answered empty) say what to do, by role; emptyHeaders is empty on Rules and Silences.
//   5. rule-editor: Esc on a pristine form closes it and focus returns to the button that opened it; on a dirty form it asks (Keep editing keeps, Discard closes); the
//      durations read "2 min"; saving nothing changed leaves the rule's etag as it was; the form fits at 390 px.
//   6. rule-disable: Disable asks, a double click on the confirm is one PUT whose body is the rule's definition with only `enabled` changed and `If-Match` its etag; Enable asks
//      nothing; a rule changed in parallel answers 412 and the page says so, reloads and closes the confirm; a viewer sees both disabled with the admin reason and makes no write;
//      a rule from the rules file or the platform's has neither.
//   node e2e/ux2-alerts.mjs                 (BASE=http://localhost:5180 by default)
// Exits 0 with "skipped" when the stack (or deploy/local/.env) isn't there. There is no rule DELETE: it leaves one disabled `e2e-ux2-*` rule behind, and incidents resolved.
import { randomBytes } from 'node:crypto';
const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
let lib;
try { lib = await import('./lib.mjs'); } catch (e) { skip(`the local stack's deploy/local/.env can't be read (${e.code ?? e.message})`); }
const { launch, signIn, tokenFor, steps, expect, finish, base, keycloak, emptyHeaders } = lib;
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const REASON_ADMIN = 'Needs the admin role.';
const REASON_OPERATOR = 'Needs the operator or admin role.';
const run = randomBytes(3).toString('hex');
const problems = [];
// The refusals the journey causes on purpose: a 412 from the parallel edit, and the viewer's refused clicks (there are none sent).
const onError = e => { if (/http 412 \S*\/rules\//.test(e) || /Failed to load resource.*status of 412/.test(e)) return; problems.push(e); };
const step = steps('ux2-alerts', problems);

const tokens = {};
const api = async (user, method, path, body) => {
  tokens[user] ??= await tokenFor(user);
  const r = await fetch(`${base}/api/v1${path}`, { method, headers: { Authorization: `Bearer ${tokens[user]}`, 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await r.text();
  let json = null; try { json = JSON.parse(text); } catch { /* not JSON */ }
  return { status: r.status, body: json, text };
};
const tenant = (await api('alice', 'GET', '/tenants')).body.items[0].id;
const root = `/tenants/${tenant}`;

// ── Data: a firing alert, one incident per state, and an enabled rule that matches nothing (so it never fires).
const firing = (await api('erin', 'GET', `${root}/alerts?state=firing&limit=50`)).body.items;
expect(firing.length > 0, 'the demo has a firing alert');
const alert = firing.find(a => a.subjectType === 'service') ?? firing[0];
const incidents = {};
for (const [state, moves] of [['Open', []], ['Investigating', ['investigating']], ['Mitigated', ['investigating', 'mitigated']], ['Resolved', ['investigating', 'resolved']]]) {
  const made = (await api('erin', 'POST', `${root}/incidents`, { title: `ux2 ${state} ${run}`, alertIds: state === 'Open' ? [alert.id] : [] })).body;
  expect(made?.id, `the ${state} incident was opened`);
  for (const to of moves) {
    const r = await api('erin', 'POST', `${root}/incidents/${made.id}/transitions`, { to, comment: 'ux2 setup' });
    expect(r.status < 300, `moving the incident to ${to} answered ${r.status}: ${r.text.slice(0, 160)}`);
  }
  incidents[state] = made.id;
}
const ruleKey = `e2e-ux2-${run}`;
const ruleBody = { key: ruleKey, name: `E2E ux2 rule ${run}`, template: 'ErrorRate', severity: 'Warning', service: `ux2-none-${run}`, environment: '', host: '', threshold: 0.99, recoveryThreshold: 0.9, minimumSamples: 10,
  schedule: '00:01:00', window: '00:05:00', forDuration: '00:02:00', recoveryDuration: '00:02:00', cooldown: '00:10:00', enabled: true };
{
  const r = await api('alice', 'POST', `${root}/rules`, ruleBody);
  expect(r.status === 201 || r.status === 200, `creating the rule answered ${r.status}: ${r.text.slice(0, 200)}`);
}
const getRule = async () => (await api('alice', 'GET', `${root}/rules?limit=200`)).body.items.find(r => r.key === ruleKey);
const allRules = (await api('alice', 'GET', `${root}/rules?limit=200`)).body.items;

const browser = await launch();
/** The writes a page makes (POST, PUT, DELETE to the API), with their bodies and headers. */
const watchWrites = page => {
  const writes = [];
  page.on('request', r => { if (r.url().includes('/api/') && !['GET', 'HEAD', 'OPTIONS'].includes(r.method())) writes.push({ method: r.method(), url: new URL(r.url()).pathname, body: r.postData(), headers: r.headers() }); });
  return writes;
};
const setTheme = (page, dark) => page.evaluate(d => { document.body.classList.toggle('dark', d); document.documentElement.classList.toggle('dark', d); }, dark);
const text = async (page, selector) => (await page.locator(selector).first().innerText()).replace(/\s+/g, ' ').trim();

/** The computed colours of the first badge of each tone on the page, "tone → background | text". */
const toneStyles = page => page.evaluate(() => {
  const out = {};
  for (const el of document.querySelectorAll('jc-severity .jc-sev')) {
    const tone = [...el.classList].find(c => /^jc-sev-(critical|warning|info|none)$/.test(c));
    const cs = getComputedStyle(el);
    out[tone] ??= `${cs.backgroundColor} | ${cs.color}`;
  }
  return out;
});

try {
  const erin = await signIn(browser, 'erin', problems, onError);
  const alice = await signIn(browser, 'alice', problems, onError);
  const victor = await signIn(browser, 'victor', problems, onError);
  const es = step(erin, 'erin');
  const as = step(alice, 'alice');
  const vs = step(victor, 'victor');

  for (const [width, label] of [[1440, '1440'], [390, '390']]) {
    for (const dark of [false, true]) {
      const mode = `${label}-${dark ? 'dark' : 'light'}`;
      await erin.setViewportSize({ width, height: 1000 });

      // 1. alert-evidence
      await es(`${mode}-alert-evidence`, async () => {
        await erin.goto(`${base}/alerts/${alert.id}`);
        await erin.getByTestId('alert-evidence').waitFor({ timeout: 20000 });
        await erin.getByTestId('alert-related').waitFor({ timeout: 20000 });
        await setTheme(erin, dark);
        const ruleOfAlert = allRules.find(r => r.key === alert.rule);
        if (ruleOfAlert) {
          await erin.getByTestId('alert-rule').waitFor({ timeout: 20000 });   // the rules list is its own request: the title is the key until it is in
          expect((await text(erin, '[data-testid=alert-title]')) === ruleOfAlert.name, 'the alert page is titled with the rule name');
          expect((await erin.getByTestId('alert-rule').getAttribute('href'))?.includes('rule=' + encodeURIComponent(ruleOfAlert.key)), 'the rule name links to the rule');
        }
        const labels = await erin.locator('[data-testid=alert-evidence] th').allInnerTexts();
        expect(labels.length > 0, 'the evidence has rows');
        const camel = labels.filter(l => /[a-z][A-Z]/.test(l));
        expect(camel.length === 0, `evidence labels in camelCase: ${camel.join(', ')}`);
        const evidence = await text(erin, '[data-testid=alert-evidence]');
        expect(!/\d\.\d{4,}/.test(evidence), `an unformatted float in the evidence: ${evidence.match(/\S*\d\.\d{4,}\S*/)?.[0]}`);
        const history = await text(erin, '[data-testid=alert-history]');
        expect(!/\d\.\d{4,}/.test(history), `an unformatted float in the history: ${history.match(/\S*\d\.\d{4,}\S*/)?.[0]}`);
        const headers = await erin.locator('[data-testid=alert-history] th').allInnerTexts();
        expect(headers.join('|') === 'When|Change|Reason|Value', `the History headers are ${headers.join('|')}`);
        expect(!(await text(erin, '[data-testid=alert-related]')).includes('(+'), 'a "(+n)" is left in the related reasons');
        if (await erin.locator('[data-testid=alert-related] tbody tr td strong').count()) {
          const related = await erin.locator('[data-testid=alert-related] th').allInnerTexts();
          expect(related.includes("Why it's related"), `the related table has the header "Why it's related": ${related.join('|')}`);
        }
        const order = await erin.evaluate(() => {
          const related = document.querySelector('[data-testid=alert-related]');
          return { next: related?.nextElementSibling?.tagName.toLowerCase(), outlets: document.querySelectorAll('jc-module-slots').length };
        });
        expect(order.next === 'jc-module-slots' && order.outlets === 2, `the slot outlets: ${JSON.stringify(order)}`);
        expect(await erin.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1), 'the alert page scrolls sideways');
      });

      // 2. status-colours
      await es(`${mode}-severity-colours`, async () => {
        const seen = {};
        for (const [name, path, ready] of [['alerts', '/alerts?state=firing', 'jc-severity'], ['alert', `/alerts/${alert.id}`, 'jc-severity'], ['incident', `/incidents/${incidents.Open}`, 'jc-severity'],
          ['incidents', '/incidents', '[data-testid=incidents] jc-severity'], ['rules', '/rules', '[data-testid=rules] jc-severity']]) {
          await erin.goto(`${base}${path}`);
          await erin.locator(ready).first().waitFor({ timeout: 20000 });
          await setTheme(erin, dark);
          for (const [tone, style] of Object.entries(await toneStyles(erin))) (seen[tone] ??= {})[name] = style;
        }
        for (const [tone, pages] of Object.entries(seen)) {
          const styles = new Set(Object.values(pages));
          expect(styles.size === 1, `the ${tone} badge differs between pages: ${JSON.stringify(pages)}`);
        }
        expect(Object.keys(seen).length > 0, 'no severity badge was found');
        const old = await erin.locator('[data-testid=rules] .jc-health-unhealthy, [data-testid=rules] .jc-health-degraded').count();
        expect(old === 0, 'Rules still uses a health class for severity');
        await erin.goto(`${base}/rules`);
        const rowTemplate = await erin.locator('[data-testid=rules] tbody tr', { hasText: ruleKey }).first().locator('td').nth(1).innerText();
        expect(rowTemplate.trim() === 'Error rate', `the template column reads "${rowTemplate.trim()}"`);
      });

      // 3. incident-buttons
      for (const [state, next, expected] of [['Open', 'Start investigating', ['Start investigating', 'Mark mitigated', 'Mark resolved']], ['Investigating', 'Mark mitigated', ['Mark mitigated', 'Mark resolved']],
        ['Mitigated', 'Mark resolved', ['Start investigating', 'Mark resolved']], ['Resolved', 'Reopen', ['Reopen']]]) {
        await es(`${mode}-incident-${state}`, async () => {
          await erin.goto(`${base}/incidents/${incidents[state]}`);
          await erin.getByTestId('incident-state').waitFor({ timeout: 20000 });
          await setTheme(erin, dark);
          const flat = await erin.locator(`section.jc-card ${lib.shell.flatButton}:visible`).allInnerTexts();
          expect(flat.length === 1 && flat[0].trim() === next, `${state}: the flat buttons are [${flat.map(t => t.trim()).join(', ')}], want [${next}]`);
          const moves = (await erin.locator('[data-testid^=incident-move-]').allInnerTexts()).map(t => t.trim()).sort();
          expect(JSON.stringify(moves) === JSON.stringify([...expected].sort()), `${state}: the moves are [${moves.join(', ')}], want [${expected.join(', ')}]`);
          const body = await erin.locator('main, body').first().innerText();
          expect(body.split('Unassigned').length - 1 === 1, `"Unassigned" appears ${body.split('Unassigned').length - 1} times`);
        });
      }
    }
  }

  // 3b. a viewer sees the moves disabled and sends nothing
  {
    const writes = watchWrites(victor);
    await vs('incident-moves-disabled', async () => {
      await victor.setViewportSize({ width: 1440, height: 1000 });
      await victor.goto(`${base}/incidents/${incidents.Investigating}`);
      await victor.getByTestId('incident-state').waitFor({ timeout: 20000 });
      for (const id of ['incident-move-Mitigated', 'incident-move-Resolved']) {
        const b = victor.getByTestId(id);
        expect(await b.isDisabled(), `${id} is enabled for a viewer`);
        const why = await victor.locator(`#${await b.getAttribute('aria-describedby')}`).innerText();
        expect(why.includes(REASON_OPERATOR), `${id} says "${why}"`);
        await b.click({ force: true, timeout: 3000 }).catch(() => {});
      }
      expect(writes.length === 0, `a viewer's clicks made writes: ${writes.map(w => w.method + ' ' + w.url).join(', ')}`);
    });
  }

  // 4. empty-states: the list answers empty
  /** Makes the list GET at `suffix` answer empty; returns what takes it away. */
  const emptyList = async (page, suffix) => {
    const match = u => u.pathname.endsWith(suffix) && u.pathname.includes('/api/');
    const handler = route => route.request().method() === 'GET'
      ? route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ items: [], nextCursor: null }) }) : route.continue();
    await page.route(match, handler);
    return () => page.unroute(match, handler);
  };
  for (const [who, page, sentence, user] of [['admin', alice, 'No rules yet. New rule starts from a template.', 'alice'], ['viewer', victor, 'No rules yet. An admin creates rules.', 'victor']]) {
    await step(page, user)(`empty-rules-${who}`, async () => {
      const off = await emptyList(page, '/rules');
      try {
        await page.goto(`${base}/rules`);
        await page.getByTestId('rules-empty').waitFor({ timeout: 20000 });
        expect((await text(page, '[data-testid=rules-empty]')) === sentence, `the empty Rules says "${await text(page, '[data-testid=rules-empty]')}"`);
        expect((await emptyHeaders(page)).length === 0, `empty headers on Rules: ${(await emptyHeaders(page)).join(', ')}`);
      } finally { await off(); }
    });
  }
  await es('empty-incidents', async () => {
    const off = await emptyList(erin, '/incidents');
    try {
      await erin.goto(`${base}/incidents`);
      await erin.getByTestId('incidents-empty').waitFor({ timeout: 20000 });
      expect((await text(erin, '[data-testid=incidents-empty]')) === "No incidents. Open one from an alert's page (Open an incident).", `the empty Incidents says "${await text(erin, '[data-testid=incidents-empty]')}"`);
    } finally { await off(); }
  });
  await as('no-empty-headers', async () => {
    for (const path of ['/rules', '/silences']) {
      await alice.goto(`${base}${path}`);
      await alice.locator('table th').first().waitFor({ timeout: 20000 });
      const empty = await emptyHeaders(alice);
      expect(empty.length === 0, `${path}: empty headers ${empty.join(', ')}`);
    }
  });

  // 5. rule-editor
  const focusedTestid = page => page.evaluate(() => document.activeElement?.getAttribute('data-testid') ?? document.activeElement?.tagName);
  for (const [width, label] of [[1440, '1440'], [390, '390']]) {
    await alice.setViewportSize({ width, height: 1000 });
    await as(`${label}-editor-esc-pristine`, async () => {
      await alice.goto(`${base}/rules`);
      await alice.getByTestId('rule-new').waitFor({ timeout: 20000 });
      await alice.getByTestId('rule-new').click();
      await alice.getByTestId('rule-form').waitFor();
      await alice.keyboard.press('Escape');
      await alice.getByTestId('rule-form').waitFor({ state: 'detached', timeout: 5000 });
      expect(await focusedTestid(alice) === 'rule-new', `focus is on ${await focusedTestid(alice)}, want rule-new`);
    });
    await as(`${label}-editor-esc-dirty`, async () => {
      await alice.getByTestId(`rule-edit-${ruleKey}`).click();
      await alice.getByTestId('rule-form').waitFor();
      const name = alice.getByTestId('rule-form').locator('input[name=name]');
      await name.fill(`E2E ux2 typed ${run}`);
      await alice.keyboard.press('Escape');
      await alice.getByTestId('rule-cancel-confirm').waitFor({ timeout: 5000 });
      expect((await text(alice, '[data-testid=rule-form] .jc-confirm')).includes('Discard your changes?'), 'the question is not shown');
      await alice.keyboard.press('Escape');   // Esc again: keep editing
      await alice.getByTestId('rule-cancel-confirm').waitFor({ state: 'detached', timeout: 5000 });
      expect(await name.inputValue() === `E2E ux2 typed ${run}`, 'Keep editing lost the typed name');
      await alice.keyboard.press('Escape');
      await alice.getByTestId('rule-cancel-keep').click();
      expect(await name.inputValue() === `E2E ux2 typed ${run}`, 'the Keep editing button lost the typed name');
      await alice.keyboard.press('Escape');
      await alice.getByTestId('rule-cancel-confirm').click();
      await alice.getByTestId('rule-form').waitFor({ state: 'detached', timeout: 5000 });
      expect(await focusedTestid(alice) === `rule-edit-${ruleKey}`, `focus is on ${await focusedTestid(alice)}, want rule-edit-${ruleKey}`);
      expect((await getRule()).name === ruleBody.name, 'Discard saved the typed name');
    });
    await as(`${label}-editor-durations`, async () => {
      await alice.getByTestId(`rule-edit-${ruleKey}`).click();
      const form = alice.getByTestId('rule-form');
      await form.waitFor();
      const shown = async name => `${await form.locator(`input[name=${name}]`).inputValue()} ${await form.locator(`.jc-duration-field:has(input[name=${name}]) select`).inputValue()}`;
      expect(await shown('for') === '2 min', `Fire after shows "${await shown('for')}"`);
      expect(await shown('window') === '5 min', `Window shows "${await shown('window')}"`);
      expect(await shown('cooldown') === '10 min', `Cooldown shows "${await shown('cooldown')}"`);
      const fits = await alice.evaluate(() => {
        const inner = window.innerWidth;
        return [...document.querySelectorAll('[data-testid=rule-form] .jc-duration-field')].filter(e => { const r = e.getBoundingClientRect(); return r.left < -1 || r.right > inner + 1; }).length;
      });
      expect(fits === 0, `${fits} duration field(s) are off the screen at ${width} px`);
      expect(await alice.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1), `the editor scrolls sideways at ${width} px`);
      if (width === 1440) {
        const before = (await getRule()).etag;
        await alice.getByTestId('rule-save').click();
        await alice.getByTestId('rule-form').waitFor({ state: 'detached', timeout: 15000 });
        const after = (await getRule()).etag;
        expect(before === after, `saving nothing changed the definition hash: ${before} then ${after}`);
      } else await alice.keyboard.press('Escape');
    });
  }

  // 6. rule-disable
  await alice.setViewportSize({ width: 1440, height: 1000 });
  await as('disable-one-put-with-the-definition', async () => {
    const before = await getRule();
    const writes = watchWrites(alice);
    await alice.goto(`${base}/rules`);
    await alice.getByTestId(`rule-disable-${ruleKey}`).waitFor({ timeout: 20000 });
    await alice.getByTestId(`rule-disable-${ruleKey}`).click();
    expect(writes.length === 0, 'asking made a request');
    expect((await text(alice, '.jc-confirm')).includes(`Stop evaluating ${before.name}?`), `the question is "${await text(alice, '.jc-confirm')}"`);
    await alice.getByTestId(`rule-disable-${ruleKey}-confirm`).dblclick();
    await alice.getByTestId(`rule-enable-${ruleKey}`).waitFor({ timeout: 20000 });
    const puts = writes.filter(w => w.method === 'PUT');
    expect(puts.length === 1, `${puts.length} PUTs for a double click: ${writes.map(w => w.method + ' ' + w.url).join(', ')}`);
    expect(puts[0].url.endsWith(`/rules/${ruleKey}`), `PUT went to ${puts[0].url}`);
    expect(puts[0].headers['if-match'] === `"${before.etag}"`, `If-Match is ${puts[0].headers['if-match']}, want "${before.etag}"`);
    const sent = JSON.parse(puts[0].body);
    expect(sent.enabled === false, 'the body does not say enabled false');
    const want = { ...before.definition, enabled: false };
    for (const k of new Set([...Object.keys(want), ...Object.keys(sent)])) expect(JSON.stringify(sent[k]) === JSON.stringify(want[k]), `the body's ${k} is ${JSON.stringify(sent[k])}, the rule's is ${JSON.stringify(want[k])}`);
    expect((await getRule()).enabled === false, 'the API still has the rule enabled');
  });
  await as('enable-asks-nothing', async () => {
    const writes = watchWrites(alice);
    await alice.getByTestId(`rule-enable-${ruleKey}`).click();
    await alice.getByTestId(`rule-disable-${ruleKey}`).waitFor({ timeout: 20000 });
    expect(writes.filter(w => w.method === 'PUT').length === 1, `Enable sent ${writes.filter(w => w.method === 'PUT').length} PUTs`);
    expect(await alice.locator('.jc-confirm').count() === 0, 'Enable asked a question');
    expect((await getRule()).enabled === true, 'the API still has the rule disabled');
  });
  await as('disable-after-a-parallel-edit-is-412', async () => {
    await alice.goto(`${base}/rules`);
    await alice.getByTestId(`rule-disable-${ruleKey}`).waitFor({ timeout: 20000 });
    const current = await getRule();
    const edited = await api('alice', 'PUT', `${root}/rules/${ruleKey}`, { ...current.definition, name: `${current.name} (edited)` });   // another tab
    expect(edited.status < 300, `the parallel edit answered ${edited.status}: ${edited.text.slice(0, 160)}`);
    await alice.getByTestId(`rule-disable-${ruleKey}`).click();
    await alice.getByTestId(`rule-disable-${ruleKey}-confirm`).click();
    await alice.getByTestId('rule-action-error').waitFor({ timeout: 20000 });
    expect((await text(alice, '[data-testid=rule-action-error]')).includes('changed since you loaded it'), `the message is "${await text(alice, '[data-testid=rule-action-error]')}"`);
    await alice.getByTestId(`rule-disable-${ruleKey}`).waitFor({ timeout: 20000 });   // the confirm closed and the list reloaded
    expect(await alice.getByTestId(`rule-disable-${ruleKey}-confirm`).count() === 0, 'the confirm is still open');
    // The list is re-read after the refusal, and the row shows the server's current rule: wait for it (the read lands after the confirm has closed), up to 5 s.
    const row = alice.locator('[data-testid=rules] tbody tr', { hasText: ruleKey }).first();
    try { await alice.waitForFunction(k => [...document.querySelectorAll('[data-testid=rules] tbody tr')].some(tr => tr.textContent.includes(k) && tr.textContent.includes('(edited)')), ruleKey, { timeout: 5000 }); }
    catch { throw new Error(`the list was not reloaded: the row reads "${(await row.innerText()).replace(/s+/g, ' ')}"`); }
    expect((await getRule()).enabled === true, 'a refused Disable disabled the rule');
  });
  await as('config-and-platform-rules-have-none', async () => {
    const others = allRules.filter(r => r.managedBy !== 'api');
    if (!others.length) { console.log('note, skipped: the demo has no rule from the rules file or the platform'); return; }
    await alice.goto(`${base}/rules`);
    await alice.getByTestId(`rule-view-${others[0].key}`).waitFor({ timeout: 20000 });
    for (const r of others) {
      expect(await alice.getByTestId(`rule-disable-${r.key}`).count() === 0 && await alice.getByTestId(`rule-enable-${r.key}`).count() === 0, `${r.key} (${r.managedBy}) has a Disable or Enable`);
    }
  });
  {
    const writes = watchWrites(victor);
    await vs('viewer-disable-disabled', async () => {
      await victor.goto(`${base}/rules`);
      await victor.getByTestId(`rule-disable-${ruleKey}`).waitFor({ timeout: 20000 });
      const b = victor.getByTestId(`rule-disable-${ruleKey}`);
      expect(await b.isDisabled(), 'Disable is enabled for a viewer');
      const why = await victor.locator(`#${await b.getAttribute('aria-describedby')}`).innerText();
      expect(why.includes(REASON_ADMIN), `Disable says "${why}"`);
      await b.click({ force: true, timeout: 3000 }).catch(() => {});
      expect(writes.length === 0, `a viewer's click made writes: ${writes.map(w => w.method + ' ' + w.url).join(', ')}`);
      expect(await victor.getByTestId(`rule-disable-${ruleKey}-confirm`).count() === 0, 'a viewer opened the question');
    });
  }
} finally {
  // Leaves the rule disabled (rules are never deleted), and the incidents resolved.
  try {
    const r = (await api('alice', 'GET', `${root}/rules?limit=200`)).body.items.find(x => x.key === ruleKey);
    if (r?.enabled) await api('alice', 'PUT', `${root}/rules/${ruleKey}`, { ...r.definition, enabled: false });
  } catch { /* best effort */ }
  for (const state of ['Open', 'Investigating', 'Mitigated']) {
    try { await api('erin', 'POST', `${root}/incidents/${incidents[state]}/transitions`, { to: 'resolved', comment: 'e2e cleanup' }); } catch { /* best effort */ }
  }
  await browser.close();
}
finish(problems);
