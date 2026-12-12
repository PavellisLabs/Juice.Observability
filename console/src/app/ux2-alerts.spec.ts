import { ErrorHandler } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { BehaviorSubject, EMPTY, Observable, Subject, of, throwError, timer } from 'rxjs';
import { switchMap } from 'rxjs/operators';
import { AlertDetail, ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { AlertPage } from '../../projects/juice-js/observability/src/lib/pages/alert.page';
import { AlertsPage } from '../../projects/juice-js/observability/src/lib/pages/alerts.page';
import { IncidentPage } from '../../projects/juice-js/observability/src/lib/pages/incident.page';
import { IncidentsPage } from '../../projects/juice-js/observability/src/lib/pages/incidents.page';
import { RulesPage } from '../../projects/juice-js/observability/src/lib/pages/rules.page';
import { SilencesPage } from '../../projects/juice-js/observability/src/lib/pages/silences.page';
import { IncidentAssignmentApi } from '../../projects/juice-js/observability/src/lib/core/incident-assignment-api';

// UX2 slice R: alert evidence in words, one severity badge, incident moves as verbs, empty states, the rule editor's durations and Esc, and the rule Disable action.

type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;
type Calls = Record<string, unknown[][]>;
type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
type Role = 'viewer' | 'operator' | 'admin';

const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };
/** One render and a short wait: for a page whose reload is still pending (whenStable would wait for it). */
const tick = async (f: Fx) => { f.detectChanges(); await pause(20); f.detectChanges(); };
const pause = (ms = 30) => new Promise(r => setTimeout(r, ms));
const q = (f: Fx, testid: string) => f.nativeElement.querySelector(`[data-testid="${testid}"]`) as HTMLElement | null;
const btn = (f: Fx, testid: string) => q(f, testid) as HTMLButtonElement;
const all = (f: Fx, selector: string) => Array.from(f.nativeElement.querySelectorAll(selector)) as HTMLElement[];
const text = (el: Element | null | undefined) => (el?.textContent ?? '').replace(/\s+/g, ' ').trim();
const later = (error: () => unknown) => timer(5).pipe(switchMap(() => throwError(error)));
const page = <T>(items: T[]) => of({ items, nextCursor: null });
const ADMIN_REASON = 'Needs the admin role.';

function setup(api: Handlers, role: Role = 'admin', extra: Record<string, unknown> = {}) {
  const calls: Calls = {};
  const errors: unknown[] = [];
  const fake = new Proxy({ ...extra }, {
    get: (target, name: string) => name in target ? (target as Record<string, unknown>)[name] : (...args: unknown[]) => {
      (calls[name] ??= []).push(args);
      return (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY;
    },
  });
  const assignment = new Proxy({}, { get: (_, name: string) => () => (name === 'assignees' ? of([]) : EMPTY) });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake }, { provide: IncidentAssignmentApi, useValue: assignment },
      { provide: ErrorHandler, useValue: { handleError: (e: unknown) => errors.push(e) } },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => role !== 'viewer' },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => role === 'admin' },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  return { calls, errors };
}

// ---------------------------------------------------------------- alert

const alertDetail = (over: Partial<AlertDetail> = {}) => ({
  alert: { id: 'a1', rule: 'error-rate', subjectKey: 'service:shop@prod', subjectType: 'service', subjectId: 's1', environment: 'prod', severity: 'Critical', state: 'Firing', breachStartedAt: null,
    firedAt: null, resolvedAt: null, lastEvaluatedAt: '2026-11-29T01:00:00Z', lastValue: null, noData: false, acknowledgedAt: null, acknowledgedBy: null },
  evidence: { template: 'ErrorRate', condition: 'AboveThreshold', value: '0.49910873440285203', threshold: '0.05', recoveryThreshold: '0.02', window: '00:05:00', from: '2026-11-29T00:55:00.0000000+00:00',
    to: '2026-11-29T01:00:00.0000000+00:00', samples: '12345', thresholdSource: 'rule', p95Latency: '3' },
  acknowledgeComment: null,
  history: [{ from: null, to: 'Pending', at: '2026-11-29T00:56:00Z', value: 0.49910873440285203, reason: 'breach' }, { from: 'Pending', to: 'Firing', at: '2026-11-29T00:58:00Z', value: null, reason: 'breach' }],
  subjectHealth: [], links: [], ...over,
}) as unknown as AlertDetail;

async function openAlert(d = alertDetail(), role: Role = 'operator') {
  const s = setup({
    alert: () => of(d),
    relatedToAlert: () => of({ note: 'Changes before the breach', breachStartedAt: '2026-11-29T00:55:00Z', items: [{ type: 'change', id: 'c1', at: '2026-11-29T00:50:00Z', title: 'Deployed shop 2.4', detail: null, kind: 'deploy', scope: 'service', score: 0.8,
      reasons: [{ code: 'deploy', text: 'A deploy of the same service', points: 36 }] }] }),
    alertNotifications: () => of({ correlationKey: 'alert:a1', silences: [], incidents: [] }),
  }, role);
  const fixture = TestBed.createComponent(AlertPage);
  fixture.componentRef.setInput('id', 'a1');
  await flush(fixture);
  await flush(fixture);
  return { fixture, ...s };
}

