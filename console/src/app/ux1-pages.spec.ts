import { HttpErrorResponse } from '@angular/common/http';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { BehaviorSubject, EMPTY, Observable, of, throwError } from 'rxjs';
import { ApiService, ContextService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { IntegrationsApi } from '../../projects/juice-js/observability/src/lib/core/integrations-api';
import { ExternalRefPage } from '../../projects/juice-js/observability/src/lib/pages/external-ref.page';
import { IntegrationPage } from '../../projects/juice-js/observability/src/lib/pages/integration.page';
import { IntegrationsPage } from '../../projects/juice-js/observability/src/lib/pages/integrations.page';
import { ResourcePage } from '../../projects/juice-js/observability/src/lib/pages/resource.page';
import { ResourcesPage } from '../../projects/juice-js/observability/src/lib/pages/resources.page';
import { ServicePage } from '../../projects/juice-js/observability/src/lib/pages/service.page';
import { ServicesPage } from '../../projects/juice-js/observability/src/lib/pages/services.page';
import { TimelinePage } from '../../projects/juice-js/observability/src/lib/pages/timeline.page';
import { TopologyPage } from '../../projects/juice-js/observability/src/lib/pages/topology.page';
import { TracePage } from '../../projects/juice-js/observability/src/lib/pages/trace.page';

// jsdom has no canvas, so the graph library is a stub that accepts any call.
vi.mock('cytoscape', () => {
  const stub: unknown = new Proxy(function () { /* callable */ }, { get: (_, k) => (k === 'then' ? undefined : stub), apply: () => stub });
  return { default: () => stub };
});

// UX1 slice C: the Services and Resources filter lives in the page (not the 200 px toolbar box), a service shows its firing alerts, every page that reads
// shows "Couldn't load <thing>" with Retry when the read fails, and times carry their zone.

type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;
type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };

const problem = () => throwError(() => new HttpErrorResponse({ status: 500, error: { title: 'Internal error', detail: 'password=hunter2' } }));
const page = <T>(items: T[]) => of({ items, nextCursor: null });
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const text = (f: Fx) => (f.nativeElement.textContent ?? '').replace(/\s+/g, ' ');
const blocks = (f: Fx) => Array.from(f.nativeElement.querySelectorAll<HTMLElement>('[data-testid="load-error"]'));
const q = (f: Fx, testid: string) => f.nativeElement.querySelector<HTMLElement>(`[data-testid="${testid}"]`);

/** A fake context: the environment is a signal the test changes. */
function fakeContext(env = '') {
  const environment = signal(env);
  return {
    environment, range: signal('1h'), absolute: signal(null),
    window: () => ({ from: '2026-11-30T10:00:00Z', to: '2026-11-30T11:00:00Z' }), keep: (extra = {}) => extra, set: () => undefined, around: () => ({}),
  };
}

