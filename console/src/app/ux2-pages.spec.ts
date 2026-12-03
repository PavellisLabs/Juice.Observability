import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, of } from 'rxjs';
import { ApiService, ContextService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { OverviewPage } from '../../projects/juice-js/observability/src/lib/pages/overview.page';
import { TopologyPage, integrationEdgeElements, relationLabel, relationText } from '../../projects/juice-js/observability/src/lib/pages/topology.page';
import { PlatformPanel, platformLabel } from '../../projects/juice-js/observability/src/lib/shared/platform-panel';
import { MetricExplorer } from '../../projects/juice-js/observability/src/lib/shared/telemetry';
import { PlatformOverview, Topology } from '../../projects/juice-js/observability/src/lib/core/models';

// jsdom has no canvas, so the graph library is a stub that accepts any call.
vi.mock('cytoscape', () => {
  const stub: unknown = new Proxy(function () { /* callable */ }, { get: (_, k) => (k === 'then' ? undefined : stub), apply: () => stub });
  return { default: () => stub };
});

type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const text = (f: Fx) => (f.nativeElement.textContent ?? '').replace(/\s+/g, ' ');
const options = { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } };
const context = () => ({ environment: () => '', range: () => '1h', absolute: () => null, window: () => ({ from: '2026-12-01T10:00:00Z', to: '2026-12-01T11:00:00Z' }),
  keep: (extra = {}) => extra, set: () => undefined, around: () => ({}) });

describe('ux2 overview (critical-two-meanings)', () => {
  const alert = (id: string, severity: string) => ({ id, rule: 'ErrorRate', subjectKey: 'shop/orders', severity, firedAt: '2026-12-01T10:00:00Z', acknowledgedBy: null });
  const open = async () => {
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideNoopAnimations(), options, { provide: ContextService, useValue: context() },
      { provide: ApiService, useValue: { tenant$: EMPTY, tenantKnown: () => false, environments: () => of([]),
        health: () => of({ items: [{ subjectType: 'service', subjectId: 's1', subjectName: 'orders', environment: 'production', state: 'Critical', stale: false, reasons: [], since: '2026-12-01T09:00:00Z' }], nextCursor: null }),
        allAlerts: () => of({ items: [alert('a1', 'Critical'), alert('a2', 'Critical'), alert('a3', 'Warning'), alert('a4', 'Info')], nextCursor: null }) } }] });
    const f = TestBed.createComponent(OverviewPage);
    await flush(f);
    return f;
  };

  it('the health tiles have an h2 "Service health", and the alert count says "critical severity"', async () => {
    const f = await open();
    const h2 = Array.from((f.nativeElement as HTMLElement).querySelectorAll('h2')).find(h => h.textContent?.trim() === 'Service health');
    expect(h2).toBeDefined();
    expect(h2!.nextElementSibling!.classList).toContain('jc-tiles');
    expect(text(f)).toContain('(4 firing · 2 critical severity)');
  });

  it('alert severities are jc-severity badges: Critical and Warning differ, all carry an icon', async () => {
    const f = await open();
    const badges = Array.from((f.nativeElement as HTMLElement).querySelectorAll('.jc-sev'));
    expect(badges.length).toBe(4);
    expect(badges.map(b => b.className.match(/jc-sev-(\w+)/)![1])).toEqual(['critical', 'critical', 'warning', 'info']);
    expect(badges.every(b => b.querySelector('[data-testid="sev-icon"]'))).toBe(true);
    // The tiles' health badges carry no icon: the icon is what separates a severity from a health state.
    expect(f.nativeElement.querySelector('.jc-tile jc-health [data-testid="sev-icon"], .jc-tile jc-health [role="img"], .jc-tile jc-health svg')).toBeNull();
  });
});

