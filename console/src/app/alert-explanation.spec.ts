import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { BehaviorSubject, EMPTY, Observable, of } from 'rxjs';
import { ApiService, AlertDetail, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { AlertPage } from '../../projects/juice-js/observability/src/lib/pages/alert.page';
import { formatTime, reasonText } from '../../projects/juice-js/observability/src/lib/shared/format';
import { evidenceRows } from '../../projects/juice-js/observability/src/lib/shared/evidence';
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

describe('the alert page names its rule', () => {
  const rule = { key: 'service-error-rate', name: 'Service error rate', template: 'ErrorRate', severity: 'Warning', enabled: true, managedBy: 'config', etag: 'e', definition: {} };
  const open = async (rules: unknown[]) => {
    providers({ alert: () => of(detail({})), rules: () => of({ items: rules, nextCursor: null }), alertNotifications: () => of({ correlationKey: 'alert:a1', silences: [], incidents: [] }) });
    const f = TestBed.createComponent(AlertPage);
    f.componentRef.setInput('id', 'a1');
    await settle(f);
    return f.nativeElement as HTMLElement;
  };

  it('titles the page with the rule name and links to the rule', async () => {
    const page = await open([rule]);
    expect(text(page, 'alert-title')).toBe('Service error rate');
    const link = page.querySelector<HTMLAnchorElement>('[data-testid="alert-rule"]')!;
    expect(link.textContent).toBe('Service error rate');
    expect(link.getAttribute('href')).toContain('rule=service-error-rate');
  });

  it('keeps the key as the title, without a link, when the rule is gone', async () => {
    const page = await open([]);
    expect(text(page, 'alert-title')).toBe('service-error-rate');
    expect(page.querySelector('[data-testid="alert-rule"]')).toBeNull();
  });

  it('opens the rule on the rules page when its key is in the address', async () => {
    providers({ rules: () => of({ items: [rule], nextCursor: null }), allAlerts: () => of({ items: [], nextCursor: null }), signalPacks: () => of([]) });
    const f = TestBed.createComponent(RulesPage);
    f.componentRef.setInput('rule', 'service-error-rate');
    await settle(f);
    expect(f.nativeElement.querySelector('jc-rule-editor')).not.toBeNull();
  });
});

describe('the explanation reads like the rest of the page', () => {
  const at = formatTime('2026-12-04T22:44:00Z');

  it('shows the explainer\'s UTC times in the viewer\'s zone, and subject keys as names', () => {
    expect(reasonText('service:shop/api@prod is Offline: no telemetry since 2026-12-04 22:44 UTC (grace 5 min).'))
      .toBe(`shop/api · prod is Offline: no telemetry since ${at} (grace 5 min).`);
    expect(reasonText('made on 2026-12-04 22:44 UTC1')).toContain('UTC1');   // only a whole "UTC" word is a time
  });

  it('shows evidence times in the zone, the grace as a duration and the stalled age in minutes', () => {
    const rows = Object.fromEntries(evidenceRows({ template: 'HealthStalled', value: '5.07', lastEvidence: '2026-12-04T22:44:37Z', grace: '00:05:00' }).map(r => [r.key, r.value]));
    expect(rows['lastEvidence']).toBe(formatTime('2026-12-04T22:44:37Z', 'second'));
    expect(rows['grace']).toBe('5 m 00 s');
    expect(rows['value']).toBe('5.07 min');
  });
});
