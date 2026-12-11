import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of, throwError } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { ServicePage } from '../../projects/juice-js/observability/src/lib/pages/service.page';
import { ServicesPage } from '../../projects/juice-js/observability/src/lib/pages/services.page';
import { RulesPage } from '../../projects/juice-js/observability/src/lib/pages/rules.page';

// Forget service (owner, 10 Dec): admins only, on every service page; enabled once the service is unused (7 days without telemetry, retired or not);
// a two-step confirm; back on Services, a one-line note.

type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;
const fake = (handlers: Handlers) => new Proxy({}, { get: (_, name: string) => (name === 'tenant$' ? EMPTY : handlers[name] ?? (() => EMPTY)) });
const daysAgo = (d: number) => new Date(Date.now() - d * 86_400_000).toISOString();
const service = (lastSeen: string, retiredAt: string | null = null) =>
  ({ id: 's1', key: 'shop/promo', type: 'service', retiredAt, lastSeen, signalPacks: [], links: [], health: [], instances: [] });
const rule = (key: string, svc: string) => ({ key, name: key, template: 'ErrorRate', severity: 'Warning', enabled: true, definition: { service: svc } });

function setup(api: Handlers, admin = true) {
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake(api) },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => true }, { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => admin },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
}

type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const q = (f: Fx, id: string) => f.nativeElement.querySelector<HTMLElement>(`[data-testid="${id}"]`);

async function page(api: Handlers, admin = true) {
  setup({ rules: () => of({ items: [rule('promo-errors', 'shop/promo'), rule('all-errors', ''), rule('orders-errors', 'shop/orders')] }), ...api }, admin);
  const f = TestBed.createComponent(ServicePage);
  f.componentRef.setInput('id', 's1');
  await flush(f);
  return f;
}

