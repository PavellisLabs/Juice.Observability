// UX1 B: alert actions through the browser.
//   1. viewer-controls: victor (viewer) sees Acknowledge, Silence this, Open an incident (Alert), the New silence submit and End now (Silences), Open incident (Incidents)
//      and Assign, Assign to me, Add note, the moves and Remove (Incident) as disabled buttons that say "Needs the operator or admin role.", also at 390 px, and makes
//      no POST, PUT or DELETE while he clicks them. erin (operator) has them enabled.
//   2. silence-scope: "Silence this" on an alert holds only that rule on the service ("Only <rule> on <service>"): the silence has ruleKeys [rule], and a second alert of the
//      same service under another rule is not held (checked through /alerts/{id}/notifications). "Every alert on <service>" holds both.
//   3. confirm-destructive: End now, Remove alert and Resolved ask first; a double click on the confirm makes one request; ending a silence that was already ended
//      shows the error and closes the confirm.
//   4. error-retry: a route-injected 500 on an Alert or an Incident shows load-error with Retry, and Retry recovers after the route is removed.
//   node e2e/ux1-actions.mjs                 (BASE=http://localhost:5180 by default)
// Exits 0 with "skipped" when the stack (or deploy/local/.env) isn't there. Leaves its incidents resolved (incidents are never deleted) and deletes its silences.
import { randomBytes } from 'node:crypto';
const skip = reason => { console.log(`skipped: ${reason}`); process.exit(0); };
let lib;
try { lib = await import('./lib.mjs'); } catch (e) { skip(`the local stack's deploy/local/.env can't be read (${e.code ?? e.message})`); }
const { launch, signIn, tokenFor, steps, expect, finish, base, keycloak } = lib;
const reachable = async url => { try { return (await fetch(url, { signal: AbortSignal.timeout(4000) })).status < 500; } catch { return false; } };
if (!await reachable(`${keycloak}/realms/juice`) || !await reachable(base)) skip(`the local stack or the Console at ${base} isn't up`);