describe('alert page (UX2 R)', () => {
  it('shows the evidence in words: no camelCase key, no unformatted float, the raw key in the title', async () => {
    const { fixture } = await openAlert();
    const card = q(fixture, 'alert-evidence')!;
    const labels = Array.from(card.querySelectorAll('th')).map(th => text(th));
    expect(labels.length).toBeGreaterThan(5);
    for (const label of labels) expect(label, label).not.toMatch(/[a-z][A-Z]/);
    expect(text(card)).not.toMatch(/\d\.\d{4,}/);
    expect(labels).toContain('Recovery threshold');
    expect(text(card)).toContain('Error rate');
    expect(text(card)).toContain('49.9 %');
    expect(text(card)).toContain('5 %');
    expect(card.querySelector('tr[title="recoveryThreshold"]')).not.toBeNull();
    expect(card.querySelector('tr[title="thresholdSource"]')).not.toBeNull();
  });

  it('an empty evidence map says None, and markup in an unknown key or value is text', async () => {
    const empty = await openAlert(alertDetail({ evidence: {} }));
    expect(text(q(empty.fixture, 'alert-evidence'))).toContain('None');
    const evil = await openAlert(alertDetail({ evidence: { '<b>k</b>': '<i>v</i>' } }));
    expect(evil.fixture.nativeElement.querySelector('b, i')).toBeNull();
    expect(text(q(evil.fixture, 'alert-evidence'))).toContain('<i>v</i>');
  });

  it('related reasons show their weight, never "(+n)", under the header "Why it\'s related"', async () => {
    const { fixture } = await openAlert();
    const related = q(fixture, 'alert-related')!;
    expect(text(related)).toContain('(weight 36)');
    expect(text(related)).not.toContain('(+');
    expect(Array.from(related.querySelectorAll('th')).map(th => text(th))).toContain("Why it's related");
  });

  it('History has its four headers and formats the value in the rule\'s unit', async () => {
    const { fixture } = await openAlert();
    const history = q(fixture, 'alert-history')!;
    expect(Array.from(history.querySelectorAll('th')).map(th => text(th))).toEqual(['When', 'Change', 'Reason', 'Value']);
    const rows = Array.from(history.querySelectorAll('tbody tr')).map(tr => Array.from(tr.querySelectorAll('td')).map(td => text(td)));
    expect(rows[0][3]).toBe('49.9 %');
    expect(rows[1][3]).toBe('—');
  });

  it('has a related outlet right after "Around this alert", and the end outlet still follows', async () => {
    const { fixture } = await openAlert();
    const related = q(fixture, 'alert-related')!;
    expect(related.nextElementSibling?.tagName.toLowerCase()).toBe('jc-module-slots');
    const outlets = Array.from(fixture.nativeElement.querySelectorAll('jc-module-slots'));
    expect(outlets.length).toBe(2);
    expect(outlets[0]).toBe(related.nextElementSibling);
  });

  it('a MetricThreshold alert shows its numbers in the unit the evidence names', async () => {
    const d = alertDetail({ evidence: { template: 'MetricThreshold', metric: 'http.duration', value: '1500', threshold: '1000', unit: 'ms' }, history: [{ from: null, to: 'Firing', at: '2026-11-29T00:56:00Z', value: 1500, reason: 'breach' }] } as Partial<AlertDetail>);
    const { fixture } = await openAlert(d);
    const card = text(q(fixture, 'alert-evidence'));
    expect(card).toContain('1.50 s');
    expect(card).toContain('1.00 s');
    expect(text(q(fixture, 'alert-history'))).toContain('1.50 s');
  });

  it('the severity is the shared badge, with its icon', async () => {
    const { fixture } = await openAlert();
    const badge = fixture.nativeElement.querySelector('jc-severity .jc-sev-critical') as HTMLElement;
    expect(badge).not.toBeNull();
    expect(badge.querySelector('[data-testid="sev-icon"]')).not.toBeNull();
    expect(fixture.nativeElement.querySelector('.jc-health-unhealthy')).toBeNull();
  });

  it('Alerts: severity badges are the same component', async () => {
    setup({ alerts: () => of({ items: [{ id: 'a1', rule: 'r', subjectKey: 's', severity: 'Warning', state: 'Firing', noData: false, lastValue: 1, firedAt: null, acknowledgedBy: null }], nextCursor: null }) });
    const f = TestBed.createComponent(AlertsPage);
    await flush(f);
    expect(f.nativeElement.querySelector('jc-severity .jc-sev-warning')).not.toBeNull();
  });

  it('Alerts from a service page: only that service\'s, named in a chip that shows all again (#464)', async () => {
    const queries: Record<string, unknown>[] = [];
    setup({ alerts: (q: Record<string, unknown>) => { queries.push(q); return of({ items: [{ id: 'a1', rule: 'r', subjectKey: 'service:shop/orders@production', severity: 'Warning',
      state: 'Firing', noData: false, lastValue: 1, firedAt: null, acknowledgedBy: null }], nextCursor: null }); } });
    const f = TestBed.createComponent(AlertsPage);
    f.componentRef.setInput('service', 's1');
    await flush(f);
    expect(queries.at(-1)).toMatchObject({ state: 'firing', subjectType: 'service', subjectId: 's1' });
    const chip = f.nativeElement.querySelector('[data-testid="alerts-service-filter"]') as HTMLAnchorElement;
    expect(chip.textContent).toContain('Only shop/orders');
    expect(chip.getAttribute('href')).not.toContain('service=');
    // Another state keeps the service.
    expect(f.nativeElement.querySelector('.jc-chip')!.getAttribute('href')).toContain('service=s1');
  });
});

// ---------------------------------------------------------------- incidents

