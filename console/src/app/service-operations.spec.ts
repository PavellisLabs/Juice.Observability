import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { ServicePage } from '../../projects/juice-js/observability/src/lib/pages/service.page';

// Operations tab (owner, 10 Dec): a click or Enter/Space anywhere on a row selects that operation; its name is a real link to the Traces tab for it,
// with the same params as the "error traces" and "slow traces" links.

type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;
const fake = (handlers: Handlers) => new Proxy({}, { get: (_, name: string) => (name === 'tenant$' ? EMPTY : handlers[name] ?? (() => EMPTY)) });
const op = (name: string, group = 'request', kind = 'Server') => ({ name, kind, count: 10, requestsPerSecond: 0.1, errorRate: 0, p50Ms: 5, p95Ms: 40, p99Ms: 80, lastSeen: '2026-12-10T00:00:00Z', group });

async function page(items = [op('GET /orders'), op('POST /orders')], extra: Handlers = {}, inputs: Record<string, string> = { tab: 'operations' }) {
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => true },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } },
      { provide: ApiService, useValue: fake({
        resource: () => of({ id: 's1', key: 'shop/orders', type: 'service', retiredAt: null, lastSeen: '2026-12-10T00:00:00Z', signalPacks: [], links: [], health: [], instances: [] }),
        operations: () => of({ items }), ...extra,
      }) }],
  });
  const f = TestBed.createComponent(ServicePage);
  f.componentRef.setInput('id', 's1');
  for (const [k, v] of Object.entries(inputs)) f.componentRef.setInput(k, v);
  f.detectChanges(); await f.whenStable(); f.detectChanges();
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const rows = [...(f.nativeElement as HTMLElement).querySelectorAll<HTMLTableRowElement>('[data-testid="operation-row"]')];
  return { f, navigate, rows };
}
const selects = (op: string) => [[], { queryParams: { tab: 'operations', op } }];

