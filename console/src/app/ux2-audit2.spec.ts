import { DependencyGraph } from '../../projects/juice-js/observability/src/lib/shared/dependency-graph';
import { By } from '@angular/platform-browser';
import { ErrorHandler } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, Subject, of, throwError } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS, provideJuiceObservability } from '@juice-js/observability';
import { AlertsPage } from '../../projects/juice-js/observability/src/lib/pages/alerts.page';
import { Component } from '@angular/core';
import { AlertPage } from '../../projects/juice-js/observability/src/lib/pages/alert.page';
import { TracePage } from '../../projects/juice-js/observability/src/lib/pages/trace.page';
import { OverviewPage } from '../../projects/juice-js/observability/src/lib/pages/overview.page';
import { ServicePage } from '../../projects/juice-js/observability/src/lib/pages/service.page';
import { PageHeader } from '@juice-js/layout';
import { Chart } from '../../projects/juice-js/observability/src/lib/shared/ui';
import { InstanceMetric } from '../../projects/juice-js/observability/src/lib/shared/telemetry';
import { IncidentsPage } from '../../projects/juice-js/observability/src/lib/pages/incidents.page';
import { TopologyPage } from '../../projects/juice-js/observability/src/lib/pages/topology.page';
import { ContextService } from '../../projects/juice-js/observability/src/lib/core/context.service';
import { IncidentAssignmentApi } from '../../projects/juice-js/observability/src/lib/core/incident-assignment-api';

vi.mock('cytoscape', () => {
  const stub: unknown = new Proxy(function () { /* callable */ }, { get: (_, k) => (k === 'then' ? undefined : stub), apply: () => stub });
  return { default: () => stub };
});
// These tests check layout, not drawing: a chart that gets its figures would otherwise load ECharts cold, seconds of
// module transform charged to a 5-second test (the Service charts test timed out under load).
vi.mock('echarts/core', () => ({ use: () => undefined, init: () => ({ setOption: () => undefined, resize: () => undefined, dispose: () => undefined }) }));
vi.mock('echarts/charts', () => ({ LineChart: {}, ScatterChart: {} }));
vi.mock('echarts/components', () => ({ GridComponent: {}, TooltipComponent: {}, LegendComponent: {}, MarkLineComponent: {}, MarkAreaComponent: {} }));
vi.mock('echarts/renderers', () => ({ SVGRenderer: {} }));

// UX audit 2, core fixes: one describe per finding id.

type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;
type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
type Role = 'viewer' | 'operator' | 'admin';

const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };
/** One render and a short wait: for a page whose request is still pending (whenStable would wait for it). */
const tick = async (f: Fx) => { f.detectChanges(); await new Promise(r => setTimeout(r, 20)); f.detectChanges(); };
const q = (f: Fx, testid: string) => f.nativeElement.querySelector(`[data-testid="${testid}"]`) as HTMLElement | null;
const all = (f: Fx, selector: string) => Array.from(f.nativeElement.querySelectorAll(selector)) as HTMLElement[];
const text = (el: Element | null | undefined) => (el?.textContent ?? '').replace(/\s+/g, ' ').trim();
const page = <T>(items: T[]) => of({ items, nextCursor: null });

function setup(api: Handlers, role: Role = 'admin') {
  const fake = new Proxy({ tenant$: EMPTY, tenantKnown: () => false } as Record<string, unknown>, {
    get: (t, name: string) => name in t ? t[name] : (...args: unknown[]) => (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY,
  });
  const assignment = new Proxy({}, { get: (_, name: string) => () => (name === 'assignees' ? of([]) : EMPTY) });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([{ path: '**', children: [] }]), provideNoopAnimations(), { provide: ApiService, useValue: fake }, { provide: IncidentAssignmentApi, useValue: assignment },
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

// ---------------------------------------------------------------- dependencies

describe('r2-inferred-edges and r2-graph-aria: the dependency graph', () => {
  const openGraph = async () => {
    const ctx = { environment: () => '', range: () => '1h', absolute: () => null, window: () => ({ from: '2026-12-01T10:00:00Z', to: '2026-12-01T11:00:00Z' }),
      keep: (extra = {}) => extra, set: () => undefined, around: () => ({}) };
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideNoopAnimations(), { provide: ContextService, useValue: ctx },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } },
      { provide: ApiService, useValue: { topology: () => of({ environment: null, truncated: false, nodes: [], edges: [] }), dependencyStats: () => of({ items: [], truncated: false }),
        environments: () => of([]), tenant$: EMPTY } }] });
    const f = TestBed.createComponent(TopologyPage);
    await flush(f);
    return f;
  };

  it('the graph box has a role with its label, so the label is read, and takes the keyboard', async () => {
    const box = (await openGraph()).nativeElement.querySelector('.jc-graph')!;
    expect(box.getAttribute('aria-label')).toMatch(/^Dependency graph. Arrow keys move between nodes/);
    expect(box.getAttribute('role')).toBe('application');
    expect(box.getAttribute('tabindex')).toBe('0');
  });

  it('inferred edges are dashed in the muted colour, not the border colour', async () => {
    const f = await openGraph();
    const box = f.nativeElement.querySelector('.jc-graph') as HTMLElement;
    box.style.setProperty('--jc-muted', '#444444');
    box.style.setProperty('--jc-border', '#eeeeee');
    const graph = f.debugElement.query(By.directive(DependencyGraph)).componentInstance;
    const styles = (graph as unknown as { graphStyle(): { selector: string; style: Record<string, unknown> }[] }).graphStyle();
    const inferred = styles.find(s => s.selector === 'edge[confidence = "inferred"]')!.style;
    expect(inferred['line-style']).toBe('dashed');
    expect(inferred['line-color']).toBe('#444444');
    expect(inferred['target-arrow-color']).toBe('#444444');
  });
});

// ---------------------------------------------------------------- incidents

