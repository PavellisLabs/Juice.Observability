import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { Observable, Subject, of, throwError } from 'rxjs';
import { ApiService, CORE_CONSOLE_MODULE, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { PlatformOverview } from '../../projects/juice-js/observability/src/lib/core/models';
import { PlatformPage } from '../../projects/juice-js/observability/src/lib/pages/platform.page';

type Fx = { nativeElement: HTMLElement; detectChanges(): void };
// The panel's one-second tick keeps the app unstable, so whenStable never settles: let the microtasks and the resource run instead.
const settle = async (f: Fx) => { for (let i = 0; i < 4; i++) { f.detectChanges(); await new Promise(r => setTimeout(r, 10)); } };

const overview: PlatformOverview = {
  at: '2026-12-09T10:00:00Z', sampledAt: '2026-12-09T09:59:50Z', status: 'ok',
  workers: [{ name: 'health', state: 'ok', level: 'ok', utilisation: 0.1, lastPassEndedAt: '2026-12-09T09:59:40Z' }], backlogs: [],
  ingestion: { signals: [{ name: 'traces', level: 'ok', acceptedPerSecond: 12, refusedPerSecond: 0, droppedPerSecond: 0 }], queues: [] },
  clickHouse: { cores: 0.5, coresAvailable: 4, cpuLevel: 'ok', runningQueries: 1, insertP95Seconds: 0.02, insertsInFlight: 0, insertLevel: 'ok', reads: [] },
  disk: { level: 'ok', used: 1e9, free: 9e9, total: 1e10, bytesPerDay: 1e8, needAtRetention: 3e9, daysUntilFull: null, estimated: false },
} as unknown as PlatformOverview;

function setup(canOperate: boolean, platformOverview: () => Observable<PlatformOverview>, tenant$: Observable<unknown> = of({ id: 't1', canOperate })) {
  const calls = { platformOverview: 0 };
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(),
      { provide: ApiService, useValue: { tenant$, platformOverview: () => { calls.platformOverview++; return platformOverview(); } } },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => canOperate }, { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => false },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  const f = TestBed.createComponent(PlatformPage);
  return { f, calls };
}
const needsRole = (f: Fx) => f.nativeElement.querySelector('[data-testid="needs-role"]');

describe('Admin › Platform page (Overview 2.2 C)', () => {
  it('an operator sees the full panel: workers, ingestion, ClickHouse and disk', async () => {
    const { f } = setup(true, () => of(overview));
    await settle(f);
    expect(f.nativeElement.querySelector('h1')!.textContent).toBe('Platform');
    const text = f.nativeElement.textContent!;
    for (const part of ['Workers', 'Health evaluation', 'Ingestion', 'ClickHouse', 'Disk']) expect(text).toContain(part);
    expect(needsRole(f)).toBeNull();
  });

  it('#393: the running ClickHouse queries read "1 query", "3 queries"', async () => {
    for (const [n, text] of [[1, '1 query running'], [3, '3 queries running']] as const) {
      const { f } = setup(true, () => of({ ...overview, clickHouse: { ...overview.clickHouse!, runningQueries: n } }));
      await settle(f);
      expect(f.nativeElement.textContent).toContain(text);
    }
  });

  it("a viewer's direct URL shows the role it needs and asks nothing", async () => {
    const { f, calls } = setup(false, () => of(overview));
    await settle(f);
    expect(needsRole(f)!.textContent).toBe('Needs the operator or admin role.');
    expect(f.nativeElement.querySelector('#jc-platform-title')).toBeNull();
    expect(calls.platformOverview).toBe(0);
  });

  it('a 403 mid-session hides the panel and shows the role it needs, without an error', async () => {
    const { f } = setup(true, () => throwError(() => ({ status: 403 })));
    await settle(f);
    expect(needsRole(f)!.textContent).toBe('Needs the operator or admin role.');
    expect(f.nativeElement.querySelector('#jc-platform-title')).toBeNull();
    expect(f.nativeElement.querySelector('jc-load-error')).toBeNull();
  });

  it('a 403 from the tenant read, with an operator token, shows the role it needs and asks nothing', async () => {
    const { f, calls } = setup(true, () => of(overview), throwError(() => ({ status: 403 })));
    await settle(f);
    expect(needsRole(f)!.textContent).toBe('Needs the operator or admin role.');
    expect(f.nativeElement.querySelector('#jc-platform-title')).toBeNull();
    expect(f.nativeElement.querySelector('jc-load-error')).toBeNull();
    expect(calls.platformOverview).toBe(0);
  });

  it('changing tenant restarts the reads', async () => {
    const tenant$ = new Subject<unknown>();
    const { f, calls } = setup(true, () => of(overview), tenant$);
    await settle(f);
    expect(calls.platformOverview).toBe(0);
    tenant$.next({ id: 't1', canOperate: true });
    await settle(f);
    expect(calls.platformOverview).toBe(1);
    tenant$.next({ id: 't2', canOperate: true });
    await settle(f);
    expect(calls.platformOverview).toBe(2);
  });

  it('is the core route "platform", titled "Platform · Pavellis Observability"', () => {
    expect(CORE_CONSOLE_MODULE.routes.find(r => r.path === 'platform')?.title).toBe('Platform · Pavellis Observability');
  });
});
