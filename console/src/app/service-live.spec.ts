import { DOCUMENT } from '@angular/common';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of, throwError } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { ServicePage } from '../../projects/juice-js/observability/src/lib/pages/service.page';
import { LIVE_REFRESH_MS } from '../../projects/juice-js/observability/src/lib/shared/live';

// Live service page (owner, 10 Dec): with a relative range the page reads again every 15 s while the tab is visible: header health
// (announced politely only when it changes), the charts and the open tab, in place. A fixed range doesn't refresh and says so.
// New traces and logs are offered, not slid in under the reader. A failed refresh keeps what is shown and says so.

type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;
const fake = (handlers: Handlers) => new Proxy({}, { get: (_, name: string) => (name === 'tenant$' ? EMPTY : handlers[name] ?? (() => EMPTY)) });
const health = (state: string) => ({ subjectType: 'service', subjectId: 's1', environment: 'production', state, stale: false, reasons: [], since: '2026-12-10T00:00:00Z', evaluatedAt: '2026-12-10T00:00:00Z' });
const detail = (state: string) => ({ id: 's1', key: 'shop/promo', type: 'service', retiredAt: null, lastSeen: new Date().toISOString(), signalPacks: [], links: [], health: [health(state)], instances: [] });
const trace = (id: string, at: string) => ({ traceId: id, startedAt: at, rootService: 'shop/promo', rootOperation: 'GET /', rootPath: null, durationMs: 5, spanCount: 1,
  errorCount: 0, rootStatusCode: null, services: ['shop/promo'], environment: 'production', rootInstance: null, rootHost: null });
const page = <T>(items: T[]) => ({ items, nextCursor: null });

let visibility: DocumentVisibilityState = 'visible';
type Fx = { nativeElement: HTMLElement; detectChanges(): void };

/** `answers[name]` answers each read of that API call in turn, the last one again after that. */
async function render(answers: Record<string, (() => Observable<unknown>)[]>, url = '/') {
  const reads: Record<string, number> = {};
  const args: Record<string, unknown[][]> = {};
  const handlers: Handlers = {};
  const quiet = { allAlerts: [() => of(page([]))], topology: [() => of({ environment: null, nodes: [], edges: [], truncated: false })] };
  for (const [name, list] of Object.entries({ ...quiet, ...answers })) {
    handlers[name] = (...a: unknown[]) => { (args[name] ??= []).push(a); const n = reads[name] = (reads[name] ?? 0) + 1; return list[Math.min(n - 1, list.length - 1)](); };
  }
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([{ path: '**', children: [] }]), provideNoopAnimations(), { provide: ApiService, useValue: fake(handlers) },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => true }, { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => false },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  const document = TestBed.inject(DOCUMENT);
  visibility = 'visible';
  Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => visibility });
  await TestBed.inject(Router).navigateByUrl(url);
  const f = TestBed.createComponent(ServicePage);
  f.componentRef.setInput('id', 's1');
  const params = new URL(url, 'http://x').searchParams;
  if (params.get('tab')) f.componentRef.setInput('tab', params.get('tab'));
  if (params.get('op')) f.componentRef.setInput('op', params.get('op'));
  f.detectChanges();
  await vi.advanceTimersByTimeAsync(0);
  f.detectChanges();
  return { f, document, reads: (name: string) => reads[name] ?? 0, args: (name: string) => args[name] ?? [] };
}
const tick = async (f: Fx, ms: number) => { await vi.advanceTimersByTimeAsync(ms); f.detectChanges(); };
const q = (f: Fx, id: string) => f.nativeElement.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const text = (f: Fx, id: string) => q(f, id)?.textContent?.trim();
const headerHealth = (f: Fx) => f.nativeElement.querySelector('.jc-health-card jc-health')?.textContent?.trim();