describe('r2-incident-title-required: the New incident title', () => {
  const open = async () => {
    const created: unknown[] = [];
    setup({ incidents: () => of({ items: [], nextCursor: null }), createIncident: ((b: unknown) => { created.push(b); return of({ id: 'i9' }); }) as never });
    const f = TestBed.createComponent(IncidentsPage);
    await flush(f);
    q(f, 'incident-new')!.click();   // the form is behind its header button
    await flush(f);
    return { f, created };
  };
  const submit = async (f: Fx) => { (q(f, 'incident-form') as HTMLFormElement).dispatchEvent(new Event('submit')); await flush(f); };

  it('the Title is marked required', async () => {
    const { f } = await open();
    const input = q(f, 'incident-title') as HTMLInputElement;
    expect(input.required).toBe(true);
    expect(text(input.labels![0])).not.toBe('');
  });

  it('an empty submit shows the error under the field, flags it and sends nothing; typing clears it', async () => {
    const { f, created } = await open();
    await submit(f);
    const err = f.nativeElement.querySelector('jc-field-error [data-field="title"]');
    expect(text(err)).toBe('Title: say what happened.');
    expect(created).toEqual([]);
    const input = q(f, 'incident-title') as HTMLInputElement;
    expect(input.getAttribute('aria-invalid')).toBe('true');
    expect(input.getAttribute('aria-describedby')).toBe('err-title');
    input.value = 'Checkout is down';
    input.dispatchEvent(new Event('input'));
    await flush(f);
    expect(f.nativeElement.querySelector('jc-field-error [data-field="title"]')).toBeNull();
    await submit(f);
    expect(created.length).toBe(1);
  });

  it('a title of spaces is as empty as none', async () => {
    const { f, created } = await open();
    const input = q(f, 'incident-title') as HTMLInputElement;
    input.value = '   ';
    input.dispatchEvent(new Event('input'));
    await submit(f);
    expect(created).toEqual([]);
    expect(f.nativeElement.querySelector('jc-field-error [data-field="title"]')).not.toBeNull();
  });
});

// ---------------------------------------------------------------- host attributes

describe('inputs named like an HTML attribute leave no attribute on the host', () => {
  @Component({
    imports: [PageHeader, Chart, InstanceMetric],
    template: `<jc-page-header title="Dependencies" /><jc-chart title="Latency" /><jc-instance-metric title="CPU" name="cpu" instanceId="i" from="2026-12-01T10:00:00Z" to="2026-12-01T11:00:00Z" />`,
  })
  class Host { }

  it('jc-page-header, jc-chart and jc-instance-metric have no title attribute (no duplicate native tooltip)', async () => {
    vi.stubGlobal('ResizeObserver', class { observe() { /* none */ } unobserve() { /* none */ } disconnect() { /* none */ } });
    setup({});
    const f = TestBed.createComponent(Host);
    await flush(f);
    for (const tag of ['jc-page-header', 'jc-chart', 'jc-instance-metric']) {
      const el = f.nativeElement.querySelector(tag) as HTMLElement;
      expect(el, tag).not.toBeNull();
      expect(el.hasAttribute('title'), tag).toBe(false);
    }
    expect(text(f.nativeElement.querySelector('h1'))).toBe('Dependencies');
    expect(text(f.nativeElement.querySelector('jc-chart figcaption'))).toBe('Latency');
  });
});

// ---------------------------------------------------------------- service

const SERVICE = { id: 's1', key: 'shop/orders', type: 'service', retiredAt: null, lastSeen: '2026-11-30T10:00:00Z', signalPacks: [], links: [], instances: [],
  health: [{ subjectType: 'service', subjectId: 's1', subjectName: 'shop/orders', environment: 'production', state: 'Degraded', stale: false, reasons: ['dependency_failed:shop/payments'],
    since: '2026-11-30T10:00:00Z', evaluatedAt: '2026-11-30T10:01:00Z' }] };

describe('service: empty table headers and the link in the health reason', () => {
  const open = async (api: Handlers = {}) => {
    setup({ resource: () => of(SERVICE), topology: () => of({ environment: null, truncated: false, nodes: [], edges: [] }), ...api });
    const f = TestBed.createComponent(ServicePage);
    f.componentRef.setInput('id', 's1');
    await flush(f);
    return f;
  };

  it('r2 axe empty-table-header: the Instances table has no header without text', async () => {
    const f = await open();
    const heads = all(f, 'table thead th');
    expect(heads.length).toBeGreaterThan(0);
    for (const th of heads) expect(text(th), th.outerHTML).not.toBe('');
    expect(text(heads[heads.length - 1])).toBe('Links');
    expect(heads[heads.length - 1].querySelector('.jc-sr-only')).not.toBeNull();
  });
});

describe('ux-audit-b: stale health on the Overview cards', () => {
  const row = (stale: boolean, evaluatedAt: string) => ({ subjectType: 'service', subjectId: evaluatedAt, subjectName: 'orders', environment: 'production', state: 'Healthy', stale,
    evaluatedAt, reasons: [], since: '2026-12-01T09:00:00Z' });
  const render = async (rows: unknown[]) => {
    setup({ health: () => page(rows), allAlerts: () => page([]) });
    const f = TestBed.createComponent(OverviewPage);
    await flush(f);
    return f;
  };

  it('when every row is stale, a status banner names the newest evaluation and the tiles are greyed', async () => {
    const f = await render([row(true, '2026-12-05T09:00:00Z'), row(true, '2026-12-05T10:30:00Z')]);
    const banner = q(f, 'health-stale-banner')!;
    expect(banner.getAttribute('role')).toBe('status');
    expect(banner.querySelector('p')).not.toBeNull();
    expect(text(banner)).toContain('Health data is stale: last evaluated');
    expect(banner.querySelector('time')?.getAttribute('datetime')).toBe('2026-12-05T10:30:00Z');
    expect(f.nativeElement.querySelector('.jc-tiles.jc-tiles-stale')).not.toBeNull();
  });

  it('with fresh rows or a mix, there is no banner and the tiles are unchanged (no rows at all is the first-run card)', async () => {
    for (const rows of [[row(false, '2026-12-05T10:30:00Z')], [row(true, '2026-12-05T09:00:00Z'), row(false, '2026-12-05T10:30:00Z')]]) {
      const f = await render(rows);
      expect(q(f, 'health-stale-banner')?.getAttribute('role')).toBe('status');   // always present, so a screen reader hears the text arrive
      expect(text(q(f, 'health-stale-banner'))).toBe('');
      expect(f.nativeElement.querySelector('.jc-tiles-stale')).toBeNull();
    }
  });
});

