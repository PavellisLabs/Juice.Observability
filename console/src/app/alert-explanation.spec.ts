import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { BehaviorSubject, EMPTY, Observable, of } from 'rxjs';
import { ApiService, AlertDetail, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { AlertPage } from '../../projects/juice-js/observability/src/lib/pages/alert.page';
import { RulesPage } from '../../projects/juice-js/observability/src/lib/pages/rules.page';

const detail = (extra: Partial<AlertDetail>, noData = false): AlertDetail => ({
  alert: { id: 'a1', rule: 'service-error-rate', subjectKey: 'service:api@prod', subjectType: 'service', subjectId: null, environment: null, severity: 'Warning', state: 'Firing',
    breachStartedAt: null, firedAt: null, resolvedAt: null, lastEvaluatedAt: '2026-12-04T01:00:00Z', lastValue: null, noData, acknowledgedAt: null, acknowledgedBy: null },
  evidence: {}, acknowledgeComment: null, history: [], subjectHealth: [], links: [], ...extra,
} as AlertDetail);

const providers = (api: Record<string, () => Observable<unknown>>) => {
  const fake = new Proxy({}, { get: (_, name: string) => name === 'tenant$' ? new BehaviorSubject({ id: 't1' }) : api[name] ?? (() => EMPTY) });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => true }, { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => true },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
};

const settle = async (f: { detectChanges(): void; whenStable(): Promise<unknown> }) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const text = (el: HTMLElement, testid: string) => el.querySelector(`[data-testid="${testid}"]`)?.textContent ?? null;

async function alertPage(d: AlertDetail) {
  providers({ alert: () => of(d), alertNotifications: () => of({ correlationKey: 'alert:a1', silences: [], incidents: [] }) });
  const f = TestBed.createComponent(AlertPage);
  f.componentRef.setInput('id', 'a1');
  await settle(f);
  return f.nativeElement as HTMLElement;
}

describe('an alert says why it fired and when it resolves', () => {
  it('shows the sentences as text, markup inert', async () => {
    const page = await alertPage(detail({ explanation: { why: 'api failed <img src=x onerror=alert(1)> of 4 requests', resolves: 'It resolves <b>soon</b>.' } }));
    expect(text(page, 'alert-why')).toBe('api failed <img src=x onerror=alert(1)> of 4 requests');
    expect(text(page, 'alert-resolves')).toBe('It resolves <b>soon</b>.');
    expect(page.querySelector('[data-testid="alert-why"] img, [data-testid="alert-resolves"] b')).toBeNull();
  });

  it('keeps the old no-data line when an older API sends no explanation', async () => {
    const page = await alertPage(detail({}, true));
    expect(text(page, 'alert-why')).toBeNull();
    expect(page.textContent).toContain('no data at the last evaluation: state kept');
  });
});

describe('the rules page shows each rule\'s condition', () => {
  it('under the key, from condition.why', async () => {
    const rule = { key: 'r1', name: 'R1', template: 'ErrorRate', severity: 'Warning', enabled: true, managedBy: 'api', etag: 'e', definition: {},
      condition: { why: 'a service failed N of M requests, above 5 %, for 2 min.', resolves: 'It resolves.' } };
    providers({ rules: () => of({ items: [rule], nextCursor: null }), allAlerts: () => of({ items: [], nextCursor: null }), signalPacks: () => of([]) });
    const f = TestBed.createComponent(RulesPage);
    await settle(f);
    expect(text(f.nativeElement, 'rule-condition-r1')).toBe('a service failed N of M requests, above 5 %, for 2 min.');
  });
});