const incident = (over: Record<string, unknown> = {}) => ({ id: 'i1', title: 'Checkout', severity: 'Critical', state: 'Investigating', createdBy: 'erin', createdAt: '2026-11-30T10:00:00Z',
  updatedAt: '2026-11-30T10:05:00Z', resolvedAt: null, assignee: null, assignedAt: null, ...over });
const incidentDetail = (over: Record<string, unknown> = {}, alerts: unknown[] = []) => ({ incident: incident(over), alerts, events: [], openAlerts: 0 });

async function openIncident(role: Role, api: Handlers = {}, d: unknown = incidentDetail()) {
  const s = setup({ incident: () => of(d), ...api }, role);
  const fixture = TestBed.createComponent(IncidentPage);
  fixture.componentRef.setInput('id', 'i1');
  await flush(fixture);
  await flush(fixture);
  return { fixture, ...s };
}

describe('incident moves are verbs, with one next step emphasised (UX2 R)', () => {
  const cases: [string, string, string[]][] = [
    ['Open', 'Start investigating', ['Start investigating', 'Mark mitigated', 'Mark resolved']],
    ['Investigating', 'Mark mitigated', ['Mark mitigated', 'Mark resolved']],
    ['Mitigated', 'Mark resolved', ['Start investigating', 'Mark resolved']],
    ['Resolved', 'Reopen', ['Reopen']],
  ];
  for (const [state, next, labels] of cases) {
    it(`${state}: exactly one flat button, "${next}", and the labels are ${labels.join(', ')}`, async () => {
      const { fixture } = await openIncident('operator', {}, incidentDetail({ state }, [{ id: 'a9', rule: 'r', subjectKey: 'service:x', severity: 'Warning', state: 'Firing' }]));
      const flat = all(fixture, '.jc-primary-action').map(b => text(b));
      expect(flat).toEqual([next]);
      const moves = all(fixture, '[data-testid^="incident-move-"]').map(b => text(b));
      expect(moves.sort()).toEqual([...labels].sort());
    });
  }

  it('"Unassigned" appears once, and the picker\'s empty choice says "No one"', async () => {
    const { fixture } = await openIncident('operator');
    expect(text(fixture.nativeElement).split('Unassigned').length - 1).toBe(1);
    const select = fixture.nativeElement.querySelector('[data-testid="incident-assignee-select"] [role="combobox"]') as HTMLElement;
    select.click();
    await flush(fixture);
    const options = Array.from(document.querySelectorAll('[role="option"]')).map(o => text(o));
    expect(options[0]).toBe('No one');
    expect(options).not.toContain('Unassigned');
  });

  it('a viewer sees the moves disabled and makes no write', async () => {
    const { fixture, calls } = await openIncident('viewer');
    for (const id of ['incident-move-Mitigated', 'incident-move-Resolved']) { expect(btn(fixture, id).disabled, id).toBe(true); btn(fixture, id).click(); }
    await flush(fixture);
    expect(calls['moveIncident']).toBeUndefined();
  });

  it('a move keeps its in-flight guard until the incident has reloaded, so a second click is one request', async () => {
    const reload = new Subject<unknown>();
    let reads = 0;
    const { fixture, calls } = await openIncident('operator', { moveIncident: () => of(incident()), incident: () => (reads++ === 0 ? of(incidentDetail()) : reload) });
    btn(fixture, 'incident-move-Mitigated').click();
    await tick(fixture);
    expect(btn(fixture, 'incident-move-Mitigated').disabled).toBe(true);
    btn(fixture, 'incident-move-Mitigated').click();
    expect(calls['moveIncident'].length).toBe(1);
    reload.next(incidentDetail({ state: 'Mitigated' })); reload.complete();
    await flush(fixture);
    expect(q(fixture, 'incident-move-Resolved')).not.toBeNull();
  });

  it('Remove alert keeps its row guard until the reload has completed (carried item 4)', async () => {
    const alerts = [{ id: 'a1', rule: 'r1', subjectKey: 'service:x', severity: 'Warning', state: 'Firing' }];
    const reload = new Subject<unknown>();
    let reads = 0;
    const { fixture, calls } = await openIncident('operator', { removeIncidentAlert: () => of(undefined), incident: () => (reads++ === 0 ? of(incidentDetail({}, alerts)) : reload) }, incidentDetail({}, alerts));
    btn(fixture, 'incident-remove-a1').click();
    await flush(fixture);
    btn(fixture, 'incident-remove-a1-confirm').click();
    await tick(fixture);
    await tick(fixture);
    // The request is done and the reload is not: the row is still there, and still guarded.
    expect(calls['removeIncidentAlert'].length).toBe(1);
    const first = q(fixture, 'incident-remove-a1') as HTMLButtonElement | null;
    const confirm = q(fixture, 'incident-remove-a1-confirm') as HTMLButtonElement | null;
    expect(first ? first.disabled : confirm!.disabled).toBe(true);
    reload.next(incidentDetail()); reload.complete();
    await flush(fixture);
    expect(q(fixture, 'incident-remove-a1')).toBeNull();
  });
});

describe('Incidents list (UX2 R)', () => {
  it('shows an empty list with a sentence that says what to do', async () => {
    setup({ incidents: () => page([]) });
    const f = TestBed.createComponent(IncidentsPage);
    await flush(f);
    expect(text(q(f, 'incidents-empty'))).toBe("No incidents. Open one from an alert's page (Open an incident).");
  });

  it('shows severity with the shared badge', async () => {
    setup({ incidents: () => page([incident({ severity: 'Info' })]) });
    const f = TestBed.createComponent(IncidentsPage);
    await flush(f);
    expect(f.nativeElement.querySelector('[data-testid="incidents"] jc-severity .jc-sev-info')).not.toBeNull();
  });
});