// ---------------------------------------------------------------- layout shift

describe('layout-shift: room is kept for what is still loading', () => {
  it('a first load is one spinner in the zero-height loading area the overlap rule is scoped to, and no bar', async () => {
    setup({ health: () => new Subject(), allAlerts: () => new Subject() });
    const f = TestBed.createComponent(OverviewPage);
    await tick(f);
    expect(all(f, '[role="progressbar"]').length).toBe(0);
    const spinners = all(f, 'juice-spinner');
    expect(spinners.length).toBe(1);
    expect(spinners[0].parentElement!.classList.contains('jc-loading-area')).toBe(true);
  });

  it('Overview: the four health tiles, the alerts rows and the attention card have their room before the data arrives', async () => {
    const health = new Subject<unknown>();
    setup({ health: () => health, allAlerts: () => new Subject() });
    const f = TestBed.createComponent(OverviewPage);
    await tick(f);
    const tiles = all(f, '.jc-tile strong').map(e => text(e));
    expect(tiles.length).toBeGreaterThanOrEqual(4);
    expect(new Set(tiles)).toEqual(new Set(['–']));
    expect(all(f, '.jc-reserve-rows').length).toBe(2);   // firing alerts, services needing attention
    expect(text(f.nativeElement)).not.toContain('Nothing firing');
    health.next({ items: [{ subjectType: 'service', subjectId: 's1', subjectName: 'orders', environment: 'production', state: 'Healthy', stale: false, reasons: [], since: '2026-12-01T09:00:00Z' }], nextCursor: null });
    health.complete();
    await tick(f);
    expect(all(f, '.jc-tile strong').map(e => text(e)).filter(t => t === '1').length).toBe(1);
    expect(all(f, '.jc-tile strong').map(e => text(e))).not.toContain('–');
  });

  it('Overview tiles: a zero is muted, and only Critical or Unhealthy with services carry the alarm edge', async () => {
    const svc = (id: string, state: string) => ({ subjectType: 'service', subjectId: id, subjectName: id, environment: 'production', state, stale: false, reasons: [], since: '2026-12-01T09:00:00Z' });
    setup({ health: () => of({ items: [svc('a', 'Critical'), svc('b', 'Healthy'), svc('c', 'Healthy')], nextCursor: null }), allAlerts: () => new Subject() });
    const f = TestBed.createComponent(OverviewPage);
    await tick(f);
    const tile = (state: string) => f.nativeElement.querySelector(`.jc-tile[data-state="${state}"]`) as HTMLElement;
    expect(text(tile('Critical').querySelector('.jc-tile-count')!)).toBe('1');
    expect(tile('Critical').classList).not.toContain('jc-tile-zero');
    expect(tile('Critical').classList).toContain('jc-tile-alarm');
    expect(tile('Healthy').classList).not.toContain('jc-tile-zero');
    expect(tile('Healthy').classList).not.toContain('jc-tile-alarm');
    expect(tile('Unhealthy').classList).toContain('jc-tile-zero');
    expect(tile('Unhealthy').classList).not.toContain('jc-tile-alarm');
    expect(text(tile('Healthy').querySelector('.jc-tile-label')!)).toBe('services');
  });

  it('Service: the three charts stand in place, loading, while their figures come (nothing below moves)', async () => {
    const stats = new Subject<unknown>();
    setup({ resource: () => of(SERVICE), topology: () => of({ environment: null, truncated: false, nodes: [], edges: [] }), serviceStats: () => stats, allAlerts: () => new Subject() });
    const f = TestBed.createComponent(ServicePage);
    f.componentRef.setInput('id', 's1');
    await tick(f);
    expect(all(f, 'jc-chart juice-chart-frame juice-progress').length).toBe(3);
    expect(all(f, '[data-testid="service-alerts"] .jc-reserve-rows').length).toBe(1);
    stats.next({ stepSeconds: 60, points: [] });
    stats.complete();
    await tick(f);
    expect(all(f, 'jc-chart').length).toBe(3);
    expect(all(f, 'jc-chart juice-progress').length).toBe(0);
  });
});

// ---------------------------------------------------------------- raw keys

import { ReasonPipe, plainKeys, reasonText, subjectLabel } from '../../projects/juice-js/observability/src/lib/shared/format';

describe('r2-raw-subject-keys: subjects and reason codes in words', () => {
  it('subjectLabel', () => {
    expect(subjectLabel('service:demo-shop/payments@production')).toBe('demo-shop/payments · production');
    expect(subjectLabel('service:demo-shop/payments')).toBe('demo-shop/payments');
    expect(subjectLabel('host:web-1@staging')).toBe('host web-1 · staging');
    expect(subjectLabel('already words')).toBe('already words');
    expect(subjectLabel(null)).toBe('');
  });

  it('reasonText rewrites keys and the known reason codes inside a sentence and leaves the rest', () => {
    expect(reasonText('error_rate_high on service:demo-shop/payments@production.')).toBe('error rate high on demo-shop/payments · production.');
    expect(reasonText('instance_quorum_unhealthy')).toBe('too many unhealthy instances');   // #218: not "quorum"
    expect(reasonText('Deployed v2 of the API')).toBe('Deployed v2 of the API');
    expect(reasonText('db_pool exhausted')).toBe('db_pool exhausted');   // not a reason code
  });

  it('plainKeys leaves what a person typed exactly as typed, underscores included', () => {
    expect(plainKeys('db_pool exhausted')).toBe('db_pool exhausted');
    expect(plainKeys('error_rate_high is my note')).toBe('error_rate_high is my note');
    expect(plainKeys('Rule on service:shop/orders@prod')).toBe('Rule on shop/orders · prod');
  });

  it('an incident titled with underscores shows as typed in the list', async () => {
    setup({ incidents: () => of({ items: [{ id: 'i1', title: 'db_pool exhausted', severity: 'Warning', state: 'Open', createdBy: 'e', createdAt: '2026-11-30T10:00:00Z', updatedAt: '2026-11-30T10:00:00Z', resolvedAt: null, assignee: null, assignedAt: null }], nextCursor: null }) });
    const f = TestBed.createComponent(IncidentsPage);
    await flush(f);
    expect(text(f.nativeElement.querySelector('[data-testid="incidents"] tbody td a'))).toBe('db_pool exhausted');
  });

  it('the Alerts list shows the label, and keeps the key in the title', async () => {
    setup({ alerts: () => page([alertRow()]) });
    const f = TestBed.createComponent(AlertsPage);
    await flush(f);
    const cell = all(f, 'tbody tr')[0].children[2] as HTMLElement;
    expect(text(cell)).toBe('demo-shop/payments · production');
    expect(cell.getAttribute('title')).toBe('service:demo-shop/payments@production');
  });
});

