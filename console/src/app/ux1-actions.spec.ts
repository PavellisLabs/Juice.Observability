import { ChangeDetectorRef, ErrorHandler } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { BehaviorSubject, EMPTY, Observable, Subject, config, of, throwError, timer } from 'rxjs';
import { switchMap } from 'rxjs/operators';
import { AlertDetail, ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { AlertPage } from '../../projects/juice-js/observability/src/lib/pages/alert.page';
import { IncidentPage } from '../../projects/juice-js/observability/src/lib/pages/incident.page';
import { IncidentsPage } from '../../projects/juice-js/observability/src/lib/pages/incidents.page';
import { SilencesPage } from '../../projects/juice-js/observability/src/lib/pages/silences.page';
import { IncidentAssignmentApi } from '../../projects/juice-js/observability/src/lib/core/incident-assignment-api';

// UX1 B: viewer controls are disabled with the role they need, "Silence this" holds only the alert, destructive actions confirm once.

type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;
type Calls = Record<string, unknown[][]>;
type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };

const REASON = 'Needs the operator or admin role.';
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const q = (f: Fx, testid: string) => f.nativeElement.querySelector(`[data-testid="${testid}"]`) as HTMLElement | null;
const btn = (f: Fx, testid: string) => q(f, testid) as HTMLButtonElement;

function setup(api: Handlers, role: 'viewer' | 'operator' = 'operator', extra: Record<string, unknown> = {}) {
  const calls: Calls = {};
  const errors: unknown[] = [];
  const fake = new Proxy({ ...extra }, {
    get: (target, name: string) => name in target ? (target as Record<string, unknown>)[name] : (...args: unknown[]) => {
      (calls[name] ??= []).push(args);
      return (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY;
    },
  });
  const assignCalls: Calls = {};
  const assignment = new Proxy({}, {
    get: (_, name: string) => (...args: unknown[]) => { (assignCalls[name] ??= []).push(args); return name === 'assignees' ? of([]) : EMPTY; },
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake }, { provide: IncidentAssignmentApi, useValue: assignment },
      { provide: ErrorHandler, useValue: { handleError: (e: unknown) => errors.push(e) } },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => role === 'operator' },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => false },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  return { calls, assignCalls, errors };
}

const alertDetail = (extra: Record<string, unknown> = {}, state = 'Firing') => ({
  alert: { id: 'a1', rule: 'error-rate', subjectKey: 'service:shop@prod', subjectType: 'service', subjectId: 's1', environment: 'prod', severity: 'Critical', state, breachStartedAt: null,
    firedAt: null, resolvedAt: null, lastEvaluatedAt: '2026-11-29T01:00:00Z', lastValue: null, noData: false, acknowledgedAt: null, acknowledgedBy: null, ...extra },
  evidence: {}, acknowledgeComment: null, history: [], subjectHealth: [], links: [],
}) as unknown as AlertDetail;

async function openAlert(role: 'viewer' | 'operator', api: Handlers = {}, d = alertDetail()) {
  const s = setup({ alert: () => of(d), relatedToAlert: () => of({ note: '', items: [], breachStartedAt: null }), alertNotifications: () => of({ correlationKey: 'alert:a1', silences: [], incidents: [] }), ...api }, role);
  const fixture = TestBed.createComponent(AlertPage);
  fixture.componentRef.setInput('id', 'a1');
  await flush(fixture);
  await flush(fixture);
  return { fixture, ...s };
}

const incident = (extra: Record<string, unknown> = {}) => ({ id: 'i1', title: 'Checkout', severity: 'Critical', state: 'Investigating', createdBy: 'erin', createdAt: '2026-11-30T10:00:00Z',
  updatedAt: '2026-11-30T10:05:00Z', resolvedAt: null, assignee: null, assignedAt: null, ...extra });
const incidentDetail = (extra: Record<string, unknown> = {}, alerts: unknown[] = []) => ({ incident: incident(extra), alerts, events: [], openAlerts: 0 });