// ---------------------------------------------------------------- silences

const silence = (id: string, over: Record<string, unknown> = {}) => ({ id, kind: 'Silence', comment: `c-${id}`, ruleKeys: [], service: 'shop', environment: null, host: null, maximumSeverity: null, allAlerts: false,
  startsAt: '2026-11-29T00:00:00Z', endsAt: '2099-01-01T00:00:00Z', repeatWeekly: false, active: true, createdBy: 'erin', createdAt: '2026-11-29T00:00:00Z', cancelledAt: null, cancelledBy: null, held: 0, subjectKeys: [], ...over });

async function openSilences(role: Role, api: Handlers = {}, inputs: Record<string, string> = {}, extra: Record<string, unknown> = {}) {
  const s = setup({ silences: () => page([]), createSilence: () => of({}), ...api }, role, extra);
  const fixture = TestBed.createComponent(SilencesPage);
  for (const [k, v] of Object.entries(inputs)) fixture.componentRef.setInput(k, v);
  await flush(fixture);
  // The New form is behind its header button (page composition): open it, as a user would.
  if (!fixture.nativeElement.querySelector('[data-testid="silence-form"]')) { (fixture.nativeElement.querySelector('[data-testid="silence-new"]') as HTMLElement | null)?.click(); await flush(fixture); }
  return { fixture, ...s };
}
const field = (f: Fx, name: string) => (f.nativeElement.querySelector(`input[name="${name}"]`) as HTMLInputElement).value;

describe('silences page (UX2 R)', () => {
  it('the action column header has a hidden label, so no header is empty', async () => {
    const { fixture } = await openSilences('operator');
    const headers = all(fixture, '[data-testid="silences"] th');
    expect(headers.every(h => text(h) !== '')).toBe(true);
    expect(text(headers[headers.length - 1])).toBe('Actions');
    expect(headers[headers.length - 1].querySelector('.jc-sr-only')).not.toBeNull();
  });

  it('a navigation to the same page with other query parameters fills the form again (carried item 2)', async () => {
    const { fixture } = await openSilences('operator', {}, { rule: 'error-rate', service: 'shop', environment: 'prod' });
    expect(field(fixture, 'rules')).toBe('error-rate');
    expect(text(q(fixture, 'silence-scope-rule'))).toContain('Only error-rate on shop');
    fixture.componentRef.setInput('rule', 'latency');
    fixture.componentRef.setInput('service', 'cart');
    fixture.componentRef.setInput('environment', 'stage');
    await flush(fixture);
    expect(field(fixture, 'rules')).toBe('latency');
    expect(field(fixture, 'service')).toBe('cart');
    expect(field(fixture, 'environment')).toBe('stage');
    expect(text(q(fixture, 'silence-scope-rule'))).toContain('Only latency on cart');
  });

  it('a tenant switch clears the form and drops rule, service, host and environment from the address (carried item 1)', async () => {
    const tenant = new BehaviorSubject({ id: 't1' });
    const { fixture } = await openSilences('operator', {}, { rule: 'error-rate', service: 'shop', environment: 'prod', host: 'h1' }, { tenant$: tenant.asObservable() });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    tenant.next({ id: 't2' });
    await flush(fixture);
    expect(field(fixture, 'rules')).toBe('');
    expect(q(fixture, 'silence-scope')).toBeNull();
    expect(navigate).toHaveBeenCalledTimes(1);
    const [commands, extras] = navigate.mock.calls[0];
    expect(commands).toEqual([]);
    expect(extras).toMatchObject({ queryParams: { rule: null, service: null, host: null, environment: null }, queryParamsHandling: 'merge', replaceUrl: true });
  });

  it('End now keeps the row guard until the list has reloaded (carried item 4)', async () => {
    const reload = new Subject<unknown>();
    let reads = 0;
    const { fixture, calls } = await openSilences('operator', { silences: () => (reads++ === 0 ? page([silence('s1')]) : reload), cancelSilence: () => of(undefined) });
    btn(fixture, 'silence-cancel-s1').click();
    await flush(fixture);
    btn(fixture, 'silence-cancel-s1-confirm').click();
    await tick(fixture);
    await tick(fixture);
    expect(calls['cancelSilence'].length).toBe(1);
    // Reload pending: the row is still shown, and neither button can fire a second DELETE.
    const first = q(fixture, 'silence-cancel-s1');
    const confirm = q(fixture, 'silence-cancel-s1-confirm') as HTMLButtonElement | null;
    expect(first ? (first as HTMLButtonElement).disabled : confirm!.disabled).toBe(true);
    reload.next({ items: [], nextCursor: null }); reload.complete();
    await flush(fixture);
    expect(q(fixture, 'silence-cancel-s1')).toBeNull();
  });
});

// ---------------------------------------------------------------- confirm (carried item 3)

describe('a confirm whose handler never shows busy closes (UX2 R, carried item 3)', () => {
  it('a request that fails at once (a synchronous failure) leaves the error and no open question', async () => {
    // busy goes up and down inside one tick, so the confirm never sees it true: it must still close.
    const { fixture, calls } = await openSilences('operator', { silences: () => page([silence('s1')]), cancelSilence: () => throwError(() => ({ status: 500, error: { title: 'Boom' } })) });
    btn(fixture, 'silence-cancel-s1').click();
    await flush(fixture);
    btn(fixture, 'silence-cancel-s1-confirm').click();
    await flush(fixture);
    await flush(fixture);
    expect(calls['cancelSilence'].length).toBe(1);
    expect(text(q(fixture, 'silence-cancel-error'))).toContain('Boom');
    expect(q(fixture, 'silence-cancel-s1-confirm')).toBeNull();
  });
});

