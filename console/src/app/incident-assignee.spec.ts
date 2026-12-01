import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { IncidentPage } from '../../projects/juice-js/observability/src/lib/pages/incident.page';
import { IncidentsPage } from '../../projects/juice-js/observability/src/lib/pages/incidents.page';
import { TimelinePage } from '../../projects/juice-js/observability/src/lib/pages/timeline.page';
import { ASSIGN_TO_ME, IncidentAssignmentApi, assignBody, assigneeChoices, assigneeLabel, assigneeQuery } from '../../projects/juice-js/observability/src/lib/core/incident-assignment-api';

// Hardening H1 (W-30): the incident assignee in the Console. Names are text, "Assign to me" needs no directory, "Mine" filters the list by `me`.

type Calls = Record<string, unknown[][]>;
type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;

function fake(handlers: Handlers, calls: Calls) {
  return new Proxy({}, {
    get: (_, name: string) => (...args: unknown[]) => {
      (calls[name] ??= []).push(args);
      return (handlers[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY;
    },
  });
}

function setup(api: Handlers, assignment: Handlers, operate = true) {
  const calls: Calls = {};
  const assignCalls: Calls = {};
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake(api, calls) },
      { provide: IncidentAssignmentApi, useValue: fake(assignment, assignCalls) },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => operate },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => operate },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  return { calls, assignCalls };
}

type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const q = (f: Fx, testid: string) => f.nativeElement.querySelector(`[data-testid="${testid}"]`) as HTMLElement | null;

const incident = (extra: Record<string, unknown> = {}) => ({
  id: 'i1', title: 'Checkout is failing', severity: 'Critical', state: 'Investigating', createdBy: 'erin', createdAt: '2026-11-30T10:00:00Z', updatedAt: '2026-11-30T10:05:00Z',
  resolvedAt: null, assignee: null, assignedAt: null, ...extra,
});
const detail = (extra: Record<string, unknown> = {}) => ({ incident: incident(extra), alerts: [], events: [], openAlerts: 0 });

async function openIncident(extra: Record<string, unknown>, assignment: Handlers = {}, events: unknown[] = [], operate = true) {
  const { calls, assignCalls } = setup(
    { incident: () => of({ ...detail(extra), events }) },
    { assignees: () => of([{ subject: 'op-1', name: 'Olga' }]), assign: () => of(incident()), ...assignment }, operate);
  const fixture = TestBed.createComponent(IncidentPage);
  fixture.componentRef.setInput('id', 'i1');
  await flush(fixture);
  await flush(fixture);
  return { fixture, calls, assignCalls };
}