async function openIncident(role: 'viewer' | 'operator', api: Handlers = {}, d: unknown = incidentDetail()) {
  const s = setup({ incident: () => of(d), ...api }, role);
  const fixture = TestBed.createComponent(IncidentPage);
  fixture.componentRef.setInput('id', 'i1');
  await flush(fixture);
  await flush(fixture);
  return { fixture, ...s };
}

const silence = (id: string, extra: Record<string, unknown> = {}) => ({ id, kind: 'Silence', comment: `c-${id}`, ruleKeys: [], service: 'shop', environment: null, host: null, maximumSeverity: null, allAlerts: false,
  startsAt: '2026-11-29T00:00:00Z', endsAt: '2099-01-01T00:00:00Z', repeatWeekly: false, active: true, createdBy: 'erin', createdAt: '2026-11-29T00:00:00Z', cancelledAt: null, cancelledBy: null,
  held: 0, subjectKeys: [], ...extra });

async function openSilences(role: 'viewer' | 'operator', api: Handlers = {}, inputs: Record<string, string> = {}, extra: Record<string, unknown> = {}) {
  const s = setup({ silences: () => of({ items: [], nextCursor: null }), createSilence: () => of({}), ...api }, role, extra);
  const fixture = TestBed.createComponent(SilencesPage);
  for (const [k, v] of Object.entries(inputs)) fixture.componentRef.setInput(k, v);
  await flush(fixture);
  // The New form is behind its header button (page composition): open it, as a user would.
  if (!fixture.nativeElement.querySelector('[data-testid="silence-form"]')) { (fixture.nativeElement.querySelector('[data-testid="silence-new"]') as HTMLElement | null)?.click(); await flush(fixture); }
  return { fixture, ...s };
}

/** A request that fails after the click, as over the network (a confirm closes when its in-flight flag goes true, then false). */
const later = (error: () => unknown) => timer(5).pipe(switchMap(() => throwError(error)));
const pause = (ms = 30) => new Promise(r => setTimeout(r, ms));

const why = async (f: Fx, text = 'because', testid = 'silence-comment') => {
  const input = q(f, testid) as HTMLInputElement;
  input.value = text;
  input.dispatchEvent(new Event('input'));
  await flush(f);
};