// ---------------------------------------------------------------- rules

const DEFINITION = {
  key: 'mem', name: 'Memory', template: 'MetricThreshold', severity: 'Warning', enabled: true, service: '', environment: '', host: 'db-1', threshold: 0.9, recoveryThreshold: 0.8, minimumSamples: 10,
  schedule: '00:01:00', window: '00:05:00', forDuration: '00:02:00', recoveryDuration: '00:02:00', cooldown: '00:10:00', thresholdSource: { kind: 'Fixed', note: 'keep me' },
  metric: { name: 'system.memory.usage', kind: 'Gauge', aggregation: 'Avg', filters: [{ key: 'state', op: 'Equals', values: ['used'] }], subject: 'Host', comparison: 'Above' },
};
const rule = (over: Record<string, unknown> = {}) => ({ key: 'mem', name: 'Memory', template: 'MetricThreshold', severity: 'Warning', enabled: true, managedBy: 'api', etag: 'etag-1', loadedAt: '2026-11-29T00:00:00Z',
  definition: structuredClone(DEFINITION), ...over });

async function openRules(role: Role, rules: unknown[] | (() => Observable<unknown>), extra: { packs?: unknown[]; updateRule?: (...a: never[]) => Observable<unknown>; tenant?: BehaviorSubject<{ id: string }> } = {}) {
  const tenant = extra.tenant ?? new BehaviorSubject({ id: 't1' });
  const s = setup({
    rules: typeof rules === 'function' ? rules : () => page(rules), allAlerts: () => page([]), signalPacks: () => of(extra.packs ?? []),
    metrics: () => of({ truncated: false, items: [{ name: 'system.memory.usage', type: 'gauge', unit: 'By', description: '' }] }),
    ...(extra.updateRule ? { updateRule: extra.updateRule } : {}),
  }, role, { tenant$: tenant });
  const fixture = TestBed.createComponent(RulesPage);
  await flush(fixture);
  return { fixture, tenant, ...s };
}