describe('forget service', () => {
  it('a viewer or operator sees no forget action', async () => {
    const f = await page({ resource: () => of(service(daysAgo(30))) }, false);
    expect(q(f, 'service-forget-area')).toBeNull();
  });

  it('is disabled with the reason and last-seen time while the service sent telemetry in the last 7 days', async () => {
    const f = await page({ resource: () => of(service(daysAgo(3))) });
    expect((q(f, 'service-forget') as HTMLButtonElement).disabled).toBe(true);
    expect(q(f, 'service-forget')!.getAttribute('aria-describedby')).toBe('service-forget-why');
    expect(q(f, 'service-forget-why')!.textContent).toContain('A service can be forgotten after 7 days without telemetry.');
    expect(q(f, 'service-forget-why')!.querySelector('jc-time')).not.toBeNull();
  });

  it('a retired service seen lately is still in use; one silent for 7 days is enabled and counts the rules that name only it', async () => {
    expect(((await page({ resource: () => of(service(daysAgo(1), daysAgo(0))) })).nativeElement.querySelector('[data-testid="service-forget"]') as HTMLButtonElement).disabled).toBe(true);
    const f = await page({ resource: () => of(service(daysAgo(7.01))) });
    expect((q(f, 'service-forget') as HTMLButtonElement).disabled).toBe(false);
    expect(q(f, 'service-forget-rules')!.textContent!.trim()).toBe('1 rule is scoped only to this service');
    // It opens Rules narrowed to this service.
    expect(q(f, 'service-forget-rules')!.getAttribute('href')).toBe('/rules?service=shop%2Fpromo');
    // Last on the page.
    expect((f.nativeElement as HTMLElement).lastElementChild).toBe(q(f, 'service-forget-area'));
  });

  it('asks first, names what goes and that it can\'t be undone, then forgets and returns to Services with a note', async () => {
    let forgotten = 0;
    const f = await page({ resource: () => of(service(daysAgo(8))), forgetService: () => { forgotten++; return of(null); } });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    q(f, 'service-forget')!.click();
    await flush(f);
    expect(forgotten).toBe(0);
    const area = q(f, 'service-forget-area')!.textContent!;
    expect(area).toContain('Forget shop/promo with its instances, dependencies, health history and learned baselines?');
    expect(area).toContain('can\'t be undone');
    // Irreversible: the danger style.
    expect(q(f, 'service-forget-confirm')!.getAttribute('data-variant')).toBe('danger');
    q(f, 'service-forget-confirm')!.click();
    await flush(f);
    expect(forgotten).toBe(1);
    expect(navigate).toHaveBeenCalledWith(['/', 'services'], { queryParams: { forgot: 'shop/promo' } });
  });

  it('Escape cancels the open question, and focus returns to the button', async () => {
    const f = await page({ resource: () => of(service(daysAgo(8))) });
    document.body.appendChild(f.nativeElement); // focus needs a page
    q(f, 'service-forget')!.click();
    await flush(f);
    q(f, 'service-forget-keep')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await flush(f);
    expect(q(f, 'service-forget-confirm')).toBeNull();
    expect(document.activeElement).toBe(q(f, 'service-forget'));
    f.nativeElement.remove();
  });

  it('shows the API\'s refusal and stays on the page', async () => {
    const f = await page({ resource: () => of(service(daysAgo(8))),
      forgetService: () => throwError(() => ({ status: 409, error: { title: 'Open alerts', detail: 'shop/promo has 1 open alert(s).' } })) });
    document.body.appendChild(f.nativeElement); // focus needs a page
    q(f, 'service-forget')!.click();
    await flush(f);
    q(f, 'service-forget-confirm')!.click();
    await flush(f);
    expect(q(f, 'service-forget-error')!.textContent).toContain('open alert');
    // Read out, and the focus back on the button rather than lost with the closed question.
    expect(q(f, 'service-forget-error')!.getAttribute('role')).toBe('alert');
    expect(document.activeElement).toBe(q(f, 'service-forget'));
    f.nativeElement.remove();
  });

  it('the Services list says what was forgotten', async () => {
    setup({ resources: () => of({ items: [], nextCursor: null }), health: () => of({ items: [], nextCursor: null }) });
    const f = TestBed.createComponent(ServicesPage);
    f.componentRef.setInput('forgot', 'shop/promo');
    await flush(f);
    expect(q(f, 'services-forgot')!.textContent!.trim()).toBe('Forgot shop/promo.');
    expect(q(f, 'services-forgot')!.getAttribute('role')).toBe('status');
  });

  it('the note can be dismissed: it leaves the address, and focus goes to the heading', async () => {
    setup({ resources: () => of({ items: [], nextCursor: null }), health: () => of({ items: [], nextCursor: null }) });
    const f = TestBed.createComponent(ServicesPage);
    f.componentRef.setInput('forgot', 'shop/promo');
    await flush(f);
    document.body.appendChild(f.nativeElement);
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    q(f, 'services-forgot-dismiss')!.click();
    expect(navigate).toHaveBeenCalledWith([], { queryParams: { forgot: null }, queryParamsHandling: 'merge', replaceUrl: true });
    f.detectChanges();
    expect(q(f, 'services-forgot')).toBeNull();
    expect(document.activeElement).toBe(f.nativeElement.querySelector('h1'));
    f.nativeElement.remove();
  });

  it('Rules narrowed to one service (the forget link) shows only the rules scoped to it, and a way back to all', async () => {
    const rule = (key: string, service?: string) => ({ key, name: key, template: 'ErrorRate', severity: 'Warning', enabled: true, managedBy: 'api', etag: 'e',
      definition: service ? { service } : {} });
    setup({ rules: () => of({ items: [rule('promo-errors', 'shop/promo'), rule('orders-errors', 'shop/orders'), rule('all-errors')], nextCursor: null }),
      allAlerts: () => of({ items: [], nextCursor: null }), signalPacks: () => of([]) });
    const f = TestBed.createComponent(RulesPage);
    document.body.appendChild(f.nativeElement); // focus needs a page
    f.componentRef.setInput('service', 'shop/promo');
    await flush(f);
    // Arriving from the link, focus starts at the heading.
    expect(document.activeElement).toBe(f.nativeElement.querySelector('h1'));
    const keys = [...(f.nativeElement as HTMLElement).querySelectorAll('[data-testid="rules"] tbody tr strong')].map(e => e.textContent);
    expect(keys).toEqual(['promo-errors']);
    expect(q(f, 'rules-service')!.textContent).toContain('Rules scoped only to shop/promo.');
    expect(q(f, 'rules-service')!.querySelector('a')!.textContent).toBe('Show all rules');
    f.componentRef.setInput('service', 'shop/gone');
    await flush(f);
    expect(q(f, 'rules-empty')!.textContent!.trim()).toBe('No rules are scoped only to shop/gone.');
    // "Show all rules" goes with the filter: focus moves to the heading, not to the page.
    (document.activeElement as HTMLElement).blur();
    f.componentRef.setInput('service', undefined);
    await flush(f);
    expect(document.activeElement).toBe(f.nativeElement.querySelector('h1'));
    f.nativeElement.remove();
  });
});