describe('ux2 platform labels', () => {
  const overview = (over: Partial<PlatformOverview> = {}): PlatformOverview => ({
    at: '2026-12-01T10:00:00Z', sampledAt: '2026-12-01T10:00:00Z', status: 'ok',
    workers: [
      { name: 'notifications-holds', state: 'ok', level: 'ok', lastPassEndedAt: null, intervalSeconds: 10, passSeconds: null, utilisation: null },
      { name: 'retention', state: 'off', level: 'bad', lastPassEndedAt: null, intervalSeconds: 10, passSeconds: null, utilisation: null },
      { name: 'new-thing', state: 'ok', level: 'ok', lastPassEndedAt: null, intervalSeconds: 10, passSeconds: null, utilisation: null },
    ],
    backlogs: [{ name: 'outbox', state: 'ok', level: 'ok', ageSeconds: 1, lineSeconds: 60 }],
    ingestion: null, disk: null,
    clickHouse: { cores: 1, coresAvailable: 2, cpuLevel: 'ok', runningQueries: 0, insertsInFlight: 0, insertP95Seconds: 0.1, insertLevel: 'ok',
      reads: [{ name: 'juice:api:/traces/query', count: 3, p95Seconds: 0.2, level: 'ok' }, { name: 'juice:rules', count: 1, p95Seconds: 0.1, level: 'ok' }] },
    ...over,
  });

  it('shows plain names, keeps the raw name in the title, and gives `off` the neutral class whatever its level', async () => {
    TestBed.configureTestingModule({ providers: [{ provide: ApiService, useValue: { tenant$: of({ id: 't1', canOperate: true }), platformOverview: () => of(overview()) } }] });
    const f = TestBed.createComponent(PlatformPanel);
    f.detectChanges(); await new Promise(r => setTimeout(r, 50)); f.detectChanges();
    const t = text(f);
    expect(t).not.toContain('notifications-holds');
    expect(t).not.toContain('juice:');
    expect(t).not.toMatch(/\b[a-z]+-[a-z]+\b(?! backlog)/);
    expect(t).toContain('Notification holds');
    expect(t).toContain('New thing');
    expect(t).toContain('API: traces query');
    expect(t).toContain('Outbox backlog');
    const rows = Array.from((f.nativeElement as HTMLElement).querySelectorAll<HTMLElement>('.jc-list-row'));
    expect(rows.find(r => r.title === 'notifications-holds')).toBeDefined();
    const retention = rows.find(r => r.title === 'retention')!;
    expect(retention.querySelector('.jc-badge')!.className).toContain('jc-health-none');
    expect(retention.querySelector('.jc-badge')!.className).not.toContain('jc-health-unhealthy');
    f.destroy();
  });

  it('platformLabel covers the known names, the API routes and the unknown', () => {
    expect(platformLabel('incident-notices')).toBe('Incident notices');
    expect(platformLabel('juice:sampler')).toBe('Platform sampler');
    expect(platformLabel('juice:api:/telemetry/traces/{traceId}')).toBe('API: telemetry traces');
    expect(platformLabel('new-thing')).toBe('New thing');
    expect(platformLabel('')).toBe('—');
    expect(platformLabel('<b>x</b>')).toContain('<b>');
  });
});