import { exporterLabel } from '../../projects/juice-js/observability/src/lib/shared/platform-panel';

describe('r2-platform-internal and r2-select-clipped', () => {
  it('exporter queues are named for what they do', () => {
    expect(exporterLabel('clickhouse/logs')).toBe('Log write queue');
    expect(exporterLabel('clickhouse/metrics')).toBe('Metric write queue');
    expect(exporterLabel('otlp/backup')).toBe('Otlp backup queue');
  });

  it('the New incident severity says "From its alerts" in a field wide enough for it', async () => {
    setup({ incidents: () => of({ items: [], nextCursor: null }) });
    const f = TestBed.createComponent(IncidentsPage);
    await flush(f);
    q(f, 'incident-new')!.click();
    await flush(f);
    const field = f.nativeElement.querySelector('[data-testid="incident-severity"]')!.closest('.jc-field-md')!;
    expect(field).not.toBeNull();
    // The default option's text is what the closed select shows.
    await flush(f);
    expect(text(f.nativeElement.querySelector('[data-testid="incident-severity"] .juice-select__value'))).toBe('From its alerts');
    expect(text(f.nativeElement.querySelector('[data-testid="incident-severity"] .juice-select__value'))).not.toContain('worst');
  });
});

import { ContextBar } from '../../projects/juice-js/observability/src/lib/shared/ui';

describe('r2-unknown-env-blank: an environment the data does not have', () => {
  const open = async (env: string) => {
    const ctx = { environment: () => env, range: () => '1h', absolute: () => null, keep: () => ({}), set: () => undefined };
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideNoopAnimations(), { provide: ContextService, useValue: ctx },
      { provide: ApiService, useValue: { environments: () => of({ items: [{ id: 'e1', key: 'production' }] }) } }] });
    const f = TestBed.createComponent(ContextBar);
    await flush(f);
    return f;
  };

  it('the select shows an unknown value with a note, instead of an empty select', async () => {
    const f = await open('prodution');
    expect(text(f.nativeElement.querySelector('[role="combobox"]'))).toContain('prodution (not in this list)');
  });

  it('a known environment has no extra option', async () => {
    const f = await open('production');
    expect(text(f.nativeElement.querySelector('[role="combobox"] .juice-select__value'))).toBe('production');
    expect(q(f, 'unknown-environment')).toBeNull();
  });
});

describe('r2-alert-actions-wrap: the alert actions are one wrapping group', () => {
  it('Investigate, Error traces, Open an incident and Silence this share a group', async () => {
    const detail = { alert: { id: 'a1', rule: 'r', subjectKey: 'service:shop@prod', subjectType: 'service', subjectId: 's1', environment: 'prod', severity: 'Warning', state: 'Firing',
      lastEvaluatedAt: '2026-11-29T01:00:00Z', lastValue: null, noData: false, acknowledgedAt: null, acknowledgedBy: null }, evidence: {}, acknowledgeComment: null, history: [], subjectHealth: [], links: [] };
    setup({ alert: () => of(detail) });
    const f = TestBed.createComponent(AlertPage);
    f.componentRef.setInput('id', 'a1');
    await flush(f);
    const group = q(f, 'alert-actions')!;
    expect(group.classList.contains('jc-summary-actions')).toBe(true);
    expect(all(f, '[data-testid="alert-actions"] > a').map(a => text(a))).toEqual(['Investigate', 'Error traces', 'Open an incident', 'Silence this']);
  });
});

describe('r2-trace-title: the trace page leads with the root span', () => {
  it('the h1 is "service · operation" and the id is secondary text', async () => {
    const ID = '2931daa7' + 'a'.repeat(24);
    setup({ trace: () => of({ traceId: ID, truncated: false, spans: [
      { spanId: 'c', parentSpanId: 'r', service: 'shop/payments', name: 'charge', status: 'Ok', kind: 'Client', startedAt: '2026-11-30T10:00:00.100Z', durationMs: 5, attributes: {}, events: [], links: [] },
      { spanId: 'r', parentSpanId: null, service: 'shop/checkout', name: 'POST /orders', status: 'Ok', kind: 'Server', startedAt: '2026-11-30T10:00:00.000Z', durationMs: 120, attributes: {}, events: [], links: [] }] }) });
    const f = TestBed.createComponent(TracePage);
    f.componentRef.setInput('traceId', ID);
    await flush(f);
    expect(text(q(f, 'trace-title'))).toBe('shop/checkout · POST /orders');
    expect(text(q(f, 'trace-id'))).toBe(ID);
    expect(f.nativeElement.querySelector('h1')!.textContent).not.toContain(ID);
  });
});

