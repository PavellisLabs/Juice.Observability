import { DOCUMENT } from '@angular/common';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of, throwError } from 'rxjs';
import { ApiService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { ServicesPage } from '../../projects/juice-js/observability/src/lib/pages/services.page';
import { LIVE_REFRESH_MS } from '../../projects/juice-js/observability/src/lib/shared/live';

// Live Services (owner, 10 Dec): health is read again every 15 s while the tab is visible, none while it's hidden and at once when it's shown again;
// rows change in place (the reader's page stays), screen readers hear what changed, and a failed refresh keeps the last health on screen.

type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;
const fake = (handlers: Handlers) => new Proxy({}, { get: (_, name: string) => (name === 'tenant$' ? EMPTY : handlers[name] ?? (() => EMPTY)) });
const service = (n: number) => ({ id: `s${n}`, key: `shop/svc-${String(n).padStart(3, '0')}`, type: 'service', retiredAt: null, lastSeen: '2026-12-10T00:00:00Z', signalPacks: [] });
const health = (id: string, state: string) => ({ subjectType: 'service', subjectId: id, subjectKey: `service:${id}`, environment: 'production', state, stale: false, reasons: [] });
const page = <T>(items: T[]) => ({ items, nextCursor: null });

let visibility: DocumentVisibilityState = 'visible';
function setVisible(document: Document, v: DocumentVisibilityState) { visibility = v; document.dispatchEvent(new Event('visibilitychange')); }

async function render(services: ReturnType<typeof service>[], answers: (() => Observable<unknown>)[]) {
  let reads = 0;
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } },
      { provide: ApiService, useValue: fake({ resources: () => of(page(services)), health: () => answers[Math.min(reads++, answers.length - 1)]() }) }],
  });
  const document = TestBed.inject(DOCUMENT);
  visibility = 'visible';
  Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => visibility });
  const f = TestBed.createComponent(ServicesPage);
  f.detectChanges();
  await vi.advanceTimersByTimeAsync(0);
  f.detectChanges();
  return { f, document, reads: () => reads };
}
const tick = async (f: { detectChanges(): void }, ms: number) => { await vi.advanceTimersByTimeAsync(ms); f.detectChanges(); };
const text = (f: { nativeElement: HTMLElement }, id: string) => f.nativeElement.querySelector(`[data-testid="${id}"]`)?.textContent?.trim();
const states = (f: { nativeElement: HTMLElement }) => [...f.nativeElement.querySelectorAll('tbody tr')].map(r => r.querySelector('jc-health')?.textContent?.trim());

describe('Services: live health', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it('reads health again every 15 s and changes the row in place, saying so politely', async () => {
    const { f, reads } = await render([service(1)], [() => of(page([health('s1', 'Healthy')])), () => of(page([health('s1', 'Unhealthy')]))]);
    expect(states(f)[0]).toContain('Healthy');
    const row = f.nativeElement.querySelector('tbody tr');
    await tick(f, LIVE_REFRESH_MS - 1);
    expect(reads()).toBe(1);
    await tick(f, 1);
    expect(reads()).toBe(2);
    expect(states(f)[0]).toContain('Unhealthy');
    expect(f.nativeElement.querySelector('tbody tr')).toBe(row);
    expect(f.nativeElement.querySelector('[data-testid="services-live"]')!.getAttribute('aria-live')).toBe('polite');
    expect(text(f, 'services-live')).toBe('shop/svc-001 in production is now Unhealthy.');
  });

  it('says only how many changed when more than three did, and nothing when none did', async () => {
    const all = [1, 2, 3, 4].map(service);
    const { f } = await render(all, [() => of(page(all.map(s => health(s.id, 'Healthy')))), () => of(page(all.map(s => health(s.id, 'Degraded')))),
      () => of(page(all.map(s => health(s.id, 'Degraded'))))]);
    await tick(f, LIVE_REFRESH_MS);
    expect(text(f, 'services-live')).toBe('4 services changed health.');
    await tick(f, LIVE_REFRESH_MS);
    expect(text(f, 'services-live')).toBe('4 services changed health.');
  });

  it('reads nothing while the tab is hidden and reads at once when it is shown again', async () => {
    const { f, document, reads } = await render([service(1)], [() => of(page([health('s1', 'Healthy')]))]);
    setVisible(document, 'hidden');
    await tick(f, LIVE_REFRESH_MS * 4);
    expect(reads()).toBe(1);
    setVisible(document, 'visible');
    await tick(f, 0);
    expect(reads()).toBe(2);
  });

  it('keeps the reader on their page across a refresh', async () => {
    const all = Array.from({ length: 60 }, (_, i) => service(i + 1));
    const { f } = await render(all, [() => of(page(all.map(s => health(s.id, 'Healthy'))))]);
    (f.componentInstance as unknown as { pages: { change(e: { pageIndex: number; pageSize: number }): void } }).pages.change({ pageIndex: 1, pageSize: 50 });
    f.detectChanges();
    expect(f.nativeElement.querySelectorAll('tbody tr').length).toBe(10);
    await tick(f, LIVE_REFRESH_MS);
    expect(f.nativeElement.querySelectorAll('tbody tr').length).toBe(10);
  });

  it('a failed refresh keeps the last health and says it will try again', async () => {
    const { f } = await render([service(1)], [() => of(page([health('s1', 'Healthy')])), () => throwError(() => ({ status: 503 })),
      () => of(page([health('s1', 'Degraded')]))]);
    await tick(f, LIVE_REFRESH_MS);
    expect(states(f)[0]).toContain('Healthy');
    expect(text(f, 'services-live-error')).toMatch(/^Couldn't refresh health \([^.]+\)\. Trying again in 15 seconds\.$/);
    expect(f.nativeElement.querySelector('[data-testid="services-live-error"]').getAttribute('role')).toBe('status');
    await tick(f, LIVE_REFRESH_MS);
    expect(states(f)[0]).toContain('Degraded');
    expect(text(f, 'services-live-error')).toBe('');
  });
});