describe('incident assignee (H1)', () => {
  it('assignee_name_rendered_as_text', async () => {
    const hostile = '<img src=x onerror="document.title=1"><b>Bob</b>';
    const { fixture } = await openIncident({ assignee: { subject: 's-1', name: hostile }, assignedAt: '2026-11-30T10:01:00Z' }, {},
      [{ at: '2026-11-30T10:01:00Z', actor: 'erin', type: 'assigned', from: null, to: null, text: hostile, alertId: null }]);

    expect(q(fixture, 'incident-assignee-name')!.textContent).toContain(hostile);
    expect(fixture.nativeElement.querySelector('img')).toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="incident-assignee-name"] b')).toBeNull();
    // The event line says it too, as text.
    expect(q(fixture, 'incident-events')!.textContent).toContain(`Assigned to ${hostile}`);
    expect(q(fixture, 'incident-events')!.querySelector('img')).toBeNull();
  });

  it('assign_to_me_without_directory', async () => {
    // The directory is empty (the inbox is off) and the viewer-side call fails: "Assign to me" is still there, and sends `me`.
    const { fixture, assignCalls } = await openIncident({}, { assignees: () => of([]) });

    const choices = fixture.nativeElement.querySelector('[data-testid="incident-assignee-select"]');
    expect(choices).not.toBeNull();
    q(fixture, 'incident-assign-me')!.click();
    await flush(fixture);

    expect(assignCalls['assign']).toEqual([['i1', 'me']]);
  });

  it('a viewer neither asks for the directory nor is refused text it cannot read: the assign form is there, disabled, with the role it needs', async () => {
    const { fixture, assignCalls } = await openIncident({}, {}, [], false);
    expect(assignCalls['assignees']).toBeUndefined();
    expect((q(fixture, 'incident-assign') as HTMLButtonElement).disabled).toBe(true);
    expect((q(fixture, 'incident-assign-me') as HTMLButtonElement).disabled).toBe(true);
    expect(q(fixture, 'incident-assign-me')!.getAttribute('aria-describedby')).toBe('incident-assign-needs-role');
    expect(fixture.nativeElement.querySelector('#incident-assign-needs-role')!.textContent).toContain('Needs the operator or admin role.');
    expect(q(fixture, 'incident-assignee-name')).not.toBeNull();   // who it is assigned to still reads
  });

  it('a resolved incident offers no assignment', async () => {
    const { fixture } = await openIncident({ state: 'Resolved', resolvedAt: '2026-11-30T11:00:00Z', assignee: { subject: 's-1', name: 'Olga' } });
    expect(q(fixture, 'incident-assignee-name')!.textContent).toContain('Olga');
    expect(q(fixture, 'incident-assign')).toBeNull();
    expect(q(fixture, 'incident-assign-me')).toBeNull();
  });

  it('a refused assignment shows the role it needs', async () => {
    const { fixture } = await openIncident({}, { assign: () => new Observable(s => s.error({ status: 403 })) });
    q(fixture, 'incident-assign-me')!.click();
    await flush(fixture);
    expect(q(fixture, 'incident-assign-error')!.textContent).toContain('operator or admin');
  });

  it('mine_filter', async () => {
    const { calls } = setup({ incidents: () => of({ items: [incident({ assignee: { subject: 's-1', name: 'Erin' } }), incident({ id: 'i2' })], nextCursor: null }) }, {});
    const fixture = TestBed.createComponent(IncidentsPage);
    await flush(fixture);
    expect(calls['incidents'][0]).toEqual([{ state: '' }]);   // everything
    const cells = Array.from(fixture.nativeElement.querySelectorAll('[data-testid="incident-assignee-cell"]')).map(c => (c as HTMLElement).textContent!.trim());
    expect(cells).toEqual(['Erin', '—']);

    (q(fixture, 'incidents-mine')!.querySelector('input') as HTMLInputElement).click();
    await flush(fixture);
    expect(calls['incidents'].at(-1)).toEqual([{ state: '', assignee: 'me' }]);
  });

  it('the Timeline links an incident entry to the incident, as text', async () => {
    const { calls } = setup({ timeline: () => of({ from: '', to: '', truncated: false, entries: [
      { at: '2026-11-30T10:00:00Z', type: 'incident', title: 'Incident opened: <b>x</b>', detail: 'by erin', state: 'Open', id: 'i1', serviceId: null, environment: null },
    ] }) }, {});
    const fixture = TestBed.createComponent(TimelinePage);
    await flush(fixture);
    expect(calls['timeline']).toBeDefined();
    const link = q(fixture, 'timeline-incident') as HTMLAnchorElement;
    expect(link.textContent).toBe('Incident opened: <b>x</b>');
    expect(link.getAttribute('href')).toContain('incidents/i1');
    expect(fixture.nativeElement.querySelector('b')).toBeNull();
    expect(fixture.nativeElement.textContent).toContain('Incident');
  });

  it('pure helpers: choices, body, label and query', () => {
    const olga = { subject: 'op-1', name: 'Olga' };
    expect(assigneeChoices([olga], null).map(c => c.value)).toEqual(['', ASSIGN_TO_ME, 'op-1']);
    // A current assignee the directory lacks still shows.
    expect(assigneeChoices([olga], { subject: 'gone-1', name: 'Gone' }).map(c => c.label)).toEqual(['Unassigned', 'Assign to me', 'Olga', 'Gone']);
    expect(assignBody('')).toEqual({ subject: null });
    expect(assignBody('me')).toEqual({ subject: 'me' });
    expect(assigneeLabel(incident({ assignee: olga }))).toBe('Olga');
    expect(assigneeLabel(incident())).toBe('—');
    expect(assigneeQuery(true)).toEqual({ assignee: 'me' });
    expect(assigneeQuery(false)).toEqual({});
  });
});
