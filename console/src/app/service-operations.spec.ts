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
const op = (name: string) => ({ name, kind: 'Server', count: 10, requestsPerSecond: 0.1, errorRate: 0, p50Ms: 5, p95Ms: 40, p99Ms: 80, lastSeen: '2026-12-10T00:00:00Z' });

async function page() {
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => true },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } },
      { provide: ApiService, useValue: fake({
        resource: () => of({ id: 's1', key: 'shop/orders', type: 'service', retiredAt: null, lastSeen: '2026-12-10T00:00:00Z', signalPacks: [], links: [], health: [], instances: [] }),
        operations: () => of({ items: [op('GET /orders'), op('POST /orders')] }),
      }) }],
  });
  const f = TestBed.createComponent(ServicePage);
  f.componentRef.setInput('id', 's1');
  f.componentRef.setInput('tab', 'operations');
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
    expect(decodeURIComponent(name.getAttribute('href')!)).toBe('/?tab=traces&op=GET /orders');
    expect(decodeURIComponent(errors.getAttribute('href')!)).toBe('/?tab=traces&op=GET /orders&status=error');
    expect(decodeURIComponent(slow.getAttribute('href')!)).toBe('/?tab=traces&op=GET /orders&slow=40');
    name.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    name.click();
    expect(navigate).not.toHaveBeenCalledWith(...selects('GET /orders'));
  });
});