describe('Rules page (UX2 R)', () => {
  it('shows the template by name with the key in its title, and the shared severity badge', async () => {
    const { fixture } = await openRules('admin', [rule({ template: 'LatencyP95', severity: 'Critical' })]);
    const cell = fixture.nativeElement.querySelector('[data-testid="rules"] tbody tr td:nth-child(2)') as HTMLElement;
    expect(text(cell)).toBe('Latency (p95)');
    expect(cell.title).toBe('LatencyP95');
    expect(fixture.nativeElement.querySelector('[data-testid="rules"] jc-severity .jc-sev-critical')).not.toBeNull();
  });

  it('an empty list says what to do by role, and no header is empty', async () => {
    const admin = await openRules('admin', []);
    expect(text(q(admin.fixture, 'rules-empty'))).toBe('No rules yet. New rule starts from a template.');
    const viewer = await openRules('viewer', []);
    expect(text(q(viewer.fixture, 'rules-empty'))).toBe('No rules yet. An admin creates rules.');
    const headers = all(viewer.fixture, '[data-testid="rules"] th');
    expect(headers.every(h => text(h) !== '')).toBe(true);
    expect(text(headers[headers.length - 1])).toBe('Actions');
  });

  describe('Disable and Enable', () => {
    it('Disable asks first, then sends the rule\'s whole definition with only enabled changed, and the row\'s etag', async () => {
      const { fixture, calls } = await openRules('admin', [rule()], { updateRule: () => of({}) });
      btn(fixture, 'rule-disable-mem').click();
      await flush(fixture);
      expect(text(fixture.nativeElement.querySelector('.jc-confirm'))).toContain('Stop evaluating Memory?');
      expect(calls['updateRule']).toBeUndefined();
      btn(fixture, 'rule-disable-mem-confirm').click();
      await flush(fixture);
      expect(calls['updateRule'].length).toBe(1);
      const [key, body, etag] = calls['updateRule'][0] as [string, Record<string, unknown>, string];
      expect(key).toBe('mem');
      expect(etag).toBe('etag-1');
      expect(body).toEqual({ ...DEFINITION, enabled: false });
      // Nothing of the definition was lost: the threshold source, the filters, the metric.
      expect(body['thresholdSource']).toEqual(DEFINITION.thresholdSource);
      expect((body['metric'] as { filters: unknown[] }).filters).toEqual(DEFINITION.metric.filters);
    });

    it('a double click on the confirm makes one PUT, and another row is not blocked meanwhile', async () => {
      const pending = new Subject<unknown>();
      const { fixture, calls } = await openRules('admin', [rule(), rule({ key: 'other', name: 'Other', definition: { ...DEFINITION, key: 'other' } })], { updateRule: () => pending });
      btn(fixture, 'rule-disable-mem').click();
      await flush(fixture);
      btn(fixture, 'rule-disable-mem-confirm').click();
      btn(fixture, 'rule-disable-mem-confirm').click();
      await flush(fixture);
      expect(calls['updateRule'].length).toBe(1);
      expect(btn(fixture, 'rule-disable-other').disabled).toBe(false);
      pending.next({}); pending.complete();
      await flush(fixture);
    });

    it('the row stays guarded until the list has reloaded', async () => {
      const reload = new Subject<unknown>();
      let reads = 0;
      const { fixture } = await openRules('admin', () => (reads++ === 0 ? page([rule()]) : reload), { updateRule: () => of({}) });
      btn(fixture, 'rule-disable-mem').click();
      await flush(fixture);
      btn(fixture, 'rule-disable-mem-confirm').click();
      await tick(fixture);
      await tick(fixture);
      const confirm = q(fixture, 'rule-disable-mem-confirm') as HTMLButtonElement | null;
      const first = q(fixture, 'rule-disable-mem') as HTMLButtonElement | null;
      expect(first ? first.disabled : confirm!.disabled).toBe(true);
      reload.next({ items: [rule({ enabled: false, etag: 'etag-2' })], nextCursor: null }); reload.complete();
      await flush(fixture);
      expect(q(fixture, 'rule-disable-mem')).toBeNull();
      expect(q(fixture, 'rule-enable-mem')).not.toBeNull();
    });

    it('a 412 says it changed, reloads the list and closes the confirm', async () => {
      const { fixture, calls } = await openRules('admin', [rule()], { updateRule: () => later(() => ({ status: 412, error: { title: 'Rule changed' } })) });
      btn(fixture, 'rule-disable-mem').click();
      await flush(fixture);
      btn(fixture, 'rule-disable-mem-confirm').click();
      await flush(fixture);
      await pause();
      await flush(fixture);
      await flush(fixture);
      expect(text(q(fixture, 'rule-action-error'))).toContain('changed since you loaded it');
      expect(calls['rules'].length).toBe(2);
      expect(q(fixture, 'rule-disable-mem-confirm')).toBeNull();
    });

    it('after a 412 the list is read again and shows the current rule from the server, whose etag the next Disable sends', async () => {
      let reads = 0;
      const current = rule({ name: 'Memory (edited)', etag: 'etag-2' });
      let attempt = 0;
      const { fixture, calls } = await openRules('admin', () => page(reads++ === 0 ? [rule()] : [current]),
        { updateRule: () => (attempt++ === 0 ? later(() => ({ status: 412, error: { title: 'Rule changed' } })) : of({})) });
      btn(fixture, 'rule-disable-mem').click();
      await flush(fixture);
      btn(fixture, 'rule-disable-mem-confirm').click();
      await flush(fixture);
      await pause();
      await flush(fixture);
      await flush(fixture);
      expect(text(q(fixture, 'rule-action-error'))).toContain('changed since you loaded it');
      expect(text(fixture.nativeElement.querySelector('[data-testid="rules"] tbody tr'))).toContain('Memory (edited)');
      btn(fixture, 'rule-disable-mem').click();
      await flush(fixture);
      btn(fixture, 'rule-disable-mem-confirm').click();
      await flush(fixture);
      expect((calls['updateRule'][1] as unknown[])[2]).toBe('etag-2');
    });

    it('Enable sends no question: one PUT with enabled true', async () => {
      const { fixture, calls } = await openRules('admin', [rule({ enabled: false, definition: { ...DEFINITION, enabled: false } })], { updateRule: () => of({}) });
      btn(fixture, 'rule-enable-mem').click();
      await flush(fixture);
      expect(calls['updateRule'].length).toBe(1);
      expect((calls['updateRule'][0][1] as { enabled: boolean }).enabled).toBe(true);
    });

    it('with its signal pack off, Enable is disabled and says why; Disable of an enabled rule still works', async () => {
      const packs = [{ name: 'host-metrics', version: 1, enabled: false, ruleTemplates: ['MetricThreshold'], features: [], metrics: [], attributes: [], scopes: [] }];
      const { fixture, calls } = await openRules('admin', [rule({ enabled: false })], { packs });
      const enable = btn(fixture, 'rule-enable-mem');
      expect(enable.disabled).toBe(true);
      expect(text(fixture.nativeElement.querySelector(`#${enable.getAttribute('aria-describedby')}`))).toContain('host-metrics signal pack is off');
      enable.click();
      await flush(fixture);
      expect(calls['updateRule']).toBeUndefined();
    });

    it('Disable and Enable wait while the list is being read, as Change does (no stale etag after a Save or a reload)', async () => {
      const reload = new Subject<unknown>();
      let reads = 0;
      const { fixture, calls } = await openRules('admin', () => (reads++ === 0 ? page([rule(), rule({ key: 'off', name: 'Off', enabled: false, definition: { ...DEFINITION, key: 'off' } })]) : reload),
        { updateRule: () => of({}) });
      (fixture.componentInstance as unknown as { data: { reload(): boolean } }).data.reload();   // any reload: a Save, a Retry
      await tick(fixture);
      expect(btn(fixture, 'rule-disable-mem').disabled).toBe(true);
      expect(btn(fixture, 'rule-enable-off').disabled).toBe(true);
      expect(btn(fixture, 'rule-edit-mem').disabled).toBe(true);
      btn(fixture, 'rule-enable-off').click();
      await tick(fixture);
      expect(calls['updateRule']).toBeUndefined();
      reload.next({ items: [rule({ etag: 'etag-2' })], nextCursor: null }); reload.complete();
      await flush(fixture);
      expect(btn(fixture, 'rule-disable-mem').disabled).toBe(false);
    });

    it('a tenant switch during the first read cancels it: the old rows never show, a new read is issued, and nothing can be disabled until it lands', async () => {
      const first = new Subject<unknown>();
      const second = new Subject<unknown>();
      let reads = 0;
      const tenant = new BehaviorSubject({ id: 't1' });
      const { calls } = setup({
        rules: () => (reads++ === 0 ? first : second), allAlerts: () => page([]), signalPacks: () => of([]), metrics: () => of({ truncated: false, items: [] }), updateRule: () => of({}),
      }, 'admin', { tenant$: tenant });
      const fixture = TestBed.createComponent(RulesPage);
      await tick(fixture);
      expect(reads).toBe(1);
      tenant.next({ id: 't2' });   // while the first read is still in flight
      await tick(fixture);
      expect(reads).toBe(2);
      first.next({ items: [rule({ key: 'old', name: 'Old tenant rule', definition: { ...DEFINITION, key: 'old' } })], nextCursor: null });
      first.complete();
      await tick(fixture);
      expect(text(fixture.nativeElement)).not.toContain('Old tenant rule');
      expect(q(fixture, 'rule-disable-old')).toBeNull();
      expect(calls['updateRule']).toBeUndefined();
      second.next({ items: [rule({ key: 'new', name: 'New tenant rule', definition: { ...DEFINITION, key: 'new' } })], nextCursor: null }); second.complete();
      await flush(fixture);
      expect(text(fixture.nativeElement)).toContain('New tenant rule');
      expect(btn(fixture, 'rule-disable-new').disabled).toBe(false);
    });

    it('a viewer sees both disabled with the admin reason, and makes no write', async () => {
      const { fixture, calls } = await openRules('viewer', [rule(), rule({ key: 'off', name: 'Off', enabled: false, definition: { ...DEFINITION, key: 'off' } })]);
      for (const id of ['rule-disable-mem', 'rule-enable-off']) {
        const b = btn(fixture, id);
        expect(b.disabled, id).toBe(true);
        expect(text(fixture.nativeElement.querySelector(`#${b.getAttribute('aria-describedby')}`))).toContain(ADMIN_REASON);
        b.click();
      }
      await flush(fixture);
      expect(calls['updateRule']).toBeUndefined();
    });

    it('an operator is not an admin: the same', async () => {
      const { fixture } = await openRules('operator', [rule()]);
      expect(btn(fixture, 'rule-disable-mem').disabled).toBe(true);
    });

    it('a rule from the file or the platform has no Disable or Enable', async () => {
      const { fixture } = await openRules('admin', [rule({ key: 'c', managedBy: 'config' }), rule({ key: 'p', managedBy: 'platform', enabled: false }), rule({ key: 'a' })]);
      expect(q(fixture, 'rule-disable-c')).toBeNull();
      expect(q(fixture, 'rule-enable-c')).toBeNull();
      expect(q(fixture, 'rule-disable-p')).toBeNull();
      expect(q(fixture, 'rule-enable-p')).toBeNull();
      expect(q(fixture, 'rule-disable-a')).not.toBeNull();
    });

    it('after a tenant switch mid-flight no old-tenant row appears, and the old answer is dropped', async () => {
      const pending = new Subject<unknown>();
      let tenantRules: unknown[] = [rule({ key: 'old', name: 'Old tenant rule', definition: { ...DEFINITION, key: 'old' } })];
      const tenant = new BehaviorSubject({ id: 't1' });
      const { fixture, calls } = await openRules('admin', () => page(tenantRules), { updateRule: () => pending, tenant });
      btn(fixture, 'rule-disable-old').click();
      await flush(fixture);
      btn(fixture, 'rule-disable-old-confirm').click();
      await flush(fixture);
      tenantRules = [rule({ key: 'new', name: 'New tenant rule', definition: { ...DEFINITION, key: 'new' } })];
      tenant.next({ id: 't2' });
      await flush(fixture);
      await flush(fixture);
      // The old tenant's request fails after the switch (a 412 of the old tenant's etag): its message is not this tenant's.
      pending.error({ status: 412, error: { title: 'Rule changed' } });
      await flush(fixture);
      await flush(fixture);
      expect(text(fixture.nativeElement)).not.toContain('Old tenant rule');
      expect(text(fixture.nativeElement)).toContain('New tenant rule');
      expect(q(fixture, 'rule-action-error')).toBeNull();
      expect(calls['updateRule'].length).toBe(1);
    });
  });
});

