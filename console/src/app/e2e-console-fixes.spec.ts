import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { Subject, of, throwError } from 'rxjs';
import { ApiService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { PlatformOverview, Topology } from '../../projects/juice-js/observability/src/lib/core/models';
import { TopologyPage } from '../../projects/juice-js/observability/src/lib/pages/topology.page';
import { PlatformPanel } from '../../projects/juice-js/observability/src/lib/shared/platform-panel';

type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); await f.whenStable(); f.detectChanges(); };

// jsdom has no canvas, so the graph library is a stub that accepts any call.
vi.mock('cytoscape', () => {
  const stub: unknown = new Proxy(function () { /* callable */ }, { get: (_, k) => (k === 'then' ? undefined : stub), apply: () => stub });
  return { default: () => stub };
});

describe('e2e console fixes', () => {
  it('a plugin edge in the URL never asks the dependency endpoint, even before the topology has loaded', async () => {
    const topology$ = new Subject<Topology>();
    const dependency = vi.fn(() => of({ count: 0, errorRate: 0, p95Ms: 0, errorTraces: [], slowestTraces: [], lastSeen: null }));
    TestBed.configureTestingModule({
      providers: [provideRouter([]), provideNoopAnimations(), { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } },
        { provide: ApiService, useValue: { topology: () => topology$, dependencyStats: () => of({ items: [], truncated: false }), dependency, environments: () => of([]), tenant$: of({ id: 't1' }) } }],
    });
    const fixture = TestBed.createComponent(TopologyPage);
    fixture.componentRef.setInput('edge', 'ie-1');
    fixture.detectChanges(); await new Promise(r => setTimeout(r, 50)); fixture.detectChanges();
    expect(dependency).not.toHaveBeenCalled();
    topology$.next({ environment: null, truncated: false, nodes: [{ id: 'a', type: 'service', displayName: 'a', health: 'Healthy' }, { id: 'b', type: 'service', displayName: 'b', health: 'Healthy' }],
      edges: [], integration: { truncated: false, edges: [{ id: 'ie-1', source: 'a', target: 'b', relation: 'PublishesTo', confidence: 'declared', evidenceSource: 'integration:x',
        instanceId: 'i1', integration: 'Jobs', evidence: 'e', firstSeen: '2026-11-28T00:00:00Z', lastSeen: '2026-11-29T10:00:00Z' }] } });
    await flush(fixture);
    expect(dependency).not.toHaveBeenCalled();
    expect(fixture.nativeElement.querySelector('[data-testid="integration-edge"]')).not.toBeNull();
  });

  it('the platform panel hides, without an error, for a user the API gives no tenant (403)', async () => {
    TestBed.configureTestingModule({
      providers: [{ provide: ApiService, useValue: { tenant$: throwError(() => ({ status: 403 })), platformOverview: () => of() } }],
    });
    const fixture = TestBed.createComponent(PlatformPanel);
    await flush(fixture);
    expect(fixture.nativeElement.textContent.trim()).toBe('');
  });

  it('the platform panel still surfaces a failure that is not a 403', async () => {
    TestBed.configureTestingModule({
      providers: [{ provide: ApiService, useValue: { tenant$: throwError(() => ({ status: 500 })), platformOverview: () => of() } }],
    });
    const fixture = TestBed.createComponent(PlatformPanel);
    await expect((async () => { await flush(fixture); })()).rejects.toMatchObject({ status: 500 });
  });

  it('a platform user (operator) still sees the panel', async () => {
    TestBed.configureTestingModule({
      providers: [{ provide: ApiService, useValue: { tenant$: of({ id: 't1', canOperate: true }), platformOverview: () => of() } }],
    });
    const fixture = TestBed.createComponent(PlatformPanel);
    // The operator's 15 s read timer keeps the fixture unstable, so wait a tick rather than for stability.
    fixture.detectChanges(); await new Promise(r => setTimeout(r, 50)); fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('#jc-platform-title')).not.toBeNull();
    fixture.destroy();
  });

  it('a dependency edge from ?edge= loads its details once the topology arrives', async () => {
    const topology$ = new Subject<Topology>();
    const dependency = vi.fn(() => of({ count: 7, errorRate: 0, p95Ms: 10, errorTraces: [], slowestTraces: [], lastSeen: null }));
    TestBed.configureTestingModule({
      providers: [provideRouter([]), provideNoopAnimations(), { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } },
        { provide: ApiService, useValue: { topology: () => topology$, dependencyStats: () => of({ items: [], truncated: false }), dependency, environments: () => of([]), tenant$: of({ id: 't1' }) } }],
    });
    const fixture = TestBed.createComponent(TopologyPage);
    fixture.componentRef.setInput('edge', 'trace-1');
    fixture.detectChanges(); await new Promise(r => setTimeout(r, 50)); fixture.detectChanges();
    expect(dependency).not.toHaveBeenCalled();
    topology$.next({ environment: null, truncated: false, nodes: [{ id: 'a', type: 'service', displayName: 'a', health: 'Healthy' }, { id: 'b', type: 'service', displayName: 'b', health: 'Healthy' }],
      edges: [{ id: 'trace-1', source: 'a', target: 'b', relation: 'calls', confidence: 'Observed', evidenceSource: 'traces', spanCount: 5,
        firstSeen: '2026-11-28T00:00:00Z', lastSeen: '2026-11-29T10:00:00Z' }] });
    await flush(fixture);
    expect(dependency).toHaveBeenCalledWith('trace-1', expect.anything());
    expect(fixture.nativeElement.textContent).toContain('7');
  });
});

describe('platform_panel_without_capacity', () => {
  const overview: PlatformOverview = { at: '2026-11-30T10:00:00Z', sampledAt: '2026-11-30T09:59:50Z', status: 'ok', workers: [], backlogs: [], ingestion: null, clickHouse: null, disk: null };

  it('the panel shows the platform and no capacity view: that is the capacity module\'s Overview panel', async () => {
    TestBed.configureTestingModule({
      providers: [{ provide: ApiService, useValue: { tenant$: of({ id: 't1', canOperate: true }), platformOverview: () => of(overview) } }],
    });
    const fixture = TestBed.createComponent(PlatformPanel);
    fixture.detectChanges(); await new Promise(r => setTimeout(r, 50)); fixture.detectChanges();
    const text: string = fixture.nativeElement.textContent;
    for (const part of ['Platform', 'Workers', 'Ingestion', 'ClickHouse', 'Disk']) expect(text).toContain(part);
    expect(text).not.toMatch(/Capacity|calibrat/i);
    fixture.destroy();
  });

  it('the overview has no capacity member any more', () => {
    // @ts-expect-error the capacity view left the core with core 2.0 M5
    const gone: PlatformOverview['capacity'] = undefined;
    expect(gone).toBeUndefined();
  });
});