describe('ux2 graph labels', () => {
  const node = (id: string) => ({ id, type: 'service', displayName: id, health: 'Healthy' as const });
  it('relation labels are words, inferred keeps its marker, and odd text stays text', () => {
    expect(relationLabel({ relation: 'usesDatabase', confidence: 'Observed' })).toBe('uses database');
    expect(relationLabel({ relation: 'usesDatabase', confidence: 'Inferred' })).toBe('uses database (inferred)');
    expect(relationLabel({ relation: 'calls', confidence: 'observed' })).toBe('calls');
    expect(relationLabel({ relation: '', confidence: 'observed' })).toBe('—');
    expect(relationText('<b>x</b>')).toContain('<b>');
    expect(relationText('publishesTo')).toBe('publishes to');
    expect(relationText('HTTP')).toBe('HTTP');
    expect(integrationEdgeElements({ environment: null, truncated: false, nodes: [node('a'), node('b')], edges: [], integration: { truncated: false, edges: [{
      id: 'e', source: 'a', target: 'b', relation: 'PublishesTo', confidence: 'declared', evidenceSource: 'x', instanceId: 'i', integration: 'Jobs', evidence: 'e',
      firstSeen: '2026-12-01T00:00:00Z', lastSeen: '2026-12-01T00:00:00Z' }] } } as Topology, new Set(['a', 'b']))[0].data.label).toBe('Jobs · publishes to');
  });

  const open = async (topology: Topology, edge?: string) => {
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideNoopAnimations(), options, { provide: ContextService, useValue: { ...context(), environment: () => 'production' } },
      { provide: ApiService, useValue: { topology: () => of(topology), dependencyStats: () => of({ items: [], truncated: false }),
        dependency: () => of({ count: 0, errorRate: 0, p95Ms: 0, errorTraces: [], slowestTraces: [], lastSeen: null }), environments: () => of([]), tenant$: EMPTY } }] });
    const f = TestBed.createComponent(TopologyPage);
    if (edge) f.componentRef.setInput('edge', edge);
    await flush(f);
    return f;
  };

  it('nodes without drawn edges show the empty sentence; one drawn edge hides it; the panel shows the relation as words', async () => {
    const bare = await open({ environment: 'production', truncated: false, nodes: [node('a'), node('b')], edges: [] });
    expect(text(bare)).toContain('No dependencies seen in production. Services appear here once they send traces that call each other or a database.');
    TestBed.resetTestingModule();
    const edge = { id: 'x1', source: 'a', target: 'b', relation: 'usesDatabase', confidence: 'Inferred', spanCount: 3, firstSeen: '2026-12-01T00:00:00Z', lastSeen: '2026-12-01T00:00:00Z' };
    const withEdge = await open({ environment: 'production', truncated: false, nodes: [node('a'), node('b')], edges: [edge] } as Topology, 'x1');
    expect(text(withEdge)).not.toContain('No dependencies seen');
    expect(withEdge.nativeElement.querySelector('[data-testid="edge-relation"]')!.textContent).toContain('uses database');
    expect(text(withEdge)).not.toContain('usesDatabase');
  });

  it('the graph box carries the Console font the graph was styled with', async () => {
    const f = await open({ environment: 'production', truncated: false, nodes: [node('a')], edges: [] });
    await new Promise(r => setTimeout(r, 50));
    const box = (f.nativeElement as HTMLElement).querySelector<HTMLElement>('.jc-graph')!;
    expect(box.dataset['font']).toBe(getComputedStyle(box).fontFamily);
  });
});

describe('ux2 metrics units (units-braces)', () => {
  it('the picker and the chart title never show braces', async () => {
    vi.stubGlobal('ResizeObserver', class { observe() { /* none */ } unobserve() { /* none */ } disconnect() { /* none */ } });
    TestBed.configureTestingModule({ providers: [provideNoopAnimations(), options, { provide: ContextService, useValue: context() },
      { provide: ApiService, useValue: {
        metrics: () => of({ items: [{ name: 'queue.depth', type: 'Gauge', unit: '{request}' }, { name: 'charge.rate', type: 'Sum', unit: '{charge}/s' }] }),
        series: () => of({ name: 'queue.depth', aggregation: 'rate', unit: '{request}', stepSeconds: 60, points: [] }) } }] });
    const f = TestBed.createComponent(MetricExplorer);
    await flush(f);
    const title = (f.componentInstance as unknown as { title(): string }).title();
    expect(title).toBe('queue.depth — rate per second (requests/s)');
    expect(title).not.toMatch(/[{}]/);
    expect(text(f)).not.toMatch(/[{}]/);
    const unit = (f.componentInstance as unknown as { unit(u: string): string }).unit;
    expect(unit('{request}')).toBe('requests');
    expect(unit('{charge}/s')).toBe('charge/s');
  });
});
