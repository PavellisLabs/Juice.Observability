import { ErrorHandler } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, of } from 'rxjs';
import { ApiService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { ContextService } from '../../projects/juice-js/observability/src/lib/core/context.service';
import { ContextBar } from '../../projects/juice-js/observability/src/lib/shared/ui';
import { TracesPage } from '../../projects/juice-js/observability/src/lib/pages/traces.page';
import { LogsPage } from '../../projects/juice-js/observability/src/lib/pages/logs.page';

// Page composition: the header's scope group (step 1) and the filter toolbar on Traces and Logs (step 2).

type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const q = (f: Fx, testid: string) => f.nativeElement.querySelector(`[data-testid="${testid}"]`) as HTMLElement | null;
const chips = (f: Fx) => Array.from(f.nativeElement.querySelectorAll('[data-testid="filter-chip"]')).map(c => c.firstChild?.textContent?.trim());

function setup(ctx?: Record<string, unknown>) {
  const api = new Proxy({ tenant$: EMPTY } as Record<string, unknown>, {
    get: (t, name: string) => name in t ? t[name]
      : name === 'resources' ? () => of({ items: [{ id: 's1', key: 'shop/payments' }], nextCursor: null })
      : () => of({ items: [], truncated: false, nextCursor: null }),
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([{ path: '**', children: [] }]), provideNoopAnimations(), { provide: ApiService, useValue: api },
      { provide: ErrorHandler, useValue: { handleError: () => undefined } },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } },
      ...(ctx ? [{ provide: ContextService, useValue: { environment: () => '', range: () => '1h', absolute: () => null, keep: () => ({ range: '6h' }), set: () => undefined, ...ctx } }] : [])],
  });
  return vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
}

describe('page header: the scope group', () => {
  it('Reset shows only away from the default scope, and resets both', async () => {
    setup();
    let f = TestBed.createComponent(ContextBar);
    await flush(f);
    expect(q(f, 'scope-reset')).toBeNull();

    const set = vi.fn();
    setup({ range: () => '6h', set });
    f = TestBed.createComponent(ContextBar);
    await flush(f);
    q(f, 'scope-reset')!.click();
    expect(set).toHaveBeenCalledWith({ env: null, range: null, from: null, to: null });
  });
});

describe('filter toolbar: Traces', () => {
  const open = async (inputs: Record<string, unknown>) => {
    const navigate = setup({});
    const f = TestBed.createComponent(TracesPage);
    for (const [k, v] of Object.entries(inputs)) f.componentRef.setInput(k, v);
    await flush(f);
    return { f, navigate };
  };

  it('every filter in the URL is a chip, under More filters too, with its count on the button', async () => {
    const { f } = await open({ op: 'GET /orders', service: 's1', http: '5xx', min: '200', attr: ['http.route=/orders', 'k=v'], instance: 'i1' });
    expect(chips(f)).toEqual(['Service: shop/payments', 'HTTP 5xx', '≥ 200 ms', 'http.route=/orders', 'k=v', 'One instance']);
    expect(q(f, 'filters-more')!.textContent).toContain('· 3');
  });

  it('removing one attribute keeps the others; Clear all keeps only the scope', async () => {
    const { f, navigate } = await open({ attr: ['a=1', 'b=2'] });
    (f.nativeElement.querySelector('[aria-label="Remove a=1"]') as HTMLButtonElement).click();
    expect(navigate).toHaveBeenLastCalledWith([], { queryParams: { attr: ['b=2'] }, queryParamsHandling: 'merge' });
    q(f, 'filters-clear')!.click();
    expect(navigate).toHaveBeenLastCalledWith([], { queryParams: { range: '6h' } });
  });

  it('the search applies on Enter, with no Search button; no filters, no chips row', async () => {
    const { f, navigate } = await open({});
    expect(q(f, 'filter-chips')).toBeNull();
    expect(Array.from(f.nativeElement.querySelectorAll('button')).some(b => (b as HTMLElement).textContent?.trim() === 'Search')).toBe(false);
    const input = q(f, 'traces-operation') as HTMLInputElement;
    input.value = ' POST /charge ';
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
    expect(navigate).toHaveBeenLastCalledWith([], { queryParams: { op: 'POST /charge' }, queryParamsHandling: 'merge' });
  });
});

describe('filter toolbar: Logs', () => {
  it('chips name the severity; removing one clears just it', async () => {
    const navigate = setup({});
    const f = TestBed.createComponent(LogsPage);
    f.componentRef.setInput('severity', '17');
    f.componentRef.setInput('q', 'timeout');
    await flush(f);
    expect(chips(f)).toEqual(['Error and above']);   // the text is in the search field, not a chip as well
    (f.nativeElement.querySelector('[aria-label="Remove Error and above"]') as HTMLButtonElement).click();
    expect(navigate).toHaveBeenLastCalledWith([], { queryParams: { severity: null }, queryParamsHandling: 'merge' });
  });
});

import { JUICE_GO_TO, JuiceGoTo } from '@juice-js/layout';
import { provideJuiceObservability } from '@juice-js/observability';
import { goToId } from '../../projects/juice-js/observability/src/lib/shared/go-to-id';

describe('Go to ID: the shell go-to lookup', () => {
  it('provideJuiceObservability registers it; the page header has no lookup of its own', async () => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideJuiceObservability()] });
    expect(TestBed.inject(JUICE_GO_TO).placeholder).toBe('Go to ID…');
    setup();
    const f = TestBed.createComponent(ContextBar);
    await flush(f);
    expect(f.nativeElement.querySelector('input[placeholder="Go to ID…"]')).toBeNull();
  });

  it('opens the first hit: a service, or a trace (with the span), keeping the scope; nothing when there is no hit', async () => {
    setup({ keep: (extra: Record<string, string> = {}) => ({ range: '6h', ...extra }) });
    const api = TestBed.inject(ApiService) as unknown as Record<string, unknown>;
    const lookup = TestBed.runInInjectionContext(goToId) as JuiceGoTo;
    const resolve = async (items: unknown[]) => { api['search'] = () => of({ items }); const t = await lookup.resolve('q'); return t?.toString() ?? null; };
    expect(await resolve([])).toBeNull();
    expect(await resolve([{ kind: 'service', id: 's1' }])).toBe('/services/s1?range=6h');
    expect(await resolve([{ kind: 'span', id: 'sp1', traceId: 't1' }, { kind: 'service', id: 's1' }])).toBe('/traces/t1?range=6h&span=sp1');
  });
});
