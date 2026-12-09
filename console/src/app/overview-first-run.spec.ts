import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, of, throwError } from 'rxjs';
import { ApiService, ContextService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { OverviewPage } from '../../projects/juice-js/observability/src/lib/pages/overview.page';

const open = async (services: unknown[], environment = '') => {
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({ providers: [provideRouter([]), provideNoopAnimations(),
    { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } },
    { provide: ContextService, useValue: { environment: () => environment, range: () => '1h', absolute: () => null, window: () => ({ from: '2026-12-01T10:00:00Z', to: '2026-12-01T11:00:00Z' }), keep: (extra = {}) => extra, set: () => undefined, around: () => ({}) } },
    { provide: ApiService, useValue: { tenant$: EMPTY, tenantKnown: () => false, environments: () => of([]),
      health: () => of({ items: services, nextCursor: null }), allAlerts: () => of({ items: [], nextCursor: null }),
      overview: () => throwError(() => ({ status: 404 })), releases: () => of({ items: [], truncated: false }) } }] });
  const f = TestBed.createComponent(OverviewPage);
  f.detectChanges(); await f.whenStable(); f.detectChanges();
  return f.nativeElement as HTMLElement;
};

describe('the Overview on a first run', () => {
  it('says it waits for the first telemetry, with no zero cards and no "healthy" line, when no service was seen', async () => {
    const page = await open([]);
    expect(page.querySelector('[data-testid="overview-first-run"]')!.textContent).toContain('Waiting for first telemetry (about 2 min)');
    expect(page.querySelector('[data-testid="number-healthy"]')).toBeNull();
    expect(page.textContent).not.toContain('healthy');
  });

  it('keeps the cards when there are services, or when an environment is chosen', async () => {
    const service = { subjectType: 'service', subjectId: 's1', subjectName: 'orders', environment: 'production', state: 'Healthy', stale: false, reasons: [], since: '2026-12-01T09:00:00Z' };
    for (const page of [await open([service]).then(p => p.cloneNode(true) as HTMLElement), await open([], 'staging')]) {
      expect(page.querySelector('[data-testid="overview-first-run"]')).toBeNull();
      expect(page.querySelector('[data-testid="number-healthy"]')).not.toBeNull();
    }
  });
});