describe('Service page: live', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it('reads the service again every 15 s, changes its health in place and says so politely, only on a change', async () => {
    const { f, reads } = await render({ resource: [() => of(detail('Healthy')), () => of(detail('Healthy')), () => of(detail('Unhealthy'))] });
    expect(q(f, 'service-live')!.dataset['state']).toBe('live');
    expect(q(f, 'service-live')!.querySelector('[aria-hidden]')!.textContent).toBe('Live');
    expect(q(f, 'service-live')!.getAttribute('role')).toBe('status');
    expect(headerHealth(f)).toContain('Healthy');
    const card = f.nativeElement.querySelector('.jc-health-card');
    await tick(f, LIVE_REFRESH_MS - 1);
    expect(reads('resource')).toBe(1);
    await tick(f, 1);
    expect(reads('resource')).toBe(2);
    expect(text(f, 'service-live-change')).toBe('');
    await tick(f, LIVE_REFRESH_MS);
    expect(headerHealth(f)).toContain('Unhealthy');
    expect(f.nativeElement.querySelector('.jc-health-card')).toBe(card);
    expect(q(f, 'service-live-change')!.getAttribute('aria-live')).toBe('polite');
    expect(text(f, 'service-live-change')).toBe('shop/promo in production is now Unhealthy.');
  });

  it('a failed refresh keeps the last health and says so; the next good one clears it', async () => {
    const { f } = await render({ resource: [() => of(detail('Degraded')), () => throwError(() => ({ status: 503, error: { title: 'Store unavailable.' } })), () => of(detail('Degraded'))] });
    await tick(f, LIVE_REFRESH_MS);
    expect(headerHealth(f)).toContain('Degraded');
    expect(f.nativeElement.querySelector('jc-load-error')).toBeNull();
    expect(q(f, 'service-live')!.dataset['state']).toBe('failed');
    expect(q(f, 'service-live')!.querySelector('[aria-hidden]')!.textContent).toBe('Retrying');
    // The reason is read out, not only in the tooltip.
    expect(q(f, 'service-live')!.querySelector('.jc-sr-only')!.textContent).toContain('the last refresh failed');
    expect(q(f, 'service-live')!.title).toContain('Trying again in 15 seconds');
    await tick(f, LIVE_REFRESH_MS);
    expect(q(f, 'service-live')!.dataset['state']).toBe('live');
  });

  it('not live, the line under the firing alerts links to all of them on the Alerts page, this service only (#464)', async () => {
    const alert = { id: 'a1', rule: 'a1', severity: 'Warning', subjectType: 'service', subjectId: 's1', environment: 'production', firedAt: '2026-12-09T00:30:00Z', state: 'Firing' };
    const { f } = await render({ resource: [() => of(detail('Healthy'))], allAlerts: [() => of(page([alert]))] }, '/?from=2026-12-09T00:00:00.000Z&to=2026-12-09T01:00:00.000Z');
    const link = q(f, 'service-alerts-all') as HTMLAnchorElement;
    expect(link.textContent!.trim()).toBe('All 1 in Alerts');
    expect(link.getAttribute('href')).toMatch(/alerts\?.*state=firing/);
    expect(link.getAttribute('href')).toContain('service=s1');
    expect(q(f, 'alerts-new')).toBeNull();
  });

  it('a fixed time range is not refreshed and says so', async () => {
    const { f, reads } = await render({ resource: [() => of(detail('Healthy'))] }, '/?from=2026-12-09T00:00:00.000Z&to=2026-12-09T01:00:00.000Z');
    expect(q(f, 'service-live')!.dataset['state']).toBe('paused');
    expect(q(f, 'service-live')!.title).toBe("Paused: a fixed time range doesn't refresh.");
    // No reserved "new" line under a fixed range.
    expect(f.nativeElement.querySelector('jc-new-rows')).toBeNull();
    await tick(f, LIVE_REFRESH_MS * 3);
    expect(reads('resource')).toBe(1);
  });

  it('"Resume live" leaves a fixed range for the relative one, and the page refreshes again', async () => {
    const { f, reads } = await render({ resource: [() => of(detail('Healthy'))] }, '/?range=6h&from=2026-12-09T00:00:00.000Z&to=2026-12-09T01:00:00.000Z');
    const resume = q(f, 'service-live')!;
    expect([resume.tagName, resume.textContent!.trim()]).toEqual(['BUTTON', 'Resume live']);
    resume.click();
    await tick(f, 0);
    const url = new URL(TestBed.inject(Router).url, 'http://x');
    expect([url.searchParams.get('from'), url.searchParams.get('to'), url.searchParams.get('range')]).toEqual([null, null, '6h']);
    expect(q(f, 'service-live')!.dataset['state']).toBe('live');
    // The button is gone: focus stays on the page, and the change is said.
    expect([document.activeElement?.tagName, text(f, 'service-live-change')]).toEqual(['H1', 'Live again: refreshes every 15 seconds.']);
    await tick(f, LIVE_REFRESH_MS);
    expect(reads('resource')).toBe(2);
  });

  it('reads nothing while the browser tab is hidden, and at once when it is shown again', async () => {
    const { f, document, reads } = await render({ resource: [() => of(detail('Healthy'))] });
    visibility = 'hidden'; document.dispatchEvent(new Event('visibilitychange'));
    await tick(f, LIVE_REFRESH_MS * 3);
    expect(reads('resource')).toBe(1);
    visibility = 'visible'; document.dispatchEvent(new Event('visibilitychange'));
    await tick(f, 0);
    expect(reads('resource')).toBe(2);
  });

  it('the open tab refreshes in place: the selected operation row stays the same row', async () => {
    const op = (count: number) => ({ name: 'GET /cart', kind: 'Server', count, requestsPerSecond: 1, errorRate: 0, p50Ms: 1, p95Ms: 2, p99Ms: 3, lastSeen: '2026-12-10T00:00:00Z', group: 'request' });
    const { f, reads } = await render({ resource: [() => of(detail('Healthy'))], operations: [() => of(page([op(10)])), () => of(page([op(12)]))] }, '/?tab=operations&op=GET%20%2Fcart');
    const row = q(f, 'operation-row')!;
    expect(row.getAttribute('aria-current')).toBe('true');
    await tick(f, LIVE_REFRESH_MS);
    expect(reads('operations')).toBe(2);
    expect(q(f, 'operation-row')).toBe(row);
    expect(row.getAttribute('aria-current')).toBe('true');
    expect(row.textContent).toContain('12');
  });

  it('the environment graph refreshes only while the Dependencies tab shows it', async () => {
    const elsewhere = await render({ resource: [() => of(detail('Healthy'))] });
    await tick(elsewhere.f, LIVE_REFRESH_MS * 2);
    expect(elsewhere.reads('topology')).toBe(1);
    const deps = await render({ resource: [() => of(detail('Healthy'))] }, '/?tab=dependencies');
    await tick(deps.f, LIVE_REFRESH_MS * 2);
    expect(deps.reads('topology')).toBe(3);
  });

  it('asks the API for this service\'s firing alerts alone, on the first read and on each live tick (#390)', async () => {
    const { f, args } = await render({ resource: [() => of(detail('Healthy'))] }, '/?env=production');
    await tick(f, LIVE_REFRESH_MS);
    const queries = args('allAlerts').map(([query]) => query);
    expect(queries.length).toBeGreaterThanOrEqual(2);
    for (const query of queries) expect(query).toEqual({ state: 'firing', environment: 'production', subjectType: 'service', subjectId: 's1' });
  });

  it('a newly fired alert is offered on the card\'s reserved line; the card doesn\'t grow until "show"', async () => {
    const alert = (id: string, firedAt: string) => ({ id, rule: id, severity: 'Warning', subjectType: 'service', subjectId: 's1', environment: 'production', firedAt, state: 'Firing' });
    const old = alert('a1', '2026-12-10T00:00:00Z'), fresh = alert('a2', '2026-12-10T00:01:00Z');
    const { f } = await render({ resource: [() => of(detail('Healthy'))], allAlerts: [() => of(page([old])), () => of(page([old, fresh]))] });
    const rows = () => f.nativeElement.querySelectorAll('[data-testid="service-alert"]').length;
    expect(rows()).toBe(1);
    await tick(f, LIVE_REFRESH_MS);
    expect(rows()).toBe(1);
    expect(text(f, 'alerts-new')).toBe('1 new firing alert · show');
    q(f, 'alerts-new')!.click();
    await tick(f, 0);
    expect(rows()).toBe(2);
  });

  it('an alert that resolves is marked Resolved in its row and announced; the row stays until "show"', async () => {
    const alert = (id: string, firedAt: string) => ({ id, rule: id, severity: 'Warning', subjectType: 'service', subjectId: 's1', environment: 'production', firedAt, state: 'Firing' });
    const a1 = alert('a1', '2026-12-10T00:00:00Z'), a2 = alert('a2', '2026-12-10T00:01:00Z');
    const { f } = await render({ resource: [() => of(detail('Healthy'))], allAlerts: [() => of(page([a1, a2])), () => of(page([a2])), () => of(page([a2]))] });
    const rows = () => f.nativeElement.querySelectorAll('[data-testid="service-alert"]').length;
    await tick(f, LIVE_REFRESH_MS);
    expect(rows()).toBe(2);
    expect(f.nativeElement.querySelectorAll('[data-testid="service-alert-resolved"]').length).toBe(1);
    // Every row lays its badge out, hidden until resolved, so the card keeps its height when one appears.
    expect([...f.nativeElement.querySelectorAll('[data-testid="service-alert"] juice-badge')].map((b: Element) => b.classList.contains('jc-reserved'))).toEqual([true, false]);
    expect(text(f, 'service-alerts-count')).toBe('(1)');
    expect(text(f, 'service-live-change')).toBe('Alert a1 in production resolved.');
    expect(q(f, 'alerts-new')).toBeNull();
  });

  it('the heading counts what fires now: the resolved row out, the new alert waiting behind "show" in', async () => {
    const alert = (id: string, firedAt: string) => ({ id, rule: id, severity: 'Warning', subjectType: 'service', subjectId: 's1', environment: 'production', firedAt, state: 'Firing' });
    const a1 = alert('a1', '2026-12-10T00:00:00Z'), a3 = alert('a3', '2026-12-10T00:02:00Z');
    const { f } = await render({ resource: [() => of(detail('Healthy'))], allAlerts: [() => of(page([a1])), () => of(page([a3]))] });
    await tick(f, LIVE_REFRESH_MS);
    expect(text(f, 'alerts-new')).toBe('1 new firing alert · show');
    expect(text(f, 'service-alerts-count')).toBe('(1)');
  });

  it('an empty card waiting on a new alert keeps "No firing alerts." laid out but hidden', async () => {
    const a3 = { id: 'a3', rule: 'a3', severity: 'Warning', subjectType: 'service', subjectId: 's1', environment: 'production', firedAt: '2026-12-10T00:02:00Z', state: 'Firing' };
    const { f } = await render({ resource: [() => of(detail('Healthy'))], allAlerts: [() => of(page([])), () => of(page([a3]))] });
    const empty = () => [...f.nativeElement.querySelectorAll('p.jc-muted')].find((p: Element) => p.textContent === 'No firing alerts.') as HTMLElement;
    expect(empty().classList.contains('jc-reserved')).toBe(false);
    await tick(f, LIVE_REFRESH_MS);
    expect([text(f, 'service-alerts-count'), text(f, 'alerts-new'), empty().classList.contains('jc-reserved')]).toEqual(['(1)', '1 new firing alert · show', true]);
  });

  it('the new line is announced when it first appears and when it reaches the cap, not on every refresh', async () => {
    const at = (s: number) => new Date(Date.UTC(2026, 11, 10, 0, 0, s)).toISOString();
    const many = (n: number) => Array.from({ length: n }, (_, i) => trace(`n${i}`, at(10 + i)));
    const shown = trace('t0', at(0));
    const { f } = await render({ resource: [() => of(detail('Healthy'))],
      traces: [() => of(page([shown])), () => of(page([...many(2), shown])), () => of(page([...many(3), shown])), () => of(page(many(50)))] }, '/?tab=traces');
    const said = () => f.nativeElement.querySelector('jc-trace-table jc-new-rows [role=status]')!.textContent!.trim();
    await tick(f, LIVE_REFRESH_MS);
    expect(said()).toBe('2 new traces.');
    await tick(f, LIVE_REFRESH_MS);
    expect(text(f, 'traces-new')).toBe('3 new traces · show');
    expect(said()).toBe('2 new traces.');
    await tick(f, LIVE_REFRESH_MS);
    expect(said()).toBe('50+ new traces.');
  });

  it('new traces are offered, not slid in; "show" brings them and keeps the focus on the line', async () => {
    const older = trace('t1', '2026-12-10T00:00:00Z');
    const newer = [trace('t3', '2026-12-10T00:00:30Z'), trace('t2', '2026-12-10T00:00:20Z')];
    const { f, reads } = await render({ resource: [() => of(detail('Healthy'))], traces: [() => of(page([older])), () => of(page([...newer, older]))] }, '/?tab=traces');
    document.body.appendChild(f.nativeElement);
    const rows = () => [...f.nativeElement.querySelectorAll('jc-trace-table tbody tr')];
    const first = rows()[0];
    await tick(f, LIVE_REFRESH_MS);
    expect(rows().length).toBe(1);
    expect(rows()[0]).toBe(first);
    expect(text(f, 'traces-new')).toBe('2 new traces · show');
    q(f, 'traces-new')!.click();
    await tick(f, 0);
    expect(reads('traces')).toBe(3);
    expect(rows().length).toBe(3);
    expect(q(f, 'traces-new')).toBeNull();
    expect(document.activeElement?.tagName).toBe('JC-NEW-ROWS');
    expect(document.activeElement?.textContent).toContain('Showing the latest.');
    f.nativeElement.remove();
  });
});
