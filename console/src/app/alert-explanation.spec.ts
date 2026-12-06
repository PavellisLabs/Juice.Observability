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

describe('the rules file\'s templates read as conditions, not as 0 and a dash', () => {
  const file = (key: string, name: string, template: string, definition: Record<string, unknown>) =>
    ({ key, name, template, severity: 'Critical', enabled: true, managedBy: 'config', etag: 'e', definition });
  const rules = [file('sd', 'Service down', 'ServiceDown', { threshold: 0, recoveryThreshold: 0 }), file('st', 'Scrape target down', 'ScrapeTargetDown', { threshold: 0 }),
    file('hs', 'Platform health stalled', 'HealthStalled', { threshold: 5, recoveryThreshold: 1 })];
  const open = async () => {
    providers({ rules: () => of({ items: rules, nextCursor: null }), allAlerts: () => of({ items: [], nextCursor: null }), signalPacks: () => of([]) });
    const f = TestBed.createComponent(RulesPage);
    await settle(f);
    return f;
  };
  const cells = (f: { nativeElement: HTMLElement }, row: number) => [...f.nativeElement.querySelectorAll('[data-testid="rules"] tbody tr')[row].querySelectorAll('td')].map(td => td.textContent!.trim());

  it('says what the numbers mean, with their unit', async () => {
    const f = await open();
    expect(cells(f, 0).slice(3, 5)).toEqual(['Offline', 'Telemetry returns']);
    expect(cells(f, 1).slice(3, 5)).toEqual(['up = 0', 'A scrape succeeds']);
    expect(cells(f, 2).slice(3, 5)).toEqual(['5 min', '1 min']);
  });

  it('shows the template by name when viewed, and says why a new rule cannot take these', async () => {
    const f = await open();
    (f.nativeElement.querySelector('[data-testid="rule-view-sd"]') as HTMLElement).click();
    await settle(f);
    expect(f.nativeElement.querySelector('[data-testid="rule-template"]')!.textContent).toContain('Service down');
    expect(f.nativeElement.querySelector('[data-testid="rule-template-note"]')).toBeNull();
    (f.nativeElement.querySelector('[data-testid="rule-new"]') as HTMLElement).click();
    await settle(f);
    expect(f.nativeElement.querySelector('[data-testid="rule-template-note"]')!.textContent).toContain('rules file');
    expect(f.nativeElement.querySelector('[data-testid="rule-template"]')!.getAttribute('data-options')).not.toContain('ServiceDown');
  });
});

describe('#215: a scrape target alert says what its subject health means', () => {
  const service = (template: string) => detail({ evidence: { template },
    alert: { ...detail({}).alert, subjectId: 's1', rule: 'scrape-target-down' } });

  it('explains the health card and offers no Error traces; another template keeps both as before', async () => {
    const scrape = await alertPage(service('ScrapeTargetDown'));
    expect(text(scrape, 'alert-health-scope')).toContain("its Prometheus scrape target, which the Collector can't scrape");
    expect(text(scrape, 'alert-actions')).toContain('Investigate');
    expect(text(scrape, 'alert-actions')).not.toContain('Error traces');
    const errors = await alertPage(service('ErrorRate'));
    expect(text(errors, 'alert-health-scope')).toBeNull();
    expect(text(errors, 'alert-actions')).toContain('Error traces');
  });
});
