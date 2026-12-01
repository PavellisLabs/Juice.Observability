import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { BehaviorSubject, EMPTY, Observable, of } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { RulesPage } from '../../projects/juice-js/observability/src/lib/pages/rules.page';

// UX1 slice D: rule numbers carry their unit, the editor reads its seconds fields back, and a viewer sees New rule disabled with the reason.
const page = <T>(items: T[]) => of({ items, nextCursor: null });
const def = (over: object = {}) => ({ schedule: '00:01:00', window: '00:05:00', forDuration: '00:02:00', recoveryDuration: '00:02:00', cooldown: '00:10:00', minimumSamples: 10, ...over });
const rule = (over: object) => ({ key: 'r', name: 'R', template: 'ErrorRate', severity: 'Warning', enabled: true, managedBy: 'api', etag: 'e', definition: def(), ...over });
const alertOf = (over: object) => ({ id: 'a1', state: 'firing', subjectKey: 'shop/api', rule: 'r', lastValue: 0.5, lastEvaluatedAt: null, ...over });

type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const id = (f: Fx, testid: string) => f.nativeElement.querySelector(`[data-testid="${testid}"]`) as HTMLElement | null;
const text = (el: Element | null) => (el?.textContent ?? '').replace(/\s+/g, ' ').trim();