describe('service Operations tab', () => {
  it('a click anywhere on a row selects that operation, and the selected row shows it', async () => {
    const { f, navigate, rows } = await page();
    rows[1].querySelectorAll('td')[2].click();
    expect(navigate).toHaveBeenCalledWith(...selects('POST /orders'));

    f.componentRef.setInput('op', 'POST /orders');
    f.detectChanges();
    expect(rows[1].classList).toContain('jc-selected');
    expect(rows[1].getAttribute('aria-current')).toBe('true');
    expect(rows[0].getAttribute('aria-current')).toBeNull();
  });

  it('rows are focusable and Enter or Space selects', async () => {
    const { navigate, rows } = await page();
    expect(rows[0].tabIndex).toBe(0);
    rows[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    expect(navigate).toHaveBeenLastCalledWith(...selects('GET /orders'));
    const space = new KeyboardEvent('keydown', { key: ' ', bubbles: true, cancelable: true });
    rows[1].dispatchEvent(space);
    expect(navigate).toHaveBeenLastCalledWith(...selects('POST /orders'));
    expect(space.defaultPrevented).toBe(true);
  });

  it('the name is a link to Traces for that operation, like the error and slow traces links, and doesn\'t select the row', async () => {
    const { navigate, rows } = await page();
    const [name, errors, slow] = [...rows[0].querySelectorAll('a')];
    expect(decodeURIComponent(name.getAttribute('href')!)).toBe('/?tab=traces&op=GET /orders&entry=1');
    expect(decodeURIComponent(errors.getAttribute('href')!)).toBe('/?tab=traces&op=GET /orders&entry=1&status=error');
    expect(decodeURIComponent(slow.getAttribute('href')!)).toBe('/?tab=traces&op=GET /orders&entry=1&slow=40');
    name.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    name.click();
    expect(navigate).not.toHaveBeenCalledWith(...selects('GET /orders'));
  });

  it('groups the operations as Requests, Messages and Background; Background starts collapsed, and an empty group says so', async () => {
    const { f } = await page([op('GET /orders'), op('process orders', 'message', 'Consumer'), op('SELECT 1', 'background', 'Client')]);
    const group = (key: string) => (f.nativeElement as HTMLElement).querySelector<HTMLDetailsElement>(`[data-testid="operations-${key}"]`)!;
    expect([...(f.nativeElement as HTMLElement).querySelectorAll('details.jc-op-group summary')].map(s => s.textContent!.trim())).toEqual(['Requests (1)', 'Messages (1)', 'Background (1)']);
    expect(group('request').open).toBe(true);
    expect(group('message').open).toBe(true);
    expect(group('background').open).toBe(false);
    expect(group('message').querySelector('th:nth-child(3)')!.textContent).toBe('Messages');

    const { f: empty } = await page([op('GET /orders')]);
    expect(empty.nativeElement.querySelector('[data-testid="operations-message"]').textContent).toContain('None in this window.');
  });

  it('the Background filter matches names case-insensitively and shows markup as text', async () => {
    const { f } = await page([op('SELECT * FROM Orders', 'background', 'Client'), op('<b>poll</b> {{x}}', 'background', 'Internal'), op('postgresql', 'background', 'Client')]);
    const host = f.nativeElement as HTMLElement;
    const names = () => [...host.querySelectorAll('[data-testid="operations-background"] [data-testid="operation-traces"]')].map(a => a.textContent!.trim());
    const filter = host.querySelector<HTMLInputElement>('[data-testid="background-filter"]')!;
    filter.value = 'select'; filter.dispatchEvent(new Event('input'));
    f.detectChanges();
    expect(names()).toEqual(['SELECT * FROM Orders']);
    filter.value = '<B>'; filter.dispatchEvent(new Event('input'));
    f.detectChanges();
    expect(names()).toEqual(['<b>poll</b> {{x}}']);
    expect(host.querySelector('[data-testid="operations-background"] b')).toBeNull();
    filter.value = 'nothing'; filter.dispatchEvent(new Event('input'));
    f.detectChanges();
    expect(host.querySelector('[data-testid="operations-background"]')!.textContent).toContain('No names match the filter.');
  });

  it('traces opened from an operation ask for entry spans only, and the chip says so', async () => {
    const traces = vi.fn((_q: Record<string, unknown>) => of({ items: [], hasMore: false }));
    const { f } = await page([], { traces } as never, { tab: 'traces', op: 'SELECT 1', entry: '1' });
    expect(traces).toHaveBeenCalledWith(expect.objectContaining({ operation: 'SELECT 1', entry: true }));
    expect((f.nativeElement as HTMLElement).textContent).toContain('operation: SELECT 1 (entry)');
  });

  it('an operation without a name is listed but neither linked nor selectable (an empty op is no filter)', async () => {
    const { navigate, f } = await page([op('', 'background', 'Client'), op('GET /orders')]);
    const host = f.nativeElement as HTMLElement;
    host.querySelector<HTMLElement>('[data-testid="operations-background"] summary')!.click();
    f.detectChanges();
    const row = host.querySelector<HTMLTableRowElement>('[data-testid="operations-background"] [data-testid="operation-row"]')!;
    expect(row.querySelector('[data-testid="operation-nameless"]')!.textContent).toBe('(no name)');
    expect(row.querySelectorAll('a').length).toBe(0);
    expect(row.getAttribute('tabindex')).toBeNull();
    row.querySelectorAll('td')[2].click();
    expect(navigate).not.toHaveBeenCalled();
  });

  it('a filtered Background says how many match, in its header and to screen readers', async () => {
    const { f } = await page([op('SELECT 1', 'background', 'Client'), op('Poll', 'background', 'Internal')]);
    const host = f.nativeElement as HTMLElement;
    const filter = host.querySelector<HTMLInputElement>('[data-testid="background-filter"]')!;
    filter.value = 'select'; filter.dispatchEvent(new Event('input'));
    f.detectChanges();
    expect(host.querySelector('[data-testid="operations-background"] summary')!.textContent!.trim()).toBe('Background (1 of 2)');
    expect(host.querySelector('[data-testid="operations-background"] [role=status]')!.textContent!.trim()).toBe('1 of 2 background operations match.');
  });

  it('a background operation\'s chart counts runs, not requests', async () => {
    const serviceStats = () => of({ stepSeconds: 60, points: [{ at: '2026-12-10T00:00:00Z', requestsPerSecond: 1, messagesPerSecond: 0, errorRate: 0, p95Ms: 4 }] });
    const { f } = await page([op('SELECT 1', 'background', 'Client')], { serviceStats } as never, { tab: 'operations', op: 'SELECT 1' });
    f.detectChanges(); await f.whenStable(); f.detectChanges();
    expect((f.nativeElement as HTMLElement).textContent).toContain('Runs per second');
    expect((f.nativeElement as HTMLElement).textContent).not.toContain('Requests per second');
  });
});
