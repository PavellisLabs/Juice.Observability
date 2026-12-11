import { By } from '@angular/platform-browser';
import { JuiceTooltip } from '@juice-js/ui';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of } from 'rxjs';
import { ApiService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { TraceTable } from '../../projects/juice-js/observability/src/lib/shared/telemetry';

// Copy trace ID (owner, 10 Dec): a button on each trace row copies the full ID and opens nothing; without a clipboard API (plain HTTP on a LAN) the ID
// is shown selected, and the button says so.

type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;
const fake = (handlers: Handlers) => new Proxy({}, { get: (_, name: string) => (name === 'tenant$' ? EMPTY : handlers[name] ?? (() => EMPTY)) });
const ID = '4bf92f3577b34da6a3ce929d0e0e4736';
const trace = { traceId: ID, startedAt: '2026-12-10T00:00:00Z', rootService: 'shop/orders', rootOperation: 'GET /orders', rootPath: '/orders', durationMs: 12,
  spanCount: 3, rootStatusCode: 200, errorCount: 0, services: ['shop/orders'], rootInstance: null, rootHost: null };
const clipboard = (value: unknown) => Object.defineProperty(navigator, 'clipboard', { configurable: true, value });

async function table() {
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } },
      { provide: ApiService, useValue: fake({ traces: () => of({ items: [trace], nextCursor: null }) }) }],
  });
  const f = TestBed.createComponent(TraceTable);
  f.detectChanges(); await f.whenStable(); f.detectChanges();
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigateByUrl');
  const root = f.nativeElement as HTMLElement;
  const status = () => root.querySelector('[data-testid="copy-id-status"]')!.textContent!.trim();
  return { f, root, navigate, status, button: root.querySelector<HTMLButtonElement>('tbody [data-testid="copy-id"]')! };
}

describe('copy trace ID', () => {
  afterEach(() => { clipboard(undefined); vi.useRealTimers(); });

  it('copies the full ID, says "Copied" politely, and opens nothing', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    clipboard({ writeText });
    const { f, button, navigate, status, root } = await table();
    expect(button.getAttribute('aria-label')).toBe('Copy trace ID');
    // Its icons are registered where it renders: no dashed fallback circle.
    expect(button.querySelector('[data-icon-fallback]')).toBeNull();
    const row = vi.fn();
    button.closest('tr')!.addEventListener('click', row);
    button.click();
    await f.whenStable(); f.detectChanges();
    expect(writeText).toHaveBeenCalledWith(ID);
    expect(row).not.toHaveBeenCalled();
    expect(navigate).not.toHaveBeenCalled();
    expect(root.querySelector('[data-testid="copy-id-status"]')!.getAttribute('role')).toBe('status');
    expect(status()).toBe('Copied');
    // Seen as well as heard.
    expect(root.querySelector('.jc-copy-done')!.textContent).toBe('Copied');
    // No tooltip over the row meanwhile (#429).
    expect(f.debugElement.query(By.directive(JuiceTooltip)).injector.get(JuiceTooltip).juiceTooltipDisabled()).toBe(true);
    expect(button.querySelector('[data-icon-fallback]')).toBeNull(); // the check mark too
  });

  it('without a clipboard API, shows the ID selected and says to press Ctrl+C / ⌘C', async () => {
    clipboard(undefined);
    const { f, button, status } = await table();
    button.click();
    await f.whenStable(); f.detectChanges();
    expect(window.getSelection()!.toString()).toBe(ID);
    const shown = button.nextElementSibling!;
    expect(shown.textContent).toBe(ID);
    expect(shown.classList).not.toContain('jc-sr-only');
    expect(status()).toBe('Selected: press Ctrl+C / ⌘C to copy');
  });
});