function setup(api: Handlers, opts: { tenant?: Observable<unknown>; context?: ReturnType<typeof fakeContext>; admin?: boolean } = {}) {
  const calls: Record<string, unknown[][]> = {};
  const fake = new Proxy({}, {
    get: (_, name: string) => name === 'tenant$' ? (opts.tenant ?? EMPTY) : (...args: unknown[]) => {
      (calls[name] ??= []).push(args);
      return (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY;
    },
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
      { provide: IntegrationsApi, useValue: new Proxy({}, { get: (_, name: string) => (...args: unknown[]) => {
        (calls[name] ??= []).push(args);
        return (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY;
      } }) },
      ...(opts.context ? [{ provide: ContextService, useValue: opts.context }] : []),
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => opts.admin ?? true },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  return calls;
}

const service = (id: string, key: string) => ({ id, key, displayName: key, type: 'service', retiredAt: null, firstSeen: '2026-11-01T10:00:00Z', lastSeen: '2026-11-30T10:00:00Z', signalPacks: [] });
const host = (id: string, key: string) => ({ ...service(id, key), type: 'host' });

const filterBox = (f: Fx) => q(f, 'page-filter') as HTMLInputElement;
async function type(f: Fx, value: string) {
  const input = filterBox(f);
  input.value = value;
  input.dispatchEvent(new Event('input'));
  await flush(f);
}
const rowNames = (f: Fx) => Array.from(f.nativeElement.querySelectorAll('tbody tr td:first-child a')).map(a => a.textContent!.trim());

describe('ux1 services and resources filter', () => {
  const services = () => setup({
    resources: () => page([service('s1', 'shop/Orders'), service('s2', 'shop/payments'), service('s3', '<b>x</b>')]),
    health: () => page([]),
  });

  it('#213: with no services and nothing filtered, the empty row says how to send the first telemetry', async () => {
    setup({ resources: () => page([]), health: () => page([]) });
    const f = TestBed.createComponent(ServicesPage);
    await flush(f);
    const empty = f.nativeElement.querySelector('[data-testid="services-empty"]') as HTMLElement;
    expect(empty.textContent).toContain('No services yet.');
    expect(empty.querySelector('a')?.getAttribute('href')).toContain('#send-your-own-apps-telemetry');
  });

  it('#213: services in other environments only: the empty row names the environment, not a first run', async () => {
    setup({ resources: () => page([service('s1', 'shop/Orders')]), health: () => page([]) }, { context: fakeContext('staging') });
    const f = TestBed.createComponent(ServicesPage);
    await flush(f);
    const empty = f.nativeElement.querySelector('[data-testid="services-empty"]') as HTMLElement;
    expect(empty.textContent!.trim()).toBe('No services seen in staging.');
  });

  it('#213: retired services only: the empty row says so and offers them, not a first run', async () => {
    const retired = { ...service('s1', 'shop/Orders'), retiredAt: '2026-11-01T00:00:00Z' };
    setup({ resources: (_type: string, withRetired?: boolean) => page(withRetired ? [retired] : []), health: () => page([]) });
    const f = TestBed.createComponent(ServicesPage);
    await flush(f);
    const empty = f.nativeElement.querySelector('[data-testid="services-empty"]') as HTMLElement;
    expect(empty.textContent!.replace(/\s+/g, ' ').trim()).toBe('No services in use, only retired ones. Show retired');
  });

  it('services_have_their_own_filter_and_no_toolbar_search_hook', async () => {
    services();
    const f = TestBed.createComponent(ServicesPage);
    await flush(f);
    expect(filterBox(f)).not.toBeNull();
    // #208, then page composition: the main search of the page's filter toolbar, named for screen readers, in a named search landmark.
    expect(filterBox(f).getAttribute('aria-label')).toBe('Filter services');
    expect(filterBox(f).closest('[role="search"]')?.getAttribute('aria-label')).toBe('Filter services');
    // The page no longer takes the layout's toolbar search (that left a 200 px box on a phone).
    expect((f.componentInstance as unknown as { onSearch?: unknown }).onSearch).toBeUndefined();
    expect(text(f)).not.toContain('search box');
  });

  it('services_filter_matches_case_insensitively_and_names_the_filter_as_text_when_nothing_matches', async () => {
    services();
    const f = TestBed.createComponent(ServicesPage);
    await flush(f);
    expect(rowNames(f).length).toBe(3);

    await type(f, 'ORDERS');
    expect(rowNames(f)).toEqual(['shop/Orders']);

    // A dot is a character, not a pattern.
    await type(f, 'shop.');
    expect(rowNames(f)).toEqual([]);
    expect(text(f)).toContain('No services match "shop."');

    // Markup in the filter comes out as text.
    await type(f, '<b>x</b>');
    expect(rowNames(f)).toEqual(['<b>x</b>']);
    await type(f, '<i>nope</i>');
    expect(text(f)).toContain('No services match "<i>nope</i>"');
    expect(f.nativeElement.querySelector('tbody i')).toBeNull();

    // A 200-character string doesn't break anything.
    await type(f, 'a'.repeat(200));
    expect(text(f)).toContain(`No services match "${'a'.repeat(200)}"`);
    await type(f, '');
    expect(rowNames(f).length).toBe(3);
  });

  it('resources_filter_is_in_the_page_and_filters_name_and_key', async () => {
    setup({ resources: () => page([host('h1', 'node-1'), host('h2', 'db-host')]) });
    const f = TestBed.createComponent(ResourcesPage);
    await flush(f);
    expect(filterBox(f)).not.toBeNull();
    expect((f.componentInstance as unknown as { onSearch?: unknown }).onSearch).toBeUndefined();
    await type(f, 'NODE');
    expect(rowNames(f)).toEqual(['node-1']);
    await type(f, 'zzz');
    expect(text(f)).toContain('None match "zzz".');
  });
});

describe('ux1 service: firing alerts', () => {
  const svc = { id: 's1', key: 'shop/orders', type: 'service', retiredAt: null, lastSeen: '2026-11-30T10:00:00Z', signalPacks: [], links: [], instances: [],
    health: [{ subjectType: 'service', subjectId: 's1', subjectName: 'shop/orders', environment: 'production', state: 'Degraded', stale: false, reasons: [], since: '2026-11-30T10:00:00Z', evaluatedAt: '2026-11-30T10:01:00Z' }] };
  const alert = (id: string, subjectId: string, environment: string, severity = 'Warning') => ({ id, rule: `rule-${id}`, subjectKey: `service:${subjectId}`, subjectType: 'service', subjectId,
    environment, severity, state: 'Firing', firedAt: '2026-11-30T10:00:00Z', lastEvaluatedAt: '2026-11-30T10:01:00Z', lastValue: 1, noData: false, acknowledgedAt: null, acknowledgedBy: null });
  type Firing = ReturnType<typeof alert>;
  /** Answers like the API: only the asked subject's alerts, in the asked environment (#390). */
  const api = (alerts: Firing[]) => (q: { subjectType: string; subjectId: string; environment?: string }) =>
    page(alerts.filter(a => a.subjectType === q.subjectType && a.subjectId === q.subjectId && (!q.environment || a.environment === q.environment)));
  const open = async (api: Handlers, opts: Parameters<typeof setup>[1] = {}) => {
    const calls = setup({ resource: () => of(svc), topology: () => of({ environment: null, truncated: false, nodes: [], edges: [] }), ...api }, opts);
    const f = TestBed.createComponent(ServicePage);
    f.componentRef.setInput('id', 's1');
    await flush(f);
    return { f, calls };
  };

  it('lists_this_services_firing_alerts_with_a_count_and_links', async () => {
    const { f } = await open({ allAlerts: api([alert('a1', 's1', 'production', 'Critical'), alert('a2', 's2', 'production'), alert('a3', 's1', 'staging')]) });
    expect(q(f, 'service-alerts-count')!.textContent).toContain('(2)');
    const rows = f.nativeElement.querySelectorAll('[data-testid="service-alert"]');
    expect(rows.length).toBe(2);
    // The critical alert first; each row links to its alert.
    expect(rows[0].textContent).toContain('rule-a1');
    expect(rows[0].querySelector('a')!.getAttribute('href')).toContain('alerts/a1');
    expect(rows[0].querySelector('time')).not.toBeNull();
  });

  it('no_firing_alerts_says_so', async () => {
    const { f } = await open({ allAlerts: api([alert('a2', 's2', 'production')]) });
    expect(q(f, 'service-alerts')!.textContent).toContain('No firing alerts.');
    expect(q(f, 'service-alerts-count')!.textContent).toContain('(0)');
  });

  it('another_environment_narrows_the_list', async () => {
    const ctx = fakeContext('');
    const { f, calls } = await open({ allAlerts: api([alert('a1', 's1', 'production'), alert('a3', 's1', 'staging')]) }, { context: ctx });
    expect(f.nativeElement.querySelectorAll('[data-testid="service-alert"]').length).toBe(2);
    expect(f.nativeElement.querySelectorAll('.jc-svc-env').length).toBe(2);
    ctx.environment.set('staging');
    await flush(f);
    expect(f.nativeElement.querySelectorAll('[data-testid="service-alert"]').length).toBe(1);
    // The filter names the environment: the row leaves it out, so the rule keeps the room (#441 R1).
    expect(f.nativeElement.querySelector('.jc-svc-env')).toBeNull();
    expect(text(f)).toContain('rule-a3');
    expect(calls['allAlerts'].length).toBeGreaterThan(1);
    expect((calls['allAlerts'].at(-1)![0] as { environment: string }).environment).toBe('staging');
  });

  it('a_failed_alerts_read_shows_its_own_error_and_the_health_card_still_renders', async () => {
    let fail = true;
    const { f } = await open({ allAlerts: () => fail ? problem() : page([alert('a1', 's1', 'production')]) });
    expect(blocks(f).length).toBe(1);
    expect(blocks(f)[0].textContent).toContain("Couldn't load firing alerts");
    expect(blocks(f)[0].textContent).not.toContain('hunter2');
    expect(text(f)).not.toContain('No firing alerts.');
    expect(q(f, 'service-alerts-count')).toBeNull();
    expect(f.nativeElement.querySelector('.jc-health-card')).not.toBeNull();

    fail = false;
    blocks(f)[0].querySelector<HTMLButtonElement>('[data-testid="load-error-retry"]')!.click();
    await flush(f);
    expect(blocks(f).length).toBe(0);
    expect(f.nativeElement.querySelectorAll('[data-testid="service-alert"]').length).toBe(1);
  });

  it('a_tenant_switch_reads_again_and_none_of_the_old_tenants_rows_stay', async () => {
    const tenant = new BehaviorSubject({ id: 't1' });
    let current = 't1';
    const { f, calls } = await open({ allAlerts: () => (current === 't1' ? page([alert('old', 's1', 'production')]) : new Observable(() => undefined)) }, { tenant });
    expect(text(f)).toContain('rule-old');

    current = 't2';
    tenant.next({ id: 't2' });
    // The new tenant's read never answers, so the page never settles: let the resource start instead of waiting for stability.
    for (let i = 0; i < 4; i++) { f.detectChanges(); await new Promise(r => setTimeout(r, 10)); }
    expect(calls['allAlerts'].length).toBe(2);
    // The new tenant's read hasn't answered: the old rows are gone, not shown as if they were the new tenant's.
    expect(text(f)).not.toContain('rule-old');
    expect(f.nativeElement.querySelectorAll('[data-testid="service-alert"]').length).toBe(0);
  });
});

describe('ux1 read failures show the load error with Retry', () => {
  const cases: { name: string; what: string; make: () => Fx; fail: Handlers; ok: Handlers; after: (f: Fx) => void }[] = [
    {
      name: 'service', what: "Couldn't load the service",
      make: () => { const f = TestBed.createComponent(ServicePage); f.componentRef.setInput('id', 's1'); return f; },
      fail: { resource: problem },
      ok: { resource: () => of({ id: 's1', key: 'shop/orders', type: 'service', retiredAt: null, lastSeen: '2026-11-30T10:00:00Z', signalPacks: [], links: [], health: [], instances: [] }), allAlerts: () => page([]) },
      after: f => expect(text(f)).toContain('shop/orders'),
    },
    {
      name: 'resource', what: "Couldn't load the resource",
      make: () => { const f = TestBed.createComponent(ResourcePage); f.componentRef.setInput('id', 'h1'); return f; },
      fail: { resource: problem },
      ok: { resource: () => of({ id: 'h1', key: 'node-1', displayName: 'node-1', type: 'database', firstSeen: '2026-11-01T10:00:00Z', lastSeen: '2026-11-30T10:00:00Z', attributes: {}, health: [], instances: [] }),
        topology: () => of({ environment: null, truncated: false, nodes: [], edges: [] }), traces: () => page([]) },
      after: f => expect(text(f)).toContain('Identity'),
    },
    {
      name: 'trace', what: "Couldn't load the trace",
      make: () => { const f = TestBed.createComponent(TracePage); f.componentRef.setInput('traceId', 'abc'); return f; },
      fail: { trace: problem },
      ok: { trace: () => of({ traceId: 'abc', truncated: false, spans: [{ spanId: 's', parentSpanId: null, service: 'shop', name: 'GET', status: 'Ok', kind: 'Server', startedAt: '2026-11-30T10:00:00.1234567+00:00', durationMs: 5, events: [], links: [], attributes: {}, environment: null }] }) },
      after: f => expect(text(f)).toContain('1 span ·'),
    },
    {
      name: 'topology', what: "Couldn't load the dependency graph",
      make: () => TestBed.createComponent(TopologyPage),
      fail: { topology: problem, dependencyStats: () => of({ items: [], truncated: false }) },
      ok: { topology: () => of({ environment: null, truncated: false, nodes: [], edges: [] }), dependencyStats: () => of({ items: [], truncated: false }) },
      after: f => expect(text(f)).toContain('No dependencies seen'),
    },
    {
      name: 'integrations', what: "Couldn't load integrations",
      make: () => TestBed.createComponent(IntegrationsPage),
      fail: { plugins: problem, instances: () => page([]) },
      ok: { plugins: () => of([]), instances: () => page([]) },
      after: f => expect(q(f, 'integrations-none')).not.toBeNull(),
    },
    {
      name: 'integration', what: "Couldn't load the integration",
      make: () => { const f = TestBed.createComponent(IntegrationPage); f.componentRef.setInput('id', 'i1'); return f; },
      fail: { instance: problem, plugins: () => of([]) },
      ok: { instance: () => of(instanceDto()), plugins: () => of([]), destinations: () => of({ destinations: [], etag: 'd1' }), externalRefs: () => page([]) },
      after: f => expect(q(f, 'integration-health')).not.toBeNull(),
    },
    {
      name: 'external reference', what: "Couldn't load the reference",
      make: () => { const f = TestBed.createComponent(ExternalRefPage); f.componentRef.setInput('id', 'i1'); f.componentRef.setInput('ref', 'r1'); return f; },
      fail: { externalRef: problem },
      ok: { externalRef: () => of({ id: 'r1', instanceId: 'i1', instanceName: 'Jobs', kind: 'job', externalId: 'x', displayName: 'Nightly', attributes: {}, stale: false, staleAt: null,
        firstSeen: '2026-11-28T10:00:00Z', lastSeen: '2026-11-30T10:00:00Z', mappings: [], etag: 'e' }) },
      after: f => expect(q(f, 'ref-name')!.textContent).toContain('Nightly'),
    },
  ];

  for (const c of cases) {
    it(`${c.name}_read_failure_shows_the_block_with_no_empty_sentence_and_retry_recovers`, async () => {
      let fail = true;
      const handlers: Handlers = Object.fromEntries(Object.keys({ ...c.fail, ...c.ok }).map(k => [k, ((...a: never[]) => (fail ? (c.fail[k] ?? c.ok[k]) : (c.ok[k] ?? c.fail[k]))(...a)) as Handlers[string]]));
      setup(handlers);
      const f = c.make();
      await flush(f);
      expect(blocks(f).length).toBeGreaterThan(0);
      expect(blocks(f)[0].textContent).toContain(c.what);
      expect(text(f)).not.toContain('hunter2');
      // The page never says "nothing" next to the failure.
      expect(text(f)).not.toMatch(/No dependencies seen|No instances|No integration plugins|Not mapped to anything/);

      fail = false;
      blocks(f)[0].querySelector<HTMLButtonElement>('[data-testid="load-error-retry"]')!.click();
      await flush(f);
      expect(blocks(f).map(b => b.textContent), 'blocks left after Retry').toEqual([]);
      c.after(f);
    });
  }

  function instanceDto() {
    return { id: 'i1', pluginKey: 'k', pluginName: 'K', name: 'Jobs', state: 'Enabled', stateReason: null, intervalSeconds: 300, configVersion: 1, capabilities: [],
      health: { runtime: 'ok', connectivity: 'ok', authentication: 'ok', collection: 'ok', freshness: 'ok', freshnessSeconds: 1, lastFailure: null, lastFailureDetail: null, consecutiveFailures: 0 },
      lastSuccessAt: '2026-11-29T10:00:00.0000000+00:00', lastRunAt: null, nextRunAt: null, config: null, scope: null, secretRefs: null, lastValidation: null,
      createdBy: 'a', createdAt: '2026-11-28T00:00:00Z', updatedBy: 'a', updatedAt: '2026-11-28T00:00:00Z', etag: 'e1' };
  }
});

describe('ux1 times carry their zone', () => {
  const zoned = /(UTC|GMT[+-]?\d*)/;
  const raw = /\d{4}-\d{2}-\d{2}T\d{2}:\d{2}/;

  it('timeline_times_are_formatted_with_a_zone_not_raw_iso', async () => {
    setup({ timeline: () => of({ truncated: false, entries: [{ at: '2026-11-30T13:48:50.0000000+00:00', type: 'health', title: 'Degraded', detail: '', state: 'Degraded', id: null, environment: 'production' }] }) });
    const f = TestBed.createComponent(TimelinePage);
    await flush(f);
    const cell = f.nativeElement.querySelector('tbody td time') as HTMLElement;
    expect(cell.textContent).toMatch(zoned);
    expect(text(f)).not.toMatch(raw);
    expect(cell.getAttribute('datetime')).toContain('2026-11-30T13:48:50');
  });

  it('resource_identity_and_trace_summary_show_a_zone', async () => {
    setup({ resource: () => of({ id: 'h1', key: 'n', displayName: 'n', type: 'database', firstSeen: '2026-11-01T10:00:00.1234567+00:00', lastSeen: '2026-11-30T10:00:00Z',
      attributes: {}, health: [], instances: [] }) });
    const f = TestBed.createComponent(ResourcePage);
    f.componentRef.setInput('id', 'h1');
    await flush(f);
    expect(text(f)).not.toMatch(raw);
    expect(text(f)).toMatch(zoned);
  });
});

describe('ux1 topology resize watch', () => {
  it('observes_the_graph_and_disconnects_on_destroy', async () => {
    const real = window.ResizeObserver;
    const watched: unknown[] = [];
    let disconnected = 0;
    window.ResizeObserver = class { observe(el: unknown) { watched.push(el); } unobserve() { /* */ } disconnect() { disconnected++; } } as unknown as typeof ResizeObserver;
    try {
      setup({ topology: () => of({ environment: null, truncated: false, nodes: [], edges: [] }), dependencyStats: () => of({ items: [], truncated: false }) });
      const f = TestBed.createComponent(TopologyPage);
      await flush(f);
      // cytoscape loads on demand after the first render.
      for (let i = 0; i < 50 && watched.length === 0; i++) { await new Promise(r => setTimeout(r, 20)); f.detectChanges(); }
      expect(watched.length).toBe(1);
      f.destroy();
      expect(disconnected).toBe(1);
    } finally {
      window.ResizeObserver = real;
    }
  });
});
