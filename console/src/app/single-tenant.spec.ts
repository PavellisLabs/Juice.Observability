import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter, Router, withComponentInputBinding, withRouterConfig } from '@angular/router';
import { NOTIFICATIONS_ADMIN_ROUTES, provideNotificationsAdmin } from '@juice-js/notifications-admin';
import { NOTIFICATIONS_PAGES } from './app-routing.module';
import { RouterTestingHarness } from '@angular/router/testing';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { firstValueFrom, NEVER, of } from 'rxjs';
import { ApiService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { IntegrationsApi } from '../../projects/juice-js/observability/src/lib/core/integrations-api';
import { OBSERVABILITY_ROUTES } from '../../projects/juice-js/observability/src/lib/observability.routes';
import { SilencesPage } from '../../projects/juice-js/observability/src/lib/pages/silences.page';

// jsdom has no canvas, so the graph library is a stub that accepts any call.
vi.mock('cytoscape', () => {
  const stub: unknown = new Proxy(function () { /* callable */ }, { get: (_, k) => (k === 'then' ? undefined : stub), apply: () => stub });
  return { default: () => stub };
});

// W-60: a local deployment shows no tenant. Tenancy stays in the API and its checks; nothing of it reaches a page.
const TENANT = '0193f0aa-0000-7000-8000-0000000000a1';

/** No "tenant", and not the tenant's id, in the page's text, its titles, labels and placeholders, or the URL. */
function expectNoTenant(root: HTMLElement, router: Router, where: string) {
  const said = [root.textContent ?? '', router.url,
    ...Array.from(root.querySelectorAll('[title],[aria-label],[placeholder]')).flatMap(e => ['title', 'aria-label', 'placeholder'].map(a => e.getAttribute(a) ?? ''))];
  for (const s of said) {
    expect(s, `${where}: "${s.slice(0, 120)}"`).not.toMatch(/tenant/i);
    expect(s.toLowerCase(), where).not.toContain(TENANT);
  }
}

describe('single-tenant: no tenant reaches the Console (W-60)', () => {
  const empty = () => of({ items: [], nextCursor: null, truncated: false });
  // A list page reads empty lists; a detail page's reads stay loading, so its frame (heading, tabs, labels) is what is checked here. The
  // journey (e2e/single-tenant.mjs) reads every page with real data.
  const fake = (read: () => unknown) => new Proxy({}, {
    get: (_, name: string) => name === 'tenant$' ? of({ id: TENANT, key: TENANT, displayName: TENANT, canOperate: true, canAdmin: true })
      : name === 'tenantKnown' ? () => true : read,
  });

  it.each(OBSERVABILITY_ROUTES.map(r => r.path ?? ''))('/%s', async route => {
    const path = route.replace(/:[A-Za-z]+/g, 'x1');
    const read = route.includes(':') || route === 'topology' ? () => NEVER : empty;   // the topology reads a graph, not a list
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [provideRouter(OBSERVABILITY_ROUTES, withComponentInputBinding()), provideNoopAnimations(),
        { provide: ApiService, useValue: fake(read) }, { provide: IntegrationsApi, useValue: new Proxy({}, { get: () => read }) },
        { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: '/alerts/notifications' } }],
    });
    const harness = await RouterTestingHarness.create();
    await harness.navigateByUrl(`/${path}`);
    // A settle, not whenStable: the Overview keeps polling.
    for (let i = 0; i < 3; i++) { harness.detectChanges(); await new Promise(r => setTimeout(r, 20)); }
    expectNoTenant(harness.routeNativeElement!, TestBed.inject(Router), `/${path}`);
  });

  // The notification pages the Console mounts (app-routing), embedded: /access names this deployment's tenant; every other read stays
  // loading, so the frame is checked here and the journey reads them with data.
  const NOTIFICATION_PATHS = [...NOTIFICATIONS_PAGES, 'deliveries/x1', 'notifications/x1', 'integrations/x1', 'types/x1', 'correlations/x1/x2'];
  it.each(NOTIFICATION_PATHS)('/alerts/notifications/%s', async page => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [provideRouter([{ path: 'alerts/notifications', children: NOTIFICATIONS_ADMIN_ROUTES }], withComponentInputBinding(), withRouterConfig({ paramsInheritanceStrategy: 'always' })),
        provideNoopAnimations(), provideHttpClient(), provideHttpClientTesting(),
        provideNotificationsAdmin({ apiBase: '', basePath: '/alerts/notifications', embedded: true, silencesUrl: '/silences', signedIn: () => of('alice') })],
    });
    const harness = await RouterTestingHarness.create();
    const done = harness.navigateByUrl(`/alerts/notifications/${page}`);
    const http = TestBed.inject(HttpTestingController);
    let access = http.match(r => r.url.endsWith('/api/v1/access'));
    for (let i = 0; i < 500 && !access.length; i++) {   // the guard asks once it runs
      await new Promise(r => setTimeout(r, 10));
      access = http.match(r => r.url.endsWith('/api/v1/access'));
    }
    expect(access).toHaveLength(1);
    access[0].flush({ mode: 'embedded', tenants: [{ id: TENANT, name: TENANT }], pages: NOTIFICATIONS_PAGES });
    await done;
    for (let i = 0; i < 3; i++) { harness.detectChanges(); await new Promise(r => setTimeout(r, 20)); }
    const router = TestBed.inject(Router);
    expect(router.url, 'the page opened rather than a no-access page').toBe(`/alerts/notifications/${page}`);
    expectNoTenant(harness.routeNativeElement!, router, `/alerts/notifications/${page}`);
  });

  it('a user the API gives no tenant is told plainly, without the word', async () => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(),
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }] });
    const read = firstValueFrom(TestBed.inject(ApiService).tenant$).catch((e: Error) => e.message);
    TestBed.inject(HttpTestingController).expectOne(r => r.url.endsWith('/tenants')).flush({ items: [], nextCursor: null });
    expect(await read).toBe('Your account has no access to this deployment.');
  });
});


// Decision 54 (a): Silences says what it stops, and sends someone who means one person or route to Mutes.
describe('Silences names Mutes for one person or route', () => {
  const render = async (notificationsLink: string | null) => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideNoopAnimations(),
      { provide: ApiService, useValue: new Proxy({}, { get: (_, name: string) => name === 'tenant$' ? NEVER : () => of({ items: [], nextCursor: null }) }) },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink } }] });
    const f = TestBed.createComponent(SilencesPage);
    f.detectChanges();
    await f.whenStable();
    return f.nativeElement.querySelector('[data-testid="silences-scope"]') as HTMLElement;
  };

  it('links Mutes under the mounted notification pages, and names it without a link when none are mounted', async () => {
    const linked = await render('/alerts/notifications');
    expect(linked.textContent!.replace(/\s+/g, ' ').trim())
      .toBe('Stops an alert’s notifications for a time window. To stop one person or route from receiving, use Mutes under Alert notifications.');
    expect(linked.querySelector('a')!.getAttribute('href')).toBe('/alerts/notifications/go/mutes');
    const plain = await render(null);
    expect(plain.textContent!.replace(/\s+/g, ' ')).toContain('use Mutes under Alert notifications');
    expect(plain.querySelector('a')).toBeNull();
  });
});