async function open(rules: object[], alerts: object[] = [], opts: { admin?: boolean; metrics?: () => Observable<unknown> } = {}) {
  const api: Record<string, (...args: never[]) => Observable<unknown>> = {
    rules: () => page(rules), allAlerts: () => page(alerts), signalPacks: () => of([]),
    metrics: opts.metrics ?? (() => of({ truncated: false, items: [{ name: 'queue.depth', type: 'gauge', unit: '{items}', description: '' }, { name: 'http.duration', type: 'histogram', unit: 'ms', description: '' }] })),
  };
  const fake = new Proxy({}, {
    get: (_, name: string) => name === 'tenant$' ? new BehaviorSubject({ id: 't1' }) : (...args: unknown[]) => (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY,
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => opts.admin ?? true },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => true },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  const f = TestBed.createComponent(RulesPage);
  await flush(f);
  return f;
}
const cells = (f: Fx, row = 0) => Array.from(f.nativeElement.querySelectorAll('[data-testid="rules"] tbody tr')[row].querySelectorAll('td')).map(td => text(td));
// Rule, Template, Severity, Threshold, Recovery, Wait, Open alerts, Last evaluation, actions
const [THRESHOLD, RECOVERY, WAIT, OPEN] = [3, 4, 5, 6];

describe('rule numbers in the rules table', () => {
  it('shows an ErrorRate threshold as a percentage, its wait in words, and an open alert value with its unit', async () => {
    const f = await open([rule({ definition: def({ threshold: 0.05, recoveryThreshold: 0.02 }) })], [alertOf({ lastValue: 0.49910873440285203 })]);
    const c = cells(f);
    expect(c[THRESHOLD]).toBe('5 %');
    expect(c[RECOVERY]).toBe('2 %');
    expect(c[WAIT]).toBe('2 m 00 s');
    expect(c[OPEN]).toContain('= 49.9 %');
  });

  it('shows LatencyP95 1000 and 800 as 1.00 s and 800 ms', async () => {
    const f = await open([rule({ template: 'LatencyP95', definition: def({ threshold: 1000, recoveryThreshold: 800 }) })]);
    expect(cells(f)[THRESHOLD]).toBe('1.00 s');
    expect(cells(f)[RECOVERY]).toBe('800 ms');
  });

  it('shows a missing threshold, recovery and wait as a dash, and an alert without a value as "no data"', async () => {
    const f = await open([rule({ definition: { ...def(), forDuration: undefined } })], [alertOf({ lastValue: null })]);
    const c = cells(f);
    expect([c[THRESHOLD], c[RECOVERY], c[WAIT]]).toEqual(['—', '—', '—']);
    expect(c[OPEN]).toContain('no data');
  });

  it('counts for count templates, the burn rate for SloBurn', async () => {
    const f = await open([rule({ key: 'c', template: 'MediatorErrors', definition: def({ threshold: 12345 }) }), rule({ key: 'b', template: 'SloBurn', definition: def({ threshold: 14.4 }) })]);
    expect(cells(f, 0)[THRESHOLD]).toBe('12,345');
    expect(cells(f, 1)[THRESHOLD]).toBe('14.4×');
  });

  it('takes a MetricThreshold unit from the metric catalog, and shows three significant digits when the metric is unknown', async () => {
    const metric = (name: string) => ({ name, kind: 'Gauge', aggregation: 'Last', filters: [], subject: 'Service', comparison: 'Above' });
    const f = await open([
      rule({ key: 'k', template: 'MetricThreshold', definition: def({ threshold: 3.14159, metric: metric('queue.depth') }) }),
      rule({ key: 'u', template: 'MetricThreshold', definition: def({ threshold: 3.14159, metric: metric('no.such.metric') }) }),
      rule({ key: 'm', template: 'MetricThreshold', definition: def({ threshold: 250, metric: metric('http.duration') }) }),
    ]);
    expect(cells(f, 0)[THRESHOLD]).toBe('3.14 items');
    expect(cells(f, 1)[THRESHOLD]).toBe('3.14');
    expect(cells(f, 2)[THRESHOLD]).toBe('250 ms');
  });

  it('still lists the rules, unit-less, when the metric catalog fails or is empty', async () => {
    const f = await open([rule({ template: 'MetricThreshold', definition: def({ threshold: 7, metric: { name: 'queue.depth' } }) })], [],
      { metrics: () => new Observable(s => s.error({ status: 500 })) });
    expect(id(f, 'rules')).not.toBeNull();
    expect(cells(f)[THRESHOLD]).toBe('7');
    expect(id(f, 'load-error')).toBeNull();
  });

  it('shows the last evaluation as a <time> with its exact time in the title', async () => {
    const f = await open([rule({})], [alertOf({ lastEvaluatedAt: '2026-11-30T13:48:50.0000000+00:00' })]);
    const t = f.nativeElement.querySelector('[data-testid="rules"] tbody time') as HTMLElement;
    expect(t.getAttribute('datetime')).toBe('2026-11-30T13:48:50.0000000+00:00');
    expect(t.getAttribute('title')).toMatch(/Nov 30.*(UTC|GMT)/);
  });
});

describe('New rule for a person who is not an admin', () => {
  it('is disabled and described by the admin reason', async () => {
    const f = await open([rule({})], [], { admin: false });
    const button = id(f, 'rule-new') as HTMLButtonElement;
    expect(button.disabled).toBe(true);
    const why = id(f, 'needs-role')!;
    expect(why.textContent).toContain('Needs the admin role.');
    expect(button.getAttribute('aria-describedby')).toBe(why.id);
    button.click();
    await flush(f);
    expect(id(f, 'rule-form')).toBeNull();
  });

  it('is enabled, with no reason, for an admin', async () => {
    const f = await open([rule({})], [], { admin: true });
    expect((id(f, 'rule-new') as HTMLButtonElement).disabled).toBe(false);
    expect(id(f, 'needs-role')).toBeNull();
    id(f, 'rule-new')!.click();
    await flush(f);
    expect(id(f, 'rule-form')).not.toBeNull();
  });
});

describe('the editor reads its seconds fields back', () => {
  const type = async (f: Fx, name: string, value: string) => {
    const input = f.nativeElement.querySelector(`input[name="${name}"]`) as HTMLInputElement;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    await flush(f);
  };

  it('shows a readout beside each field that follows what is typed, and copes with 0 and empty', async () => {
    const f = await open([rule({ definition: def({ threshold: 0.05 }) })]);
    id(f, 'rule-edit-r')!.click();
    await flush(f);
    expect(text(id(f, 'rule-readout-schedule'))).toBe('1 m 00 s');
    expect(text(id(f, 'rule-readout-window'))).toBe('5 m 00 s');
    expect(text(id(f, 'rule-readout-for'))).toBe('2 m 00 s');
    expect(text(id(f, 'rule-readout-recovery'))).toBe('2 m 00 s');
    expect(text(id(f, 'rule-readout-cooldown'))).toBe('10 m 00 s');
    // Window is "5 min": typing 90 with the unit set to seconds is 1 m 30 s.
    const unit = f.nativeElement.querySelector('select[aria-label="Window unit"]') as HTMLSelectElement;
    unit.value = 's';
    unit.dispatchEvent(new Event('change'));
    await flush(f);
    await type(f, 'window', '90');
    expect(text(id(f, 'rule-readout-window'))).toBe('1 m 30 s');
    await type(f, 'window', '0');
    expect(text(id(f, 'rule-readout-window'))).toBe('0 s');
    await type(f, 'window', '');
    expect(text(id(f, 'rule-readout-window'))).toBe('');
  });
});