// ---------------------------------------------------------------- rule editor

async function openEditor(role: Role = 'admin', over: Record<string, unknown> = {}, testid = 'rule-edit-mem') {
  const ctx = await openRules(role, [rule(over)], { updateRule: () => of({}) });
  q(ctx.fixture, testid)!.click();
  await flush(ctx.fixture);
  await flush(ctx.fixture);
  return ctx;
}
const durationOf = (f: Fx, name: string) => ({ value: (f.nativeElement.querySelector(`input[name="${name}"]`) as HTMLInputElement).value });
const unitOf = (f: Fx, label: string) => (f.nativeElement.querySelector(`select[aria-label="${label} unit"]`) as HTMLSelectElement).value;
const typeInto = async (f: Fx, name: string, value: string) => {
  const input = f.nativeElement.querySelector(`input[name="${name}"]`) as HTMLInputElement;
  input.value = value;
  input.dispatchEvent(new Event('input'));
  await flush(f);
};
const esc = async (f: Fx, target?: Element | null) => {
  const el = target ?? f.nativeElement.querySelector('[data-testid="rule-form"] input:not([disabled])') ?? f.nativeElement.querySelector('[data-testid="rule-form"]')!;
  el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
  await flush(f);
  await flush(f);
};

describe('rule editor durations (UX2 R)', () => {
  it('shows each stored duration in its largest exact unit', async () => {
    const { fixture } = await openEditor();
    expect(durationOf(fixture, 'for').value).toBe('2');
    expect(unitOf(fixture, 'Fire after')).toBe('min');
    expect(unitOf(fixture, 'Window')).toBe('min');
    expect(unitOf(fixture, 'Cooldown')).toBe('min');
    expect(durationOf(fixture, 'cooldown').value).toBe('10');
  });

  it('a rule saved with nothing changed sends the same definition (no drift)', async () => {
    const { fixture, calls } = await openEditor();
    btn(fixture, 'rule-save').click();
    await flush(fixture);
    const body = calls['updateRule'][0][1] as Record<string, unknown>;
    for (const k of ['schedule', 'window', 'forDuration', 'recoveryDuration', 'cooldown']) expect(body[k], k).toBe((DEFINITION as Record<string, unknown>)[k]);
  });

  it('typing 1.5 minutes sends 00:01:30, and an empty or bad field is refused, not sent as zero', async () => {
    const { fixture, calls } = await openEditor();
    await typeInto(fixture, 'window', '1.5');
    btn(fixture, 'rule-save').click();
    await flush(fixture);
    expect((calls['updateRule'][0][1] as { window: string }).window).toBe('00:01:30');

    const second = await openEditor();
    await typeInto(second.fixture, 'window', '');
    btn(second.fixture, 'rule-save').click();
    await flush(second.fixture);
    expect(second.calls['updateRule']).toBeUndefined();
    expect(text(second.fixture.nativeElement)).toContain('Window: enter how long.');
  });
});