describe('trace logs inline', () => {
  const ID = 'ab'.repeat(16);
  const spans = [
    { spanId: 'r', parentSpanId: null, service: 'shop/checkout', name: 'POST /orders', status: 'Ok', kind: 'Server', startedAt: '2026-11-30T10:00:00.000Z', durationMs: 120, attributes: {}, events: [], links: [] },
    { spanId: 'c', parentSpanId: 'r', service: 'shop/payments', name: 'charge', status: 'Ok', kind: 'Client', startedAt: '2026-11-30T10:00:00.100Z', durationMs: 5, attributes: {}, events: [], links: [] }];
  const logRec = (body: string, at: string, spanId: string | null) => ({ timestamp: at, severity: 'Error', severityNumber: 17, service: 'shop/payments', environment: null, instance: null, body,
    bodyTruncated: false, traceId: ID, spanId, attributes: {} });
  const open = async (logs: () => Observable<unknown>) => {
    const calls: unknown[][] = [];
    setup({ trace: () => of({ traceId: ID, truncated: false, spans }), logs: ((...a: unknown[]) => { calls.push(a); return logs(); }) as never });
    const f = TestBed.createComponent(TracePage);
    f.componentRef.setInput('traceId', ID);
    await flush(f);
    return { f, calls };
  };
  const toggle = async (f: Fx) => { (q(f, 'trace-logs-toggle') as HTMLButtonElement).click(); await flush(f); };

  it('reads nothing until the toggle is opened, then lists the rows oldest first with their span', async () => {
    const { f, calls } = await open(() => of({ items: [logRec('second', '2026-11-30T10:00:00.110Z', 'c'), logRec('first', '2026-11-30T10:00:00.050Z', 'r')], truncated: false, nextCursor: null }));
    expect(calls.length).toBe(0);
    expect(q(f, 'trace-logs')).toBeNull();
    expect(q(f, 'trace-logs-toggle')!.getAttribute('aria-expanded')).toBe('false');
    await toggle(f);
    expect(calls.length).toBe(1);
    expect((calls[0][0] as Record<string, unknown>)['traceId']).toBe(ID);
    expect(q(f, 'trace-logs-toggle')!.getAttribute('aria-expanded')).toBe('true');
    const rows = all(f, '[data-testid="trace-log-row"]');
    expect(rows.map(r => text(r.children[4]))).toEqual(['first', 'second']);
    expect(rows.map(r => text(r.children[3]))).toEqual(['POST /orders', 'charge']);
    expect(q(f, 'trace-logs-open-all')!.getAttribute('href')).toContain(`trace=${ID}`);
  });

  it('#212: severity reads as the Logs page has it, the raw text in the title', async () => {
    const { f } = await open(() => of({ items: [{ ...logRec('a', '2026-11-30T10:00:00.050Z', 'r'), severity: 'Information', severityNumber: 9 }], truncated: false, nextCursor: null }));
    await toggle(f);
    const badge = all(f, '[data-testid="trace-log-row"]')[0].children[2].querySelector('.jc-badge')!;
    expect(text(badge)).toBe('Info');
    expect(badge.getAttribute('title')).toBe('Information');
  });

  it('a row click selects its span', async () => {
    const { f } = await open(() => of({ items: [logRec('x', '2026-11-30T10:00:00.110Z', 'c')], truncated: false, nextCursor: null }));
    await toggle(f);
    const select = vi.spyOn(f.componentInstance as unknown as { select(id: string | null): void }, 'select').mockImplementation(() => undefined);
    (all(f, '[data-testid="trace-log-row"]')[0]).click();
    expect(select).toHaveBeenCalledWith('c');
  });

  it('the span cell is a real button (Enter and Space work natively), one click selects once, and the toggle controls the section', async () => {
    const { f } = await open(() => of({ items: [logRec('x', '2026-11-30T10:00:00.110Z', 'c'), logRec('orphan', '2026-11-30T10:00:00.120Z', null)], truncated: false, nextCursor: null }));
    await toggle(f);
    const select = vi.spyOn(f.componentInstance as unknown as { select(id: string | null): void }, 'select').mockImplementation(() => undefined);
    const buttons = all(f, '[data-testid="trace-log-span"]') as HTMLButtonElement[];
    expect(buttons.length).toBe(1);   // the record with no span has none
    expect(buttons[0].tagName).toBe('BUTTON');
    expect(buttons[0].type).toBe('button');
    expect(text(buttons[0])).toBe('charge');
    buttons[0].click();
    expect(select).toHaveBeenCalledTimes(1);
    expect(select).toHaveBeenCalledWith('c');
    const toggleButton = q(f, 'trace-logs-toggle')!;
    expect(q(f, 'trace-logs')!.id).toBe(toggleButton.getAttribute('aria-controls'));
  });

  it('more records than the cap: the newest are shown, the footer says "newest", and the link opens Logs over the same window', async () => {
    // The API returns newest first, so a capped page is the newest ones; they are shown oldest first.
    const newestFirst = Array.from({ length: 200 }, (_, i) => logRec(`m${i}`, new Date(Date.parse('2026-11-30T10:00:00.100Z') + (199 - i) * 10).toISOString(), 'c'));
    const { f, calls } = await open(() => of({ items: newestFirst, truncated: true, nextCursor: 'n' }));
    await toggle(f);
    const request = calls[0][0] as Record<string, unknown>;
    expect(request['limit']).toBe(200);
    const rows = all(f, '[data-testid="trace-log-row"]');
    expect(rows.length).toBe(200);
    expect(text(rows[0].children[4])).toBe('m199');   // the oldest of the newest 200 first
    expect(text(rows[199].children[4])).toBe('m0');
    expect(text(q(f, 'trace-logs-count'))).toContain('Showing the newest 200');
    expect(text(q(f, 'trace-logs-count'))).not.toContain('first');
    expect(text(q(f, 'trace-logs-open-all'))).toBe('open all in Logs ↗');
    const href = q(f, 'trace-logs-open-all')!.getAttribute('href')!;
    expect(href).toContain(`trace=${ID}`);
    expect(decodeURIComponent(href)).toContain(`from=${request['from']}`);
    expect(decodeURIComponent(href)).toContain(`to=${request['to']}`);
  });

  it('no logs says why; a failed read says Couldn\'t load with Retry', async () => {
    const { f } = await open(() => of({ items: [], truncated: false, nextCursor: null }));
    await toggle(f);
    expect(text(q(f, 'trace-logs-empty'))).toContain("No logs carry this trace's id");
    const failed = await open(() => throwError(() => ({ status: 500, error: { title: 'boom' } })));
    await toggle(failed.f);
    expect(text(q(failed.f, 'trace-logs'))).toContain("Couldn't load the logs of this trace");
    expect(q(failed.f, 'load-error-retry')).not.toBeNull();
  });

  it('the Logs link carries an absolute window and no range, which the context reads as custom', async () => {
    const { f, calls } = await open(() => of({ items: [logRec('x', '2026-11-30T10:00:00.110Z', 'c')], truncated: false, nextCursor: null }));
    await toggle(f);
    const request = calls[0][0] as Record<string, string>;
    const params = new URL(q(f, 'trace-logs-open-all')!.getAttribute('href')!, 'http://x').searchParams;
    expect(params.get('trace')).toBe(ID);
    expect(params.get('from')).toBe(request['from']);
    expect(params.get('to')).toBe(request['to']);
    expect(params.has('range')).toBe(false);
  });
});