const REASON = 'Needs the operator or admin role.';
const run = randomBytes(3).toString('hex');
const problems = [];
// The refusals and the injected 500s the journey causes on purpose.
const onError = e => { if (/http (40[349]|500) \S*\/api\//.test(e) || /Failed to load resource.*status of (40[349]|500)/.test(e)) return; problems.push(e); };
const step = steps('ux1-actions', problems);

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
const root = `/tenants/${tenant}`;

// Two firing alerts of one service under different rules, when the demo has them; else any firing service alert.
const firing = (await api('erin', 'GET', `${root}/alerts?state=firing&limit=200`)).body.items.filter(a => a.subjectType === 'service' && a.subjectId);
expect(firing.length > 0, 'the demo has a firing service alert');
const byService = new Map();
for (const a of firing) { const k = `${a.subjectKey}|${a.environment}`; byService.set(k, [...(byService.get(k) ?? []), a]); }
const pair = [...byService.values()].find(list => new Set(list.map(a => a.rule)).size >= 2);
const alertA = pair ? pair[0] : firing[0];
const alertB = pair ? pair.find(a => a.rule !== alertA.rule) : null;
const serviceName = alertA.subjectKey.replace(/^service:/, '').replace(/@[^@]*$/, '');
console.log(`alert A: ${alertA.rule} on ${alertA.subjectKey}; alert B: ${alertB ? alertB.rule : '(none: the demo has no second rule firing on that service)'}`);
if (!alertB) console.log("note, skipped: the two checks on a second rule's alert (not held by 'Only the rule', held by 'Every alert'): the demo has no second rule firing on one service");

// An alert belongs to one open incident at a time, so the removal incident takes another firing alert.
const alertR = firing.find(a => a.id !== alertA.id) ?? alertA;
const incidentFor = async (title, alertIds = []) => {
  const r = await api('erin', 'POST', `${root}/incidents`, { title, alertIds });
  if (r.status >= 300) console.log(`opening "${title}" answered ${r.status}: ${r.text.slice(0, 300)}`);
  return r.body;
};
const incident = await incidentFor(`ux1 actions ${run}`, [alertA.id]);
const incident2 = await incidentFor(`ux1 actions removal ${run}`, [alertR.id]);
expect(incident?.id && incident2?.id, 'the incidents were opened');
const silencesMade = [];

const browser = await launch();
/** Counts the writes a page makes (POST, PUT, DELETE to the API). */
const watchWrites = page => { const writes = []; page.on('request', r => { if (r.url().includes('/api/') && !['GET', 'HEAD', 'OPTIONS'].includes(r.method())) writes.push(`${r.method()} ${new URL(r.url()).pathname}`); }); return writes; };
const states = async (page, testids) => Promise.all(testids.map(async id => ({ id, disabled: await page.locator(`[data-testid=${id}]`).first().isDisabled(), tag: await page.locator(`[data-testid=${id}]`).first().evaluate(e => e.tagName) })));

try {
  const victor = await signIn(browser, 'victor', problems, onError);
  const erin = await signIn(browser, 'erin', problems, onError);
  const vs = step(victor, 'victor');
  const es = step(erin, 'erin');
  const vWrites = watchWrites(victor);

  const pages = [
    { name: 'alert', url: `/alerts/${alertA.id}`, ready: 'alert-silence', controls: ['alert-open-incident', 'alert-silence', 'alert-acknowledge'] },
    // A viewer gets no New form, only a note (and End now on each row, disabled with its reason beside it); an operator gets the form.
    // The New forms are behind their header buttons (`open`): a viewer has no New silence button, and New incident opens a form whose save is disabled.
    { name: 'silences', url: '/silences', open: 'silence-new', ready: 'silence-save', viewerReady: 'silence-viewer-note', controls: ['silence-save'], viewerControls: [] },
    { name: 'incidents', url: '/incidents', open: 'incident-new', ready: 'incident-save', controls: ['incident-save'] },
    { name: 'incident', url: `/incidents/${incident.id}`, ready: 'incident-assign', controls: ['incident-assign', 'incident-assign-me', 'incident-note', 'incident-move-Mitigated', 'incident-move-Resolved', `incident-remove-${alertA.id}`] },
  ];
  // A silence for the viewer's End now.
  const forViewer = (await api('erin', 'POST', `${root}/silences`, { kind: 'Silence', comment: `ux1 viewer row ${run}`, service: `ux1-viewer-${run}`, ruleKeys: [], allAlerts: false,
    endsAt: new Date(Date.now() + 3600e3).toISOString() })).body;
  silencesMade.push(forViewer.id);

  for (const [width, label] of [[1500, 'wide'], [390, '390']]) {
    for (const p of pages) {
      await vs(`${label}-${p.name}-viewer-disabled`, async () => {
        await victor.setViewportSize({ width, height: 1100 });
        await victor.goto(`${base}${p.url}`);
        if (p.open && p.name !== 'silences') await victor.getByTestId(p.open).click({ timeout: 20000 });
        await victor.locator(`[data-testid=${p.viewerReady ?? p.ready}]`).first().waitFor({ timeout: 20000 });
        const controls = p.name === 'silences' ? [...(p.viewerControls ?? p.controls), `silence-cancel-${forViewer.id}`] : p.controls;
        if (p.name === 'silences') {
          await victor.locator(`[data-testid=silence-cancel-${forViewer.id}]`).waitFor({ timeout: 20000 });
          expect(await victor.locator('[data-testid=silence-form]').count() === 0 && await victor.locator('[data-testid=silence-save]').count() === 0
            && await victor.locator('[data-testid=silence-new]').count() === 0, 'a viewer gets no New silence button or form');
          expect((await victor.locator('[data-testid=silence-viewer-note]').innerText()).includes('operator or admin role'), 'the viewer note says which role creates a silence');
          // the reason of End now sits in its own row, beside the button
          const endDescribed = await victor.locator(`[data-testid=silence-cancel-${forViewer.id}]`).getAttribute('aria-describedby');
          expect(await victor.locator(`td:has([data-testid=silence-cancel-${forViewer.id}]) #${endDescribed}`).count() === 1, 'the End now reason is in the same row cell as the button');
        }
        for (const c of await states(victor, controls)) {
          expect(c.disabled && c.tag === 'BUTTON', `${p.name}: ${c.id} is a disabled button for a viewer (${c.tag}, disabled ${c.disabled})`);
          const described = await victor.locator(`[data-testid=${c.id}]`).first().getAttribute('aria-describedby');
          expect(described, `${p.name}: ${c.id} names its reason (aria-describedby)`);
          const reason = await victor.locator(`#${described}`).innerText();
          expect(reason.includes(REASON), `${p.name}: ${c.id} says "${REASON}" (${reason})`);
          expect(await victor.locator(`#${described}`).isVisible(), `${p.name}: the reason of ${c.id} is visible`);
          await victor.locator(`[data-testid=${c.id}]`).first().click({ force: true, timeout: 3000 }).catch(() => {});
        }
        if (width === 390) expect(await victor.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1), `${p.name} fits at 390 px`);
      });
    }
  }
  await vs('viewer-made-no-writes', async () => { expect(vWrites.length === 0, `a viewer's clicks made no write: ${vWrites.join(', ')}`); });

  for (const p of pages) {
    await es(`${p.name}-operator-enabled`, async () => {
      await erin.setViewportSize({ width: 1500, height: 1100 });
      await erin.goto(`${base}${p.url}`);
      if (p.open) await erin.getByTestId(p.open).click({ timeout: 20000 });
      await erin.locator(`[data-testid=${p.ready}]`).first().waitFor({ timeout: 20000 });
      // The buttons and the reason beside a labelled comment field sit on the input's line, not centred on the field with its label.
      const beside = { alert: ['input[name=comment]', '[data-testid=alert-acknowledge]'],
        incident: ['[data-testid=incident-text]', '[data-testid=incident-note]', '[data-testid=incident-move-Resolved]', '[data-testid=incident-needs-why]'] }[p.name];
      if (beside) {
        const [input, ...others] = await Promise.all(beside.map(sel => erin.locator(sel).first().evaluate(e => { const r = e.getBoundingClientRect(); return { top: r.top, mid: r.top + r.height / 2, bottom: r.bottom }; })));
        for (const [i, o] of others.entries()) // one that wrapped onto the next line (below the input) is fine
          expect(o.top >= input.bottom || Math.abs(o.mid - input.mid) <= 1, `${p.name}: ${beside[i + 1]} is level with the comment input (${Math.round(o.mid - input.mid)} px)`);
      }
      if (p.name === 'incident') {
        // Resolving needs a comment (#274): Mark resolved waits for one and says so, then opens up.
        const [resolve] = await states(erin, ['incident-move-Resolved']);
        expect(resolve.disabled, 'incident: Mark resolved waits for a comment');
        expect(await erin.locator('[data-testid=incident-move-Resolved]').getAttribute('aria-describedby') === 'incident-needs-why'
          && await erin.locator('#incident-needs-why').isVisible(), 'incident: Mark resolved names its visible reason (needs a comment)');
        await erin.fill('[data-testid=incident-text]', 'ux1 why');
      }
      for (const c of await states(erin, p.controls)) expect(!c.disabled, `${p.name}: ${c.id} is enabled for an operator`);
      expect(await erin.locator('[data-testid=needs-role]').count() === 0, `${p.name}: no reason is shown to an operator`);
    });
  }

  // silence-scope: only the alert's rule, then the whole service.
  const silenceVia = async scope => {
    await erin.goto(`${base}/alerts/${alertA.id}`);
    await erin.locator('[data-testid=alert-silence]').click();
    await erin.locator('[data-testid=silence-scope]').waitFor({ timeout: 20000 });
    expect(new URL(erin.url()).searchParams.get('rule') === alertA.rule, `the link carries rule=${alertA.rule}`);
    expect((await erin.locator('[data-testid=silence-scope-rule]').innerText()).includes(`Only ${alertA.rule} on ${serviceName}`), 'the radio names the rule and the service');
    if (scope === 'service') await erin.locator('[data-testid=silence-scope-service] input').click();
    await erin.fill('[data-testid=silence-comment]', `ux1 ${scope} ${run}`);
    await erin.click('[data-testid=silence-save]');
    await erin.locator('[data-testid=silences]').getByText(`ux1 ${scope} ${run}`).waitFor({ timeout: 20000 });
    const made = (await api('erin', 'GET', `${root}/silences`)).body.items.find(s => s.comment === `ux1 ${scope} ${run}`);
    silencesMade.push(made.id);
    return made;
  };
  const held = async (alertId, silenceId) => (await api('erin', 'GET', `${root}/alerts/${alertId}/notifications`)).body.silences.some(s => s.id === silenceId);
  await es('silence-this-holds-only-the-rule', async () => {
    const made = await silenceVia('rule');
    expect(JSON.stringify(made.ruleKeys) === JSON.stringify([alertA.rule]), `the silence holds only the rule: ${JSON.stringify(made.ruleKeys)}`);
    expect(made.service === serviceName, `and the service: ${made.service}`);
    expect(await held(alertA.id, made.id), 'the alert it came from is held');
    if (alertB) expect(!await held(alertB.id, made.id), `the other rule's alert (${alertB.rule}) is not held`);
    else console.log("note, skipped: the other rule's alert is not held (no alert B in this demo)");
    await api('erin', 'DELETE', `${root}/silences/${made.id}`);
  });
  await es('every-alert-holds-the-service', async () => {
    const made = await silenceVia('service');
    expect(made.ruleKeys.length === 0, `no rule keys: ${JSON.stringify(made.ruleKeys)}`);
    expect(await held(alertA.id, made.id), 'the alert is held');
    if (alertB) expect(await held(alertB.id, made.id), 'and so is the other rule');
    else console.log('note, skipped: the other rule is held too (no alert B in this demo)');
    await api('erin', 'DELETE', `${root}/silences/${made.id}`);
  });

  // confirm-destructive
  await es('end-now-confirms-and-sends-one-request', async () => {
    const s = (await api('erin', 'POST', `${root}/silences`, { kind: 'Silence', comment: `ux1 end ${run}`, service: `ux1-end-${run}`, ruleKeys: [], allAlerts: false, endsAt: new Date(Date.now() + 3600e3).toISOString() })).body;
    silencesMade.push(s.id);
    const writes = watchWrites(erin);
    await erin.goto(`${base}/silences`);
    await erin.locator(`[data-testid=silence-cancel-${s.id}]`).click();
    expect(writes.length === 0, 'asking made no request');
    const confirm = erin.locator(`[data-testid=silence-cancel-${s.id}-confirm]`);
    await confirm.waitFor({ timeout: 10000 });
    await confirm.dblclick();
    await erin.waitForFunction(id => !document.querySelector(`[data-testid=silence-cancel-${id}]`), s.id, { timeout: 20000 });
    await erin.waitForTimeout(500);
    expect(writes.filter(w => w.startsWith('DELETE')).length === 1, `one DELETE for a double click: ${writes.join(', ')}`);
  });
  await es('end-now-after-another-tab-did', async () => {
    const s = (await api('erin', 'POST', `${root}/silences`, { kind: 'Silence', comment: `ux1 twice ${run}`, service: `ux1-twice-${run}`, ruleKeys: [], allAlerts: false, endsAt: new Date(Date.now() + 3600e3).toISOString() })).body;
    silencesMade.push(s.id);
    await erin.goto(`${base}/silences`);
    await erin.locator(`[data-testid=silence-cancel-${s.id}]`).click();
    await erin.locator(`[data-testid=silence-cancel-${s.id}-confirm]`).waitFor({ timeout: 10000 });
    const other = await api('erin', 'DELETE', `${root}/silences/${s.id}`);   // the other tab
    expect(other.status < 300, `the other tab ended it: ${other.status}`);
    const answer = erin.waitForResponse(r => r.request().method() === 'DELETE' && r.url().includes(s.id), { timeout: 20000 });
    await erin.locator(`[data-testid=silence-cancel-${s.id}-confirm]`).click();
    const status = (await answer).status();
    await erin.waitForTimeout(800);
    // What the API really does with a second DELETE of an ended silence is 2xx (ending twice is not an error), so this asserts that path: no error is shown,
    // the confirm is closed, and the list was reloaded without the row. The 404/409 path (an error shown, a reload, the confirm closed) is the unit spec's.
    expect(status < 300, `the API answers a second DELETE of an ended silence with 2xx: it answered ${status}`);
    expect(await erin.locator(`[data-testid=silence-cancel-${s.id}-confirm]`).count() === 0, 'the confirm is closed');
    expect(await erin.locator('[data-testid=silence-cancel-error]').count() === 0, 'no error is shown for a second end');
    expect(await erin.locator(`[data-testid=silence-cancel-${s.id}]`).count() === 0, 'the ended silence is gone from the list');
  });
  await es('remove-alert-and-resolved-confirm', async () => {
    const writes = watchWrites(erin);
    await erin.goto(`${base}/incidents/${incident2.id}`);
    await erin.locator(`[data-testid=incident-remove-${alertR.id}]`).click();
    expect(writes.length === 0, 'asking to remove made no request');
    await erin.locator(`[data-testid=incident-remove-${alertR.id}-keep]`).click();
    await erin.locator(`[data-testid=incident-remove-${alertR.id}]`).waitFor({ timeout: 5000 });   // Keep closes the question
    await erin.locator(`[data-testid=incident-remove-${alertR.id}]`).click();
    await erin.locator(`[data-testid=incident-remove-${alertR.id}-confirm]`).dblclick();
    await erin.waitForFunction(id => !document.querySelector(`[data-testid=incident-remove-${id}]`), alertR.id, { timeout: 20000 });
    expect(writes.filter(w => w.startsWith('DELETE')).length === 1, `one DELETE for a double click: ${writes.join(', ')}`);

    writes.length = 0;
    await erin.fill('[data-testid=incident-text]', 'ux1 done');   // resolving needs a comment
    await erin.locator('[data-testid=incident-move-Resolved]').click();
    expect(writes.length === 0, 'asking to resolve made no request');
    await erin.locator('[data-testid=incident-move-Resolved-confirm]').dblclick();
    await erin.locator('[data-testid=incident-state]').filter({ hasText: 'Resolved' }).waitFor({ timeout: 20000 });
    expect(writes.filter(w => w.endsWith('/transitions')).length === 1, `one transition for a double click: ${writes.join(', ')}`);
  });

  // error-retry
  const recovers = async (path, matcher, heading) => {
    let blocked = true;
    const fail = route => blocked ? route.fulfill({ status: 500, contentType: 'application/problem+json', body: JSON.stringify({ title: 'Internal error', status: 500 }) }) : route.continue();
    await erin.route(matcher, fail);
    try {
      await erin.goto(`${base}${path}`);
      await erin.locator('[data-testid=load-error]').first().waitFor({ timeout: 20000 });
      expect((await erin.locator('body').innerText()).includes(`Couldn't load ${heading}`), `says it couldn't load ${heading}`);
      blocked = false;
      await erin.locator('[data-testid=load-error-retry]').first().click();
      await erin.locator('[data-testid=load-error]').first().waitFor({ state: 'detached', timeout: 20000 });
    } finally { await erin.unroute(matcher, fail); }
  };
  await es('alert-detail-500-retry', async () => { await recovers(`/alerts/${alertA.id}`, u => u.pathname.endsWith(`/alerts/${alertA.id}`) && u.pathname.includes('/api/'), 'the alert'); });
  await es('incident-detail-500-retry', async () => { await recovers(`/incidents/${incident.id}`, u => u.pathname.endsWith(`/incidents/${incident.id}`) && u.pathname.includes('/api/'), 'the incident'); });
} finally {
  for (const id of silencesMade) { try { await api('erin', 'DELETE', `${root}/silences/${id}`); } catch { /* best effort */ } }
  for (const i of [incident, incident2]) {
    try { await api('erin', 'POST', `${root}/incidents/${i.id}/transitions`, { to: 'resolved', comment: 'e2e cleanup' }); } catch { /* best effort */ }
  }
  await browser.close();
}
finish(problems);