describe('rule editor Esc and focus (UX2 R)', () => {
  it('Esc on a pristine form closes it and focus returns to the control that opened it', async () => {
    const { fixture } = await openEditor();
    expect(q(fixture, 'rule-form')).not.toBeNull();
    await esc(fixture);
    expect(q(fixture, 'rule-form')).toBeNull();
    expect(document.activeElement).toBe(q(fixture, 'rule-edit-mem'));
  });

  it('Esc closes a New rule form back to New rule', async () => {
    const { fixture } = await openEditor('admin', {}, 'rule-new');
    await esc(fixture);
    expect(q(fixture, 'rule-form')).toBeNull();
    expect(document.activeElement).toBe(q(fixture, 'rule-new'));
  });

  it('Esc on a form with typed input asks; Keep editing keeps the values, Discard closes', async () => {
    const { fixture } = await openEditor();
    await typeInto(fixture, 'name', 'Memory (renamed)');
    await esc(fixture);
    expect(q(fixture, 'rule-form')).not.toBeNull();
    expect(text(fixture.nativeElement.querySelector('.jc-confirm'))).toContain('Discard your changes?');
    expect(q(fixture, 'rule-cancel-keep')!.textContent).toContain('Keep editing');

    await esc(fixture, q(fixture, 'rule-cancel-keep'));   // Esc again keeps editing
    expect(q(fixture, 'rule-form')).not.toBeNull();
    expect((fixture.nativeElement.querySelector('input[name="name"]') as HTMLInputElement).value).toBe('Memory (renamed)');
    expect(fixture.nativeElement.querySelector('.jc-confirm')).toBeNull();

    await esc(fixture);
    q(fixture, 'rule-cancel-keep')!.click();
    await flush(fixture);
    expect((fixture.nativeElement.querySelector('input[name="name"]') as HTMLInputElement).value).toBe('Memory (renamed)');

    await esc(fixture);
    q(fixture, 'rule-cancel-confirm')!.click();
    await flush(fixture);
    await flush(fixture);
    expect(q(fixture, 'rule-form')).toBeNull();
    expect(document.activeElement).toBe(q(fixture, 'rule-edit-mem'));
  });

  it('an Esc pressed right after typing, before a render, still asks and keeps the input', async () => {
    const { fixture } = await openEditor();
    const input = fixture.nativeElement.querySelector('input[name="name"]') as HTMLInputElement;
    input.value = 'quick';
    input.dispatchEvent(new Event('input'));
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));   // no render in between
    await flush(fixture);
    expect(q(fixture, 'rule-form')).not.toBeNull();
    expect(q(fixture, 'rule-cancel-confirm')).not.toBeNull();
    expect(input.value).toBe('quick');
  });

  it('Cancel asks too once something is typed, and a plain Cancel closes a pristine form', async () => {
    const pristine = await openEditor();
    q(pristine.fixture, 'rule-cancel')!.click();
    await flush(pristine.fixture);
    expect(q(pristine.fixture, 'rule-form')).toBeNull();

    const dirty = await openEditor();
    await typeInto(dirty.fixture, 'name', 'x');
    q(dirty.fixture, 'rule-cancel')!.click();
    await flush(dirty.fixture);
    expect(q(dirty.fixture, 'rule-form')).not.toBeNull();
    expect(q(dirty.fixture, 'rule-cancel-confirm')).not.toBeNull();
  });

  it('a form someone only views closes on Esc even though nothing can be typed', async () => {
    const { fixture } = await openEditor('viewer', {}, 'rule-view-mem');
    await esc(fixture);
    expect(q(fixture, 'rule-form')).toBeNull();
  });

  it('an Esc that an open select already handled does not close the form', async () => {
    const { fixture } = await openEditor();
    const input = fixture.nativeElement.querySelector('[data-testid="rule-form"] input') as HTMLElement;
    const event = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    event.preventDefault();
    input.dispatchEvent(event);
    await flush(fixture);
    expect(q(fixture, 'rule-form')).not.toBeNull();
  });
});