// ---------------------------------------------------------------- focus ring scope

import { IncidentPage } from '../../projects/juice-js/observability/src/lib/pages/incident.page';

describe('focus ring: every container of page controls is in the ring scope', () => {
  let scss = '';
  let ring = '';
  beforeAll(async () => {
    // The stylesheet's own text (no node typings in this project: the module name is not a literal).
    const fsName = 'node:fs';
    const fs = (await import(/* @vite-ignore */ fsName)) as { readFileSync(path: string, encoding: string): string };
    scss = fs.readFileSync('projects/juice-js/observability/styles/_observability.scss', 'utf8');
    ring = /\$_ring:\s*'([^']+)'/.exec(scss)![1];
  });

  it('the scope list names the summary, action and filter containers', () => {
    for (const c of ['.jc-summary', '.jc-summary-actions', '.jc-actions', '.jc-actions-row', '.jc-filters', '.jc-card', '.jc-context']) expect(ring.split(/,\s*/)).toContain(c);
  });

  it('the ring covers links, summaries and plain buttons; the juice controls draw their own', () => {
    expect(scss).toContain(":is(a, summary, [role='button'], button:not([juiceButton], [juiceIconButton])):focus-visible { outline");
  });

  const outside = (f: Fx) => all(f, 'a, button, juice-select').filter(el => !el.closest(ring)).map(el => `${el.tagName} ${text(el)}`);

  it('the Alert page buttons and links are all inside the scope', async () => {
    const detail = { alert: { id: 'a1', rule: 'r', subjectKey: 'service:shop@prod', subjectType: 'service', subjectId: 's1', environment: 'prod', severity: 'Warning', state: 'Firing',
      lastEvaluatedAt: '2026-11-29T01:00:00Z', lastValue: null, noData: false, acknowledgedAt: null, acknowledgedBy: null }, evidence: {}, acknowledgeComment: null, history: [], subjectHealth: [], links: [] };
    setup({ alert: () => of(detail) });
    const f = TestBed.createComponent(AlertPage);
    f.componentRef.setInput('id', 'a1');
    await flush(f);
    expect(all(f, 'a, button').length).toBeGreaterThan(3);
    expect(outside(f)).toEqual([]);
  });

  it('the Incident page buttons and links are all inside the scope', async () => {
    const incident = { id: 'i1', title: 'Checkout', severity: 'Critical', state: 'Open', createdBy: 'erin', createdAt: '2026-11-30T10:00:00Z', updatedAt: '2026-11-30T10:05:00Z', resolvedAt: null, assignee: null, assignedAt: null };
    setup({ incident: () => of({ incident, alerts: [], events: [], openAlerts: 0 }) });
    const f = TestBed.createComponent(IncidentPage);
    f.componentRef.setInput('id', 'i1');
    await flush(f);
    await flush(f);
    expect(all(f, 'a, button').length).toBeGreaterThan(2);
    expect(outside(f)).toEqual([]);
  });

  it('the Trace toolbar buttons and links are all inside the scope', async () => {
    vi.stubGlobal('ResizeObserver', class { observe() { /* none */ } unobserve() { /* none */ } disconnect() { /* none */ } });
    const ID = 'cd'.repeat(16);
    setup({ trace: () => of({ traceId: ID, truncated: false, spans: [
      { spanId: 'r', parentSpanId: null, service: 'shop/checkout', name: 'POST /orders', status: 'Ok', kind: 'Server', startedAt: '2026-11-30T10:00:00.000Z', durationMs: 120, attributes: {}, events: [], links: [] }] }) });
    const f = TestBed.createComponent(TracePage);
    f.componentRef.setInput('traceId', ID);
    await flush(f);
    expect(q(f, 'trace-logs-toggle')).not.toBeNull();
    expect(outside(f)).toEqual([]);
  });
});

// ---------------------------------------------------------------- log bodies

import { LogsPage } from '../../projects/juice-js/observability/src/lib/pages/logs.page';