describe('viewer controls (UX1 B)', () => {
  it('Alert: acknowledge, open an incident and silence are disabled buttons that name the role, and a viewer makes no write', async () => {
    const { fixture, calls } = await openAlert('viewer');
    for (const id of ['alert-open-incident', 'alert-silence', 'alert-acknowledge']) {
      const b = btn(fixture, id);
      expect(b.tagName).toBe('BUTTON');
      expect(b.disabled).toBe(true);
      const note = fixture.nativeElement.querySelector(`#${b.getAttribute('aria-describedby')}`) as HTMLElement;
      expect(note.textContent).toContain(REASON);
      b.click();
    }
    (fixture.nativeElement.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await flush(fixture);
    expect(calls['acknowledge']).toBeUndefined();
  });

  it('Alert: an operator gets the links and an enabled Acknowledge, and no reason is shown', async () => {
    const { fixture } = await openAlert('operator');
    expect(q(fixture, 'alert-silence')!.tagName).toBe('A');
    expect(q(fixture, 'alert-open-incident')!.tagName).toBe('A');
    expect(btn(fixture, 'alert-acknowledge').disabled).toBe(false);
    expect(fixture.nativeElement.querySelector('[data-testid="needs-role"]')).toBeNull();
  });

  it('Silences: a viewer gets no New form, End now is disabled with the reason beside it, and nothing is posted', async () => {
    const { fixture, calls } = await openSilences('viewer', { silences: () => of({ items: [silence('s1')], nextCursor: null }) });
    expect(q(fixture, 'silence-form')).toBeNull();
    expect(q(fixture, 'silence-viewer-note')!.textContent).toContain('operator or admin role');
    expect(btn(fixture, 'silence-cancel-s1').disabled).toBe(true);
    const reason = fixture.nativeElement.querySelector(`#${btn(fixture, 'silence-cancel-s1').getAttribute('aria-describedby')}`)!;
    expect(reason.textContent).toContain(REASON);
    expect(reason.closest('td')).toBe(btn(fixture, 'silence-cancel-s1').closest('td'));   // in the row, next to the button
    btn(fixture, 'silence-cancel-s1').click();
    await flush(fixture);
    expect(q(fixture, 'silence-cancel-s1-confirm')).toBeNull();
    expect(calls['createSilence']).toBeUndefined();
    expect(calls['cancelSilence']).toBeUndefined();
  });

  it('Incidents: Open incident is disabled with the reason', async () => {
    const { calls } = setup({ incidents: () => of({ items: [], nextCursor: null }) }, 'viewer');
    const fixture = TestBed.createComponent(IncidentsPage);
    await flush(fixture);
    q(fixture, 'incident-new')!.click();
    await flush(fixture);
    expect(btn(fixture, 'incident-save').disabled).toBe(true);
    expect(fixture.nativeElement.querySelector(`#${btn(fixture, 'incident-save').getAttribute('aria-describedby')}`)!.textContent).toContain(REASON);
    (q(fixture, 'incident-form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await flush(fixture);
    expect(calls['createIncident']).toBeUndefined();
  });

  it('Incident: assign, assign to me, note, moves and Remove are disabled for a viewer, and no write is made', async () => {
    const { fixture, calls, assignCalls } = await openIncident('viewer', {}, incidentDetail({}, [{ id: 'a9', rule: 'r', subjectKey: 'service:x', severity: 'Warning', state: 'Firing' }]));
    for (const id of ['incident-assign', 'incident-assign-me', 'incident-note', 'incident-move-Mitigated', 'incident-move-Resolved', 'incident-remove-a9']) {
      const b = btn(fixture, id);
      expect(b.disabled, id).toBe(true);
      expect(fixture.nativeElement.querySelector(`#${b.getAttribute('aria-describedby')}`)!.textContent).toContain(REASON);
      b.click();
    }
    await flush(fixture);
    expect(calls['moveIncident'] ?? calls['addIncidentNote'] ?? calls['removeIncidentAlert']).toBeUndefined();
    expect(assignCalls['assign']).toBeUndefined();
  });

  it('Incident: an operator has them all enabled', async () => {
    const { fixture } = await openIncident('operator', {}, incidentDetail({}, [{ id: 'a9', rule: 'r', subjectKey: 'service:x', severity: 'Warning', state: 'Firing' }]));
    await why(fixture, 'fixed', 'incident-text');   // Resolved also waits for a reason (#274)
    for (const id of ['incident-assign', 'incident-assign-me', 'incident-note', 'incident-move-Mitigated', 'incident-move-Resolved', 'incident-remove-a9'])
      expect(btn(fixture, id).disabled, id).toBe(false);
    expect(fixture.nativeElement.querySelector('[data-testid="needs-role"]')).toBeNull();
  });

  it('the role is read on every check: a token that loses the role disables the control on the next render', async () => {
    let operator = true;
    const { calls } = setup({ incidents: () => of({ items: [], nextCursor: null }) }, 'operator');
    TestBed.overrideProvider(OBSERVABILITY_CAN_OPERATE, { useValue: () => operator });
    const fixture = TestBed.createComponent(IncidentsPage);
    await flush(fixture);
    q(fixture, 'incident-new')!.click();
    await flush(fixture);
    expect(btn(fixture, 'incident-save').disabled).toBe(false);
    operator = false;
    // The page re-reads the role when it renders again (the token is read on every check, not once).
    fixture.componentRef.injector.get(ChangeDetectorRef).markForCheck();
    await flush(fixture);
    expect(btn(fixture, 'incident-save').disabled).toBe(true);
    expect(fixture.nativeElement.querySelector(`#${btn(fixture, 'incident-save').getAttribute('aria-describedby')}`)!.textContent).toContain(REASON);
    (q(fixture, 'incident-form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await flush(fixture);
    expect(calls['createIncident']).toBeUndefined();
  });
});

describe('silence scope (UX1 B)', () => {
  it('silenceLink carries the rule and maps service, host and environment', async () => {
    const page = (await openAlert('operator')).fixture.componentInstance as unknown as { silenceLink(s: string, e: string | null, t: string, r?: string | null): Record<string, unknown> };
    expect(page.silenceLink('service:shop@prod', 'prod', 'service', 'error-rate')).toEqual({ service: 'shop', environment: 'prod', host: null, rule: 'error-rate' });
    expect(page.silenceLink('host:db-1', null, 'host', 'host-cpu')).toEqual({ service: null, environment: null, host: 'db-1', rule: 'host-cpu' });
    // An environment's alert (ServiceDown) is scoped to the environment, with no service.
    expect(page.silenceLink('environment:prod', 'prod', 'service', 'service-down')).toEqual({ service: null, environment: 'prod', host: null, rule: 'service-down' });
    // A deleted rule is '': service scope only.
    expect(page.silenceLink('service:shop@prod', 'prod', 'service', '')['rule']).toBeNull();
  });

  it('the alert page links with the rule in the URL', async () => {
    const { fixture } = await openAlert('operator');
    expect(decodeURIComponent(q(fixture, 'alert-silence')!.getAttribute('href')!)).toContain('rule=error-rate');
    const deleted = await openAlert('operator', {}, alertDetail({ rule: '' }));
    expect(decodeURIComponent(q(deleted.fixture, 'alert-silence')!.getAttribute('href')!)).not.toContain('rule=');
  });

  it('default "Only <rule> on <service>" posts the rule with the service and environment', async () => {
    const { fixture, calls } = await openSilences('operator', {}, { rule: 'error-rate', service: 'shop', environment: 'prod' });
    expect(q(fixture, 'silence-scope-rule')!.textContent).toContain('Only error-rate on shop');
    expect(q(fixture, 'silence-scope-service')!.textContent).toContain('Every alert on shop');
    await why(fixture);
    btn(fixture, 'silence-save').click();
    await flush(fixture);
    const body = calls['createSilence'][0][0] as { ruleKeys: string[]; service: string; environment: string; allAlerts: boolean };
    expect(body.ruleKeys).toEqual(['error-rate']);
    expect(body.service).toBe('shop');
    expect(body.environment).toBe('prod');
    expect(body.allAlerts).toBe(false);
  });

  it('"Every alert" posts no rule keys but keeps the service, and switching back restores the rule', async () => {
    const { fixture, calls } = await openSilences('operator', {}, { rule: 'error-rate', service: 'shop', environment: 'prod' });
    (q(fixture, 'silence-scope-service')!.querySelector('input') as HTMLInputElement).click();
    await flush(fixture);
    await why(fixture);
    btn(fixture, 'silence-save').click();
    await flush(fixture);
    const body = calls['createSilence'][0][0] as { ruleKeys: string[]; service: string };
    expect(body.ruleKeys).toEqual([]);
    expect(body.service).toBe('shop');

    // A saved silence closes the form; opened again, it keeps the scope it came with.
    expect(q(fixture, 'silence-form')).toBeNull();
    q(fixture, 'silence-new')!.click();
    await flush(fixture);
    (q(fixture, 'silence-scope-rule')!.querySelector('input') as HTMLInputElement).click();
    await flush(fixture);
    expect((fixture.nativeElement.querySelector('input[name="rules"]') as HTMLInputElement).value).toBe('error-rate');
  });

  it('a host alert offers the choice on the host; with no rule, or no service or host, there is no radio and no empty rule key is posted', async () => {
    const host = await openSilences('operator', {}, { rule: 'host-cpu', host: 'db-1' });
    expect(q(host.fixture, 'silence-scope-rule')!.textContent).toContain('Only host-cpu on db-1');

    const cases: Record<string, string>[] = [{ service: 'shop' }, { rule: 'integration-health', subject: 'integration:abc' }, { rule: '  ', service: 'shop' }];
    for (const inputs of cases) {
      const { fixture, calls } = await openSilences('operator', {}, inputs);
      expect(q(fixture, 'silence-scope')).toBeNull();
      await why(fixture);
      btn(fixture, 'silence-save').click();
      await flush(fixture);
      const body = calls['createSilence'][0][0] as { ruleKeys: string[] };
      expect(body.ruleKeys.every(k => k !== '')).toBe(true);
      if (!inputs['rule']?.trim() || inputs['rule'] === '  ') expect(body.ruleKeys).toEqual([]);
    }
  });

  it('a tampered rule is shown as text in the field', async () => {
    const evil = '<b>x</b>&rule2';
    const { fixture } = await openSilences('operator', {}, { rule: evil, service: 'shop' });
    expect((fixture.nativeElement.querySelector('input[name="rules"]') as HTMLInputElement).value).toBe(evil);
    expect(q(fixture, 'silence-scope-rule')!.textContent).toContain(evil);
    expect(fixture.nativeElement.querySelector('b')).toBeNull();
  });

  it('a tenant switch clears every pre-filled field and the choice', async () => {
    const tenant = new BehaviorSubject({ id: 't1' });
    const { fixture } = await openSilences('operator', {}, { rule: 'error-rate', service: 'shop', environment: 'prod', host: 'h1' }, { tenant$: tenant.asObservable() });
    expect(q(fixture, 'silence-scope')).not.toBeNull();
    (q(fixture, 'silence-scope-service')!.querySelector('input') as HTMLInputElement).click();
    await flush(fixture);

    tenant.next({ id: 't2' });
    await flush(fixture);
    const el = fixture.nativeElement as HTMLElement;
    for (const name of ['service', 'environment', 'host', 'rules', 'subjects'])
      expect((el.querySelector(`input[name="${name}"]`) as HTMLInputElement).value, name).toBe('');
    expect(q(fixture, 'silence-scope')).toBeNull();
  });

  it('a user with no tenant (the tenant lookup fails) gets the page without an unhandled error', async () => {
    // An rxjs error nobody handled is passed to this hook (instead of being thrown on a timer, where it would only fail the whole run).
    const unhandled: unknown[] = [];
    config.onUnhandledError = e => unhandled.push(e);
    try {
      const { fixture, errors } = await openSilences('operator', {}, { rule: 'error-rate', service: 'shop' }, { tenant$: throwError(() => ({ status: 403 })) });
      await pause(60);   // an unhandled rxjs error is thrown on a timer
      await flush(fixture);
      expect(q(fixture, 'silence-scope')).not.toBeNull();
      expect(errors).toEqual([]);
      expect(unhandled).toEqual([]);
    } finally { config.onUnhandledError = null; }
  });

  it('a silence made before rule scoping (no rule keys) displays unchanged', async () => {
    const { fixture } = await openSilences('operator', { silences: () => of({ items: [silence('old')], nextCursor: null }) });
    expect(q(fixture, 'silences')!.textContent).toContain('shop');
    expect(q(fixture, 'silences')!.textContent).toContain('c-old');
  });
});

describe('confirm destructive actions (UX1 B)', () => {
  it('End now confirms first, and a double click on the confirm makes one request', async () => {
    const end = new Subject<void>();
    const { fixture, calls } = await openSilences('operator', { silences: () => of({ items: [silence('s1'), silence('s2')], nextCursor: null }), cancelSilence: () => end });
    btn(fixture, 'silence-cancel-s1').click();
    await flush(fixture);
    expect(calls['cancelSilence']).toBeUndefined();
    expect(q(fixture, 'silence-cancel-s1-confirm')).not.toBeNull();
    btn(fixture, 'silence-cancel-s1-confirm').click();
    btn(fixture, 'silence-cancel-s1-confirm').click();
    await flush(fixture);
    expect(calls['cancelSilence']).toEqual([['s1']]);

    // Another row isn't blocked by the first one's request.
    expect(btn(fixture, 'silence-cancel-s2').disabled).toBe(false);
    end.next(); end.complete();
    await flush(fixture);
  });

  it('ending a silence another tab already ended shows the error, reloads the list and closes the confirm', async () => {
    const { fixture, calls } = await openSilences('operator', { silences: () => of({ items: [silence('s1')], nextCursor: null }),
      cancelSilence: () => later(() => ({ status: 409, error: { title: 'Already ended.' } })) });
    btn(fixture, 'silence-cancel-s1').click();
    await flush(fixture);
    btn(fixture, 'silence-cancel-s1-confirm').click();
    await flush(fixture);
    await pause();
    await flush(fixture);
    expect(q(fixture, 'silence-cancel-error')!.textContent).toContain('Already ended.');
    expect(calls['silences'].length).toBe(2);
    expect(q(fixture, 'silence-cancel-s1-confirm')).toBeNull();
  });

  it('Resolved asks first and sends one move; the other moves and notes need no confirm', async () => {
    const { fixture, calls } = await openIncident('operator', { moveIncident: () => of(incident()), addIncidentNote: () => of(incident()) });
    btn(fixture, 'incident-move-Mitigated').click();
    await flush(fixture);
    expect(calls['moveIncident']).toEqual([['i1', 'Mitigated', '']]);
    btn(fixture, 'incident-note').click();
    await flush(fixture);
    expect(calls['addIncidentNote']).toBeDefined();

    await why(fixture, 'fixed', 'incident-text');
    btn(fixture, 'incident-move-Resolved').click();
    await flush(fixture);
    expect(calls['moveIncident'].length).toBe(1);
    btn(fixture, 'incident-move-Resolved-confirm').click();
    btn(fixture, 'incident-move-Resolved-confirm').click();
    await flush(fixture);
    expect(calls['moveIncident'].length).toBe(2);
    expect(calls['moveIncident'][1]).toEqual(['i1', 'Resolved', 'fixed']);
  });

  it('Resolved waits for a comment, and says so: the API refuses resolving without one (#274)', async () => {
    const { fixture, calls } = await openIncident('operator', { moveIncident: () => of(incident()) });
    const resolve = btn(fixture, 'incident-move-Resolved');
    expect(resolve.disabled).toBe(true);
    expect(q(fixture, 'incident-needs-why')?.textContent).toContain('Resolving needs a comment');
    expect(resolve.getAttribute('aria-describedby')).toBe('incident-needs-why');
    resolve.click();
    await flush(fixture);
    expect(q(fixture, 'incident-move-Resolved-confirm')).toBeNull();
    await why(fixture, 'fixed', 'incident-text');
    expect(resolve.disabled).toBe(false);
    expect(q(fixture, 'incident-needs-why')).toBeNull();
    expect(calls['moveIncident']).toBeUndefined();
  });

  it('Remove alert confirms per row, sends one request, and closes with the error and a reload after a 409', async () => {
    const alerts = [{ id: 'a1', rule: 'r1', subjectKey: 'service:x', severity: 'Warning', state: 'Firing' }, { id: 'a2', rule: 'r2', subjectKey: 'service:y', severity: 'Warning', state: 'Firing' }];
    const gone = new Subject<void>();
    const { fixture, calls } = await openIncident('operator', { removeIncidentAlert: (...a: never[]) => (a[1] === 'a1' ? gone : later(() => ({ status: 409, error: { title: 'Not in this incident.' } }))) },
      incidentDetail({}, alerts));
    btn(fixture, 'incident-remove-a1').click();
    await flush(fixture);
    expect(calls['removeIncidentAlert']).toBeUndefined();
    btn(fixture, 'incident-remove-a1-confirm').click();
    btn(fixture, 'incident-remove-a1-confirm').click();
    await flush(fixture);
    expect(calls['removeIncidentAlert']).toEqual([['i1', 'a1']]);
    expect(btn(fixture, 'incident-remove-a2').disabled).toBe(false);   // another row is free while a1 is in flight

    btn(fixture, 'incident-remove-a2').click();
    await flush(fixture);
    btn(fixture, 'incident-remove-a2-confirm').click();
    await flush(fixture);
    await pause();
    await flush(fixture);
    expect(q(fixture, 'incident-action-error')!.textContent).toContain('Not in this incident.');
    expect(q(fixture, 'incident-remove-a2-confirm')).toBeNull();
    expect(calls['incident'].length).toBeGreaterThanOrEqual(2);   // reloaded
    gone.next(); gone.complete();
  });
});

describe('load errors with Retry (UX1 B)', () => {
  const fail = () => throwError(() => ({ status: 500, error: { title: 'Boom' } }));

  it('Alert detail, related and notifications each show load-error, and Retry reloads the failed one', async () => {
    let n = 0;
    const { fixture, calls } = await openAlert('operator', { alert: () => (n++ === 0 ? fail() : of(alertDetail())) });
    expect(q(fixture, 'load-error')!.textContent).toContain("Couldn't load the alert");
    expect(q(fixture, 'alert-silence')).toBeNull();
    (q(fixture, 'load-error-retry') as HTMLButtonElement).click();
    await flush(fixture);
    await flush(fixture);
    expect(calls['alert'].length).toBe(2);
    expect(q(fixture, 'load-error')).toBeNull();
    expect(q(fixture, 'alert-silence')).not.toBeNull();

    const sub = await openAlert('operator', { relatedToAlert: fail, alertNotifications: fail });
    expect(Array.from(sub.fixture.nativeElement.querySelectorAll('[data-testid="load-error"]')).length).toBe(2);
    const bare = Array.from(sub.fixture.nativeElement.querySelectorAll('p.jc-error')).filter(p => !(p as HTMLElement).closest('.jc-load-error'));
    expect(bare.length).toBe(0);
  });

  it('Incident detail shows load-error with no empty sentence, and Retry recovers', async () => {
    let n = 0;
    const { fixture, calls } = await openIncident('operator', { incident: () => (n++ === 0 ? fail() : of(incidentDetail())) });
    expect(q(fixture, 'load-error')!.textContent).toContain("Couldn't load the incident");
    expect(q(fixture, 'incident-alerts')).toBeNull();
    (q(fixture, 'load-error-retry') as HTMLButtonElement).click();
    await flush(fixture);
    await flush(fixture);
    expect(calls['incident'].length).toBe(2);
    expect(q(fixture, 'load-error')).toBeNull();
    expect(q(fixture, 'incident-alerts')).not.toBeNull();
  });
});

describe('focus moves into inline confirms and back (#166)', () => {
  it('opening a confirm focuses Keep, the safe answer; Keep hands focus back to the button that asked', async () => {
    const { fixture } = await openIncident('operator', { moveIncident: () => of(incident()) });
    document.body.appendChild(fixture.nativeElement);
    await why(fixture, 'fixed', 'incident-text');
    btn(fixture, 'incident-move-Resolved').click();
    await flush(fixture);
    expect(document.activeElement?.getAttribute('data-testid')).toBe('incident-move-Resolved-keep');
    btn(fixture, 'incident-move-Resolved-keep').click();
    await flush(fixture);
    expect(document.activeElement?.getAttribute('data-testid')).toBe('incident-move-Resolved');
    fixture.nativeElement.remove();
  });
});
