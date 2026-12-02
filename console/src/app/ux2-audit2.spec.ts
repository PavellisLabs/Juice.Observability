import { ErrorHandler } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, Subject, of } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { AlertsPage } from '../../projects/juice-js/observability/src/lib/pages/alerts.page';
import { IncidentAssignmentApi } from '../../projects/juice-js/observability/src/lib/core/incident-assignment-api';

// UX audit 2, core fixes: one describe per finding id.

type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;
type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
type Role = 'viewer' | 'operator' | 'admin';

const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const q = (f: Fx, testid: string) => f.nativeElement.querySelector(`[data-testid="${testid}"]`) as HTMLElement | null;
const all = (f: Fx, selector: string) => Array.from(f.nativeElement.querySelectorAll(selector)) as HTMLElement[];
const text = (el: Element | null | undefined) => (el?.textContent ?? '').replace(/\s+/g, ' ').trim();
const page = <T>(items: T[]) => of({ items, nextCursor: null });

function setup(api: Handlers, role: Role = 'admin') {
  const fake = new Proxy({}, {
    get: (_t, name: string) => (...args: unknown[]) => (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY,
  });
  const assignment = new Proxy({}, { get: (_, name: string) => () => (name === 'assignees' ? of([]) : EMPTY) });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake }, { provide: IncidentAssignmentApi, useValue: assignment },
      { provide: ErrorHandler, useValue: { handleError: () => { /* ignore */ } } },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => role !== 'viewer' },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => role === 'admin' },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
}

const alertRow = (over: Record<string, unknown> = {}) => ({ id: 'a1', rule: 'error-rate', subjectKey: 'service:demo-shop/payments@production', subjectType: 'service', severity: 'Warning',
  state: 'Firing', noData: false, lastValue: 0.4307692307692308, firedAt: null, acknowledgedBy: null, ...over });
const rule = (key: string, template: string) => ({ key, name: key, template, severity: 'Warning', enabled: true, definition: {}, loadedAt: '', managedBy: 'file', etag: 'x' });

describe('r2-alerts-value: the Alerts list shows the value in the rule template unit', () => {
  it('an ErrorRate value is a percentage with 3 significant digits, not 0.4307692307692308', async () => {
    setup({ alerts: () => page([alertRow(), alertRow({ id: 'a2', rule: 'lat', lastValue: 1500 })]), rules: () => page([rule('error-rate', 'ErrorRate'), rule('lat', 'LatencyP95')]) });
    const f = TestBed.createComponent(AlertsPage);
    await flush(f);
    const cells = all(f, 'tbody tr').map(r => text(r.children[4]));
    expect(cells).toEqual(['43.1 %', '1.50 s']);
  });

  it('without the rules the number is still rounded, and a missing value is a dash', async () => {
    setup({ alerts: () => page([alertRow(), alertRow({ id: 'a2', lastValue: null })]) });
    const f = TestBed.createComponent(AlertsPage);
    await flush(f);
    expect(all(f, 'tbody tr').map(r => text(r.children[4]))).toEqual(['0.431', '—']);
  });
});

// Keep the unused-import guard quiet for helpers later describes use.
void [Subject, q];