describe('log bodies: clamped with a real Show more, never a scroll box', () => {
  const STACK = Array.from({ length: 12 }, (_, i) => `   at Shop.Payments.Charge(Int32 n${i}) in Payments.cs:line ${i}`).join('\n');
  const rec = (body: string) => ({ timestamp: '2026-11-30T10:00:00.110Z', severity: 'Error', severityNumber: 17, service: 'shop/payments', environment: null, instance: null, body,
    bodyTruncated: false, traceId: null, spanId: null, attributes: {} });
  const open = async (bodies: string[]) => {
    setup({ logs: () => of({ items: bodies.map(rec), truncated: false, nextCursor: null }), resources: () => of({ items: [], nextCursor: null }) });
    const f = TestBed.createComponent(LogsPage);
    await flush(f);
    return f;
  };
  const toggles = (f: Fx) => all(f, '[data-testid="log-body-toggle"]') as HTMLButtonElement[];

  it('a long body (many lines) shows Show more; pressing it flips aria-expanded and removes the clamp; the whole text is in the DOM', async () => {
    const f = await open([STACK]);
    const body = f.nativeElement.querySelector('pre.jc-body') as HTMLElement;
    expect(body.textContent).toBe(STACK);   // selectable and copyable: all of it is there, clamped only by CSS
    expect(body.classList.contains('jc-body-clamped')).toBe(true);
    const [button] = toggles(f);
    expect(button.tagName).toBe('BUTTON');
    expect(button.type).toBe('button');
    expect(button.getAttribute('aria-expanded')).toBe('false');
    expect(button.getAttribute('aria-controls')).toBe(body.id);
    expect(text(button)).toBe('Show more');
    button.click();
    await flush(f);
    expect(button.getAttribute('aria-expanded')).toBe('true');
    expect(text(button)).toBe('Show less');
    expect(body.classList.contains('jc-body-clamped')).toBe(false);
    button.click();
    await flush(f);
    expect(body.classList.contains('jc-body-clamped')).toBe(true);
  });

  it('a long single line also gets the toggle; a short body has none', async () => {
    const f = await open(['x'.repeat(500), 'Charge failed', 'one\ntwo\nthree']);
    expect(toggles(f).length).toBe(1);
    expect(all(f, 'pre.jc-body').map(p => p.classList.contains('jc-body-clamped'))).toEqual([true, false, false]);
  });

  it('no log body is a scroll box', async () => {
    const f = await open([STACK]);
    for (const el of all(f, 'pre.jc-body')) expect(getComputedStyle(el).overflowY === 'auto' || getComputedStyle(el).overflowY === 'scroll').toBe(false);
  });

  it('the trace logs section uses the same body', async () => {
    const ID = 'ef'.repeat(16);
    setup({ trace: () => of({ traceId: ID, truncated: false, spans: [
      { spanId: 'r', parentSpanId: null, service: 'shop/checkout', name: 'POST /orders', status: 'Ok', kind: 'Server', startedAt: '2026-11-30T10:00:00.000Z', durationMs: 120, attributes: {}, events: [], links: [] }] }),
      logs: () => of({ items: [{ ...rec(STACK), traceId: ID, spanId: 'r' }], truncated: false, nextCursor: null }) });
    const f = TestBed.createComponent(TracePage);
    f.componentRef.setInput('traceId', ID);
    await flush(f);
    (q(f, 'trace-logs-toggle') as HTMLButtonElement).click();
    await flush(f);
    expect(all(f, '[data-testid="trace-logs"] [data-testid="log-body-toggle"]').length).toBe(1);
  });

  it('in the trace logs, clicking the message text selects the span, and the Show more button expands without selecting', async () => {
    const ID = 'ef'.repeat(16);
    setup({ trace: () => of({ traceId: ID, truncated: false, spans: [
      { spanId: 'r', parentSpanId: null, service: 'shop/checkout', name: 'POST /orders', status: 'Ok', kind: 'Server', startedAt: '2026-11-30T10:00:00.000Z', durationMs: 120, attributes: {}, events: [], links: [] }] }),
      logs: () => of({ items: [{ ...rec(STACK), traceId: ID, spanId: 'r' }], truncated: false, nextCursor: null }) });
    const f = TestBed.createComponent(TracePage);
    f.componentRef.setInput('traceId', ID);
    await flush(f);
    (q(f, 'trace-logs-toggle') as HTMLButtonElement).click();
    await flush(f);
    const select = vi.spyOn(f.componentInstance as unknown as { select(id: string | null): void }, 'select').mockImplementation(() => undefined);
    (f.nativeElement.querySelector('[data-testid="trace-logs"] pre.jc-body') as HTMLElement).click();
    expect(select).toHaveBeenCalledWith('r');
    select.mockClear();
    const toggle = f.nativeElement.querySelector('[data-testid="trace-logs"] [data-testid="log-body-toggle"]') as HTMLButtonElement;
    toggle.click();
    await flush(f);
    expect(select).not.toHaveBeenCalled();
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(toggle.getAttribute('aria-label')).toBe('Show less of this log message');
  });
});

// ---------------------------------------------------------------- scrollable regions

import { updateScrollRegion, watchScrollRegions } from '../../projects/juice-js/observability/src/lib/shared/scroll-regions';

