import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideJuiceObservability } from '@juice-js/observability';
import { BrowserApi } from '../../../projects/juice-js/observability/src/lib/pages/browser/browser-api';
import { BrowserAppPage } from '../../../projects/juice-js/observability/src/lib/pages/browser/browser-app.page';
import { BROWSER_ROUTES, BrowserAppsPage } from '../../../projects/juice-js/observability/src/lib/pages/browser/browser.routes';
import { formatVital, rateVital } from '../../../projects/juice-js/observability/src/lib/pages/browser/vitals';
import { StubPage, settle } from './testing';

// RUM-4: the Browser views over /api/v1/tenants/{id}/rum.

const TENANT = { items: [{ id: 't1', key: 'k', displayName: 'T' }] };

function setup() {
  TestBed.configureTestingModule({
    providers: [provideRouter([{ path: '**', component: StubPage }]), provideHttpClient(), provideHttpClientTesting(), provideJuiceObservability({ approvalCount: false })],
  });
  return TestBed.inject(HttpTestingController);
}

async function tenant(http: HttpTestingController) {
  await settle(2);
  http.expectOne('/api/v1/tenants').flush(TENANT);
  await settle(2);
}

describe('Browser views (RUM-4)', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('rates_vitals_by_the_web_vitals_thresholds', () => {
    expect(rateVital('lcp', 2500)).toBe('good');
    expect(rateVital('lcp', 2501)).toBe('needs-improvement');
    expect(rateVital('inp', 501)).toBe('poor');
    expect(rateVital('cls', 0.1)).toBe('good');
    expect(rateVital('lcp', null)).toBeNull();
    expect(formatVital('cls', 0.123)).toBe('0.12');
    expect(formatVital('lcp', 1234.4)).toBe('1234 ms');
    expect(formatVital('inp', null)).toBe('—');
  });

  it('routes_overview_and_one_app', () => {
    expect(BROWSER_ROUTES.map(r => r.path)).toEqual(['', ':app']);
    expect(BROWSER_ROUTES[0].title).toBe('Browser · Pavellis Observability');
    expect(typeof BROWSER_ROUTES[1].loadComponent).toBe('function');
  });

  it('client_splits_the_app_key_and_drops_empty_filters', async () => {
    const http = setup();
    TestBed.inject(BrowserApi).pages({ app: 'shop/web', environment: '', from: 'a', to: 'b' }).subscribe();
    await tenant(http);
    const req = http.expectOne(r => r.url === '/api/v1/tenants/t1/rum/pages');
    expect(req.request.params.get('namespace')).toBe('shop');
    expect(req.request.params.get('service')).toBe('web');
    expect(req.request.params.has('environment')).toBe(false);
    expect(req.request.params.get('from')).toBe('a');
    req.flush({ items: [] });

    TestBed.inject(BrowserApi).errors({ app: 'web', environment: 'prod', from: 'a', to: 'b' }).subscribe();
    await settle(2);
    const plain = http.expectOne(r => r.url === '/api/v1/tenants/t1/rum/errors');
    expect(plain.request.params.has('namespace')).toBe(false);
    expect(plain.request.params.get('service')).toBe('web');
    expect(plain.request.params.get('environment')).toBe('prod');
    plain.flush({ items: [], narrow: false });
  });

  it('overview_lists_apps_with_rated_vitals_and_links_each', async () => {
    const http = setup();
    const fixture = TestBed.createComponent(BrowserAppsPage);
    fixture.detectChanges();
    await tenant(http);
    http.expectOne(r => r.url === '/api/v1/tenants/t1/rum/apps').flush({ items: [
      { namespace: 'shop', service: 'web', environment: 'prod', pageViews: 12, lcp: 4100, inp: 120, cls: 0.05, errors: 3, apiP95: 250 },
    ] });
    await settle(2);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const row = el.querySelector('[data-testid="browser-app"]')!;
    expect(row.querySelector('a')!.getAttribute('href')).toContain('/browser/shop%2Fweb');
    expect([...row.querySelectorAll('[data-testid="vital-rating"]')].map(b => b.textContent!.trim())).toEqual(['Poor', 'Good', 'Good']);
  });

  it('overview_without_telemetry_says_how_to_start', async () => {
    const http = setup();
    const fixture = TestBed.createComponent(BrowserAppsPage);
    fixture.detectChanges();
    await tenant(http);
    http.expectOne(r => r.url === '/api/v1/tenants/t1/rum/apps').flush({ items: [] });
    await settle(2);
    fixture.detectChanges();
    expect((fixture.nativeElement as HTMLElement).querySelector('[data-testid="browser-empty"]')).not.toBeNull();
  });

  it('a_capped_raw_read_asks_to_narrow_the_range', async () => {
    const http = setup();
    const fixture = TestBed.createComponent(BrowserAppPage);
    fixture.componentRef.setInput('app', 'web');
    fixture.componentRef.setInput('tab', 'errors');
    fixture.detectChanges();
    await tenant(http);
    http.expectOne(r => r.url === '/api/v1/tenants/t1/rum/errors').flush({ items: [], narrow: true });
    await settle(2);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="browser-narrow"]')!.textContent).toContain('Narrow the range');
    expect(el.querySelector('[data-testid="browser-errors"]')).toBeNull();
  });

  it('a_slow_page_opens_its_api_requests', async () => {
    const http = setup();
    const fixture = TestBed.createComponent(BrowserAppPage);
    fixture.componentRef.setInput('app', 'shop/web');
    fixture.componentRef.setInput('route', '/cart');
    fixture.detectChanges();
    await tenant(http);
    const req = http.expectOne(r => r.url === '/api/v1/tenants/t1/rum/pages/api');
    expect(req.request.params.get('route')).toBe('/cart');
    // The raw drill reads at most 24 hours.
    expect(Date.parse(req.request.params.get('to')!) - Date.parse(req.request.params.get('from')!)).toBeLessThanOrEqual(24 * 3_600_000);
    req.flush({ items: [{ host: 'api.shop', method: 'GET', template: '/api/cart/{id}', count: 4, errors: 1, p50: 80, p95: 300 }], narrow: false });
    await settle(2);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="browser-route"]')!.textContent).toBe('/cart');
    const cells = [...el.querySelectorAll('[data-testid="browser-request"] td')].map(td => td.textContent!.trim());
    expect(cells[0]).toBe('GET /api/cart/{id}');
    expect(cells.length).toBe(6);
    http.expectNone(r => r.url.endsWith('/rum/pages'));
  });

  it('a_custom_range_over_24_hours_reads_its_last_24_hours_raw_and_the_whole_range_from_the_rollup', async () => {
    const http = setup();
    await TestBed.inject(Router).navigateByUrl('/x?from=2026-12-01T00:00:00.000Z&to=2026-12-05T00:00:00.000Z');
    const fixture = TestBed.createComponent(BrowserAppPage);
    fixture.componentRef.setInput('app', 'web');
    fixture.componentRef.setInput('tab', 'errors');
    fixture.detectChanges();
    await tenant(http);
    const raw = http.expectOne(r => r.url === '/api/v1/tenants/t1/rum/errors').request.params;
    expect([raw.get('from'), raw.get('to')]).toEqual(['2026-12-04T00:00:00.000Z', '2026-12-05T00:00:00.000Z']);

    fixture.componentRef.setInput('tab', 'pages');
    fixture.detectChanges();
    await settle(2);
    const rollup = http.expectOne(r => r.url === '/api/v1/tenants/t1/rum/pages').request.params;
    expect([rollup.get('from'), rollup.get('to')]).toEqual(['2026-12-01T00:00:00.000Z', '2026-12-05T00:00:00.000Z']);
  });

  it('the_other_routes_row_has_no_drill', async () => {
    const http = setup();
    const fixture = TestBed.createComponent(BrowserAppPage);
    fixture.componentRef.setInput('app', 'web');
    fixture.detectChanges();
    await tenant(http);
    http.expectOne(r => r.url === '/api/v1/tenants/t1/rum/pages').flush({ items: [
      { route: '/cart/:id', overflow: false, views: 3, load: 900, lcp: 1000, inp: 90, cls: 0.01, errors: 0 },
      { route: '(other)', overflow: true, views: 9, load: 900, lcp: 1000, inp: 90, cls: 0.01, errors: 0 },
    ] });
    await settle(2);
    fixture.detectChanges();
    const [page, other] = [...(fixture.nativeElement as HTMLElement).querySelectorAll('[data-testid="browser-page"]')];
    expect(page.querySelector('a')).not.toBeNull();
    expect(other.querySelector('a')).toBeNull();
    expect(other.textContent).toContain('other routes');
  });
});