describe('axe scrollable-region-focusable: a box that scrolls is a tab stop with a name', () => {
  const size = (el: HTMLElement, scroll: number, client: number) => {
    Object.defineProperty(el, 'scrollWidth', { configurable: true, value: scroll });
    Object.defineProperty(el, 'clientWidth', { configurable: true, value: client });
    Object.defineProperty(el, 'scrollHeight', { configurable: true, value: 10 });
    Object.defineProperty(el, 'clientHeight', { configurable: true, value: 10 });
  };
  const block = () => {
    document.body.innerHTML = '<h1>Alerts</h1><section class="jc-card"><h2>Firing</h2><table class="jc-table"><tbody><tr><td>x</td></tr></tbody></table></section>';
    return document.querySelector('table.jc-table') as HTMLElement;
  };

  const nameOf = (el: HTMLElement) => document.getElementById(el.getAttribute('aria-labelledby') ?? '')?.textContent;

  it('an overflowing table gets tabindex 0 and a name by reference to its heading; fitting again takes both away; a name the template gave stays', () => {
    const t = block();
    size(t, 900, 390);
    updateScrollRegion(t);
    expect(t.getAttribute('tabindex')).toBe('0');
    expect(nameOf(t)).toBe('Firing');   // by reference: the name follows the heading's text, no copy goes stale
    document.querySelector('h2')!.textContent = 'Firing (3)';
    expect(nameOf(t)).toBe('Firing (3)');
    expect(t.getAttribute('aria-labelledby')).toBeTruthy();
    expect(t.hasAttribute('aria-label')).toBe(false);
    size(t, 390, 390);
    updateScrollRegion(t);
    expect(t.hasAttribute('tabindex')).toBe(false);
    expect(t.hasAttribute('aria-labelledby')).toBe(false);
    t.setAttribute('aria-label', 'Mine');
    size(t, 900, 390);
    updateScrollRegion(t);
    expect(t.getAttribute('aria-label')).toBe('Mine');
    expect(t.hasAttribute('aria-labelledby')).toBe(false);
  });

  it('two tables in one card are named by their own preceding headings; data-scroll-label wins when there is no heading', () => {
    document.body.innerHTML = '<section><h2>First</h2><table class="jc-table" id="a"></table><h3>Second</h3><table class="jc-table" id="b"></table></section><div><table class="jc-table" id="c" data-scroll-label="Rates"></table></div>';
    const [a, b, c] = ['a', 'b', 'c'].map(id => document.getElementById(id)!);
    for (const t of [a, b, c]) { size(t, 900, 390); updateScrollRegion(t); }
    expect(nameOf(a)).toBe('First');
    expect(nameOf(b)).toBe('Second');
    expect(c.getAttribute('aria-label')).toBe('Rates');
  });

  it('without ResizeObserver or MutationObserver it does nothing and returns a harmless stop', () => {
    vi.stubGlobal('ResizeObserver', undefined);
    const t = block();
    size(t, 900, 390);
    const stop = watchScrollRegions(document);
    expect(t.hasAttribute('tabindex')).toBe(false);
    expect(() => stop()).not.toThrow();
    vi.unstubAllGlobals();
  });

  const observers = () => {
    const log = { observed: [] as Element[], unobserved: [] as Element[], disconnects: 0, created: 0 };
    vi.stubGlobal('ResizeObserver', class {
      constructor() { log.created++; }
      observe(e: Element) { log.observed.push(e); }
      unobserve(e: Element) { log.unobserved.push(e); }
      disconnect() { log.disconnects++; }
    });
    return log;
  };
  const settle = () => new Promise(r => setTimeout(r, 350));

  it('a list below a "New incident" form is named by the page heading, not by the form\'s', () => {
    document.body.innerHTML = '<main><h1>Incidents</h1><section class="jc-card"><h2>New incident</h2><form></form></section><table class="jc-table" id="t"></table></main>';
    const t = document.getElementById('t')!;
    size(t, 900, 390);
    updateScrollRegion(t);
    expect(nameOf(t)).toBe('Incidents');
  });

  it('a heading of the app shell is never a region name, and two tables in one card with no heading between them get different names', () => {
    document.body.innerHTML = '<header><h1>Shell title</h1></header><main><div id="free"><table class="jc-table" id="x"></table></div>'
      + '<section class="jc-card"><h2>Rules</h2><table class="jc-table" id="a"><thead><tr><th>Rule</th></tr></thead></table><table class="jc-table" id="b"><thead><tr><th>Silence</th></tr></thead></table></section></main>';
    const [x, a, b] = ['x', 'a', 'b'].map(id => document.getElementById(id)!);
    for (const t of [x, a, b]) { size(t, 900, 390); updateScrollRegion(t); }
    expect(x.hasAttribute('aria-labelledby')).toBe(false);   // the shell's h1 is not this table's name
    expect(document.getElementById(x.getAttribute('aria-labelledby') ?? '')).toBeNull();
    const names = [a, b].map(t => nameOf(t) ?? t.getAttribute('aria-label'));
    expect(names[0]).not.toBe(names[1]);
  });

  it('regions present and regions added later are watched (through the real MutationObserver); a removed one is let go; a resize re-checks', async () => {
    const log = observers();
    const t = block();
    const stop = watchScrollRegions(document);
    expect(log.observed).toContain(t);
    const card = document.createElement('section');
    card.className = 'jc-card jc-trace-logs';
    document.body.appendChild(card);
    await settle();
    expect(log.observed).toContain(card);
    // content that grew wider without a box change is caught by the page-level re-check
    size(card, 800, 390);
    window.dispatchEvent(new Event('resize'));
    await settle();
    expect(card.getAttribute('tabindex')).toBe('0');
    card.remove();
    window.dispatchEvent(new Event('resize'));
    await settle();
    expect(log.unobserved).toContain(card);
    stop();
    vi.unstubAllGlobals();
  });

  it('installing twice observes once, and the observers go when the last stop is called', () => {
    const log = observers();
    block();
    const stopA = watchScrollRegions(document);
    const stopB = watchScrollRegions(document);
    expect(log.created).toBe(1);
    stopA();
    stopA();   // a repeated stop counts once
    expect(log.disconnects).toBe(0);
    stopB();
    expect(log.disconnects).toBe(1);
    vi.unstubAllGlobals();
  });

  it('the provider stops the watch when its environment is destroyed', () => {
    const log = observers();
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideJuiceObservability()] });
    TestBed.inject(ApiService, null);   // the environment initializer runs when the injector is created
    expect(log.created).toBe(1);
    TestBed.resetTestingModule();       // destroys the environment
    expect(log.disconnects).toBe(1);
    vi.unstubAllGlobals();
  });
});

describe('#163: a silenced alert is marked in the list', () => {
  it('an open alert a silence holds shows "Silenced until"; one it doesn\'t hold shows nothing', async () => {
    setup({ alerts: () => page([alertRow({ heldUntil: '2026-12-07T12:00:00Z' }), alertRow({ id: 'a2' })]) });
    const f = TestBed.createComponent(AlertsPage);
    await flush(f);
    expect(text(q(f, 'alert-held-a1'))).toContain('Silenced until');
    expect(q(f, 'alert-held-a2')).toBeNull();
  });
});

describe('#218: the reason list says "too many unhealthy instances", not "instance quorum unhealthy"', () => {
  it('the reason pipe uses the phrase; other codes keep their words', () => {
    const pipe = new ReasonPipe();
    expect(pipe.transform('instance_quorum_unhealthy')).toBe('too many unhealthy instances');
    expect(pipe.transform('error_rate_high')).toBe('error rate high');
    expect(pipe.transform('critical_dependency_failed:shop/payments')).toBe('critical dependency failed: shop/payments');
  });
});
