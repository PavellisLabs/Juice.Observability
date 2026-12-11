import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, of } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { ApiService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { Span } from '../../projects/juice-js/observability/src/lib/core/models';
import { httpStatusClass, readableName, redirectTarget, requestPath, spanStatusCode } from '../../projects/juice-js/observability/src/lib/shared/telemetry';
import { TracePage, deepestFailed, requestOrder, roundTicks, spanName, spanTarget } from '../../projects/juice-js/observability/src/lib/pages/trace.page';

const span = (spanId: string, parentSpanId: string | null, over: Partial<Span> = {}): Span => ({
  spanId, parentSpanId, serviceId: null, service: 'shop', environment: null, instance: null, host: null, name: spanId, kind: 'Server', startedAt: '2026-11-30T10:00:00.000Z',
  durationMs: 5, status: 'Ok', statusMessage: null, scope: null, scopeVersion: null, attributes: {}, events: [], links: [], target: null, instanceId: null, ...over,
});
const at = (ms: number) => new Date(Date.parse('2026-11-30T10:00:00.000Z') + ms).toISOString();
const bad = (id: string, parent: string | null, ms = 0) => span(id, parent, { status: 'Error', startedAt: at(ms) });
const client = (attributes: Record<string, string>, over: Partial<Span> = {}) => span('c', 'r', { kind: 'Client', name: 'POST', attributes, ...over });

describe('#263: the HTTP status at a glance', () => {
  it('colours a code by its class', () => {
    expect(['200', 302, '404', 503, '101'].map(c => httpStatusClass(c))).toEqual(['jc-health-healthy', '', 'jc-health-degraded', 'jc-health-unhealthy', '']);
  });
  it("shows a server or client span's HTTP code, else its gRPC one, and nothing for other spans", () => {
    expect(spanStatusCode(span('s', null, { attributes: { 'http.response.status_code': '401' } }))).toEqual({ text: '401', cls: 'jc-health-degraded' });
    expect(spanStatusCode(client({ 'http.status_code': '503' }))).toEqual({ text: '503', cls: 'jc-health-unhealthy' }); // the key before semconv 1.23
    expect(spanStatusCode(client({ 'rpc.grpc.status_code': '0' }))).toEqual({ text: 'gRPC 0', cls: 'jc-health-healthy' });
    expect(spanStatusCode(span('i', null, { kind: 'Internal', attributes: { 'http.response.status_code': '200' } }))).toBeNull();
    expect(spanStatusCode(span('s', null))).toBeNull();
  });
  it("shows a redirect's Location, as the Collector stores it (a string array) or as a string, and nothing without one", () => {
    expect(redirectTarget(span('s', null, { attributes: { 'http.response.header.location': '["/Authorization/AccessDenied"]' } }))).toBe('/Authorization/AccessDenied');
    expect(redirectTarget(span('s', null, { attributes: { 'http.response.header.location': 'https://id.example/login' } }))).toBe('https://id.example/login');
    expect(redirectTarget(span('s', null))).toBeNull();
  });
});

describe('deepestFailed', () => {
  it('takes the deepest failed span of a chain, not the first or the last', () => {
    expect(deepestFailed([bad('r', null), bad('a', 'r'), bad('b', 'a'), span('ok', 'b', { startedAt: at(9) })])!.spanId).toBe('b');
  });
  it('breaks a tie by the earliest start', () => {
    expect(deepestFailed([span('r', null), bad('late', 'r', 20), bad('early', 'r', 10)])!.spanId).toBe('early');
  });
  it('treats a span whose parent is missing as a root', () => {
    expect(deepestFailed([bad('r', null), bad('x', 'gone'), bad('y', 'r')])!.spanId).toBe('y');
  });
  it('is null when nothing failed', () => { expect(deepestFailed([span('r', null), span('a', 'r')])).toBeNull(); });
});

describe('#455: the waterfall reads like the request', () => {
  it('puts time ticks at round steps that fit the trace', () => {
    expect(roundTicks(253).map(t => t.label)).toEqual(['0 ms', '50 ms', '100 ms', '150 ms', '200 ms']);
    expect(roundTicks(253)[1].at).toBeCloseTo(19.76, 2);
    expect(roundTicks(9).map(t => t.label)).toEqual(['0 ms', '2 ms', '4 ms', '6 ms']);
    expect(roundTicks(4800).map(t => t.label)).toEqual(['0 s', '1 s', '2 s', '3 s', '4 s']);
    // Only whole seconds drop their decimals.
    expect(roundTicks(2900).map(t => t.label)).toEqual(['0 ms', '500 ms', '1 s', '1.50 s', '2 s']);
  });
  it('keeps the last label clear of the end, and has one tick for an empty trace', () => {
    for (const total of [1, 7, 99, 100, 101, 253, 999, 12_345]) expect(roundTicks(total).at(-1)!.at).toBeLessThanOrEqual(85);
    expect(roundTicks(0)).toEqual([{ at: 0, label: '0 ms' }]);
  });
  it("orders services by their first span, the root's service first", () => {
    const spans = [span('i', 'c', { service: 'inventory', startedAt: at(40) }), span('p', 'c', { service: 'payments', startedAt: at(60) }),
      span('r', null, { service: 'storefront', startedAt: at(1) }), span('c', 'r', { service: 'checkout', startedAt: at(5) }), span('i2', 'c', { service: 'inventory', startedAt: at(30) })];
    expect(requestOrder(['inventory', 'payments', 'storefront', 'checkout'], spans, 'storefront')).toEqual(['storefront', 'checkout', 'inventory', 'payments']);
    expect(requestOrder(['payments', 'checkout'], [...spans, span('early', null, { service: 'payments', startedAt: at(0) })], 'checkout')).toEqual(['checkout', 'payments']);
  });
});

describe('#251: the request path of a route-template server span', () => {
  const server = (name: string, attributes: Record<string, string>) => span('s', null, { name, attributes });
  const template = 'GET {area:exists}/{controller}/{action}/{id?}';
  it('names a templated server span by its method and path, with the template beside it', () => {
    const s = server(template, { 'url.path': '/MAM/Content/GetChannels' });
    expect(spanName(s)).toBe('GET /MAM/Content/GetChannels');
    expect(spanTarget(s)).toBe(template);
  });
  it('keeps the name for a client span, a plain route, or no url.path', () => {
    expect(spanName(client({ 'url.path': '/x' }, { name: template }))).toBe(template);
    for (const s of [server('GET /orders', { 'url.path': '/orders' }), server(template, {})]) {
      expect(spanName(s)).toBe(s.name);
      expect(spanTarget(s)).toBeNull();
    }
  });
  it('cuts a long path', () => {
    const n = spanName(server(template, { 'url.path': '/' + 'p'.repeat(300) }));
    expect(n.length).toBe('GET '.length + 201);
    expect(n.endsWith('…')).toBe(true);
  });
  it('does the same for the trace list through readableName', () => {
    expect(readableName(template, '/Account/Users/Index')).toBe('GET /Account/Users/Index');
    expect(readableName('{controller}/{action}', '/a/b')).toBe('/a/b');
    expect(readableName('GET /orders', '/orders')).toBe('GET /orders');
    expect(readableName(template, null)).toBe(template);
    expect(requestPath(template, null)).toBeNull();
  });
});

describe('spanTarget', () => {
  it('names the rpc service and method', () => {
    expect(spanTarget(client({ 'rpc.service': 'grpc.Instances', 'rpc.method': 'FindInstance' }))).toBe('grpc.Instances/FindInstance');
  });
  it('shows the host and path of the url, lowercased and without the default port, query or user info', () => {
    expect(spanTarget(client({ 'url.full': 'HTTPS://Grpc-Api.Example:443/api.Instances/FindInstance?token=abc' }))).toBe('grpc-api.example/api.Instances/FindInstance');
    expect(spanTarget(client({ 'url.full': 'https://u:p@h:8443/x/#frag' }))).toBe('h:8443/x/');
    expect(spanTarget(client({ 'http.url': 'http://old.example/legacy' }))).toBe('old.example/legacy');
  });
  it('falls back to server.address when the url does not parse, and is null with nothing to show', () => {
    expect(spanTarget(client({ 'url.full': 'not a url', 'server.address': 'payments' }))).toBe('payments');
    expect(spanTarget(client({}))).toBeNull();
  });
  it('shows only http and https urls', () => {
    expect(spanTarget(client({ 'url.full': 'javascript:alert(1)' }))).toBeNull();
    expect(spanTarget(client({ 'url.full': 'data:text/html,x', 'server.address': 'a' }))).toBe('a');
  });
  it('names only a client or producer span called by a bare http method', () => {
    expect(spanTarget(client({ 'server.address': 'a' }, { name: 'GET /orders' }))).toBeNull();
    expect(spanTarget(client({ 'server.address': 'a' }, { kind: 'Server' }))).toBeNull();
    expect(spanTarget(client({ 'server.address': 'a' }, { kind: 'Producer' }))).toBe('a');
  });
  it('cuts a long path and leaves markup as text', () => {
    const t = spanTarget(client({ 'url.full': 'https://h/' + 'p'.repeat(300) }))!;
    expect(t.length).toBe(201);
    expect(t.endsWith('…')).toBe(true);
    expect(spanTarget(client({ 'rpc.service': '<script>x</script>' }))).toBe('<script>x</script>');
  });
});

describe('the trace page points at the cause', () => {
  // r (error) > a (ok) > f1 (error, deepest); r > b (error, shallow); r > p > q (ok): no failure below it.
  const spans = [
    span('r', null, { status: 'Error' }), span('a', 'r', { startedAt: at(1) }), bad('f1', 'a', 2), bad('b', 'r', 3),
    span('p', 'r', { startedAt: at(4) }), span('q', 'p', { startedAt: at(5) }),
    client({ 'url.full': 'https://card.demo:8443/svc/Do?token=secret' }, { parentSpanId: 'q', startedAt: at(6) }),
  ];

  function open(opts: { span?: string; traceId?: string } = {}) {
    const fake = new Proxy({ tenant$: EMPTY, tenantKnown: () => false } as Record<string, unknown>, {
      get: (t, name: string) => name in t ? t[name] : name === 'trace' ? (id: string) => of({ traceId: id, truncated: false, spans }) : () => EMPTY,
    });
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideRouter([{ path: '**', children: [] }]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }] });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const f = TestBed.createComponent(TracePage);
    f.componentRef.setInput('traceId', opts.traceId ?? 'aa'.repeat(16));
    if (opts.span) f.componentRef.setInput('span', opts.span);
    return { f, navigate, el: f.nativeElement as HTMLElement };
  }
  const flush = async (f: { detectChanges(): void; whenStable(): Promise<unknown> }) => { for (let i = 0; i < 3; i++) { f.detectChanges(); await f.whenStable(); } };
  const row = (el: HTMLElement, id: string) => el.querySelector<HTMLElement>(`.jc-wf-row[data-span-id="${id}"]`)!;
  const selected = (navigate: ReturnType<typeof open>['navigate']) => navigate.mock.calls.map(c => (c[1] as { queryParams: { span: string | null } }).queryParams.span);

  it('marks the ancestors of every failed span, and "error paths only" keeps exactly that set', async () => {
    const { f, el } = open();
    await flush(f);
    const marked = (e: HTMLElement) => Array.from(e.querySelectorAll('.jc-wf-path')).map(r => (r as HTMLElement).dataset['spanId']);
    expect(marked(el).sort()).toEqual(['a', 'r']);
    expect(row(el, 'a').textContent).toContain('(leads to a failure)');
    expect(row(el, 'q').textContent).not.toContain('leads to a failure');
    Array.from(el.querySelectorAll('button')).find(b => b.textContent!.includes('Error paths only'))!.click();
    await flush(f);
    expect(Array.from(el.querySelectorAll<HTMLElement>('.jc-wf-row')).map(r => r.dataset['spanId']).sort()).toEqual(['a', 'b', 'f1', 'r']);
  });

  it('puts the waterfall and the open span in a resizable split, side by side', async () => {
    const { f, el } = open({ span: 'p' });
    await flush(f);
    const split = el.querySelector<HTMLElement>('juice-split-panel.jc-trace')!;
    const separator = split.querySelector<HTMLElement>('[role=separator]')!;
    expect(split.classList).toContain('jc-with-detail');
    expect(split.classList).not.toContain('juice-split-panel--stacked');
    expect(separator.getAttribute('aria-label')).toBe('Resize the waterfall');
    expect(separator.getAttribute('aria-controls')).toBe('jc-trace-waterfall');
    expect(separator.getAttribute('aria-valuenow')).toBe('62');
    const [start, end] = Array.from(split.querySelectorAll(':scope > .juice-split-panel__pane'));
    expect(start.querySelector('#jc-trace-waterfall[role=tree]')).not.toBeNull();
    expect(end.querySelector('.jc-span-detail [data-testid=span-detail-title]')!.textContent).toContain('p');
    f.componentRef.setInput('span', null);
    await flush(f);
    expect(split.classList).not.toContain('jc-with-detail');
    expect(end.children.length).toBe(0);
  });

  it('gives the rows their tree attributes', async () => {
    const { f, el } = open({ span: 'p' });
    await flush(f);
    expect(row(el, 'r').getAttribute('aria-level')).toBe('1');
    expect(row(el, 'f1').getAttribute('aria-level')).toBe('3');
    expect(row(el, 'r').getAttribute('aria-expanded')).toBe('true');
    expect(row(el, 'f1').hasAttribute('aria-expanded')).toBe(false);
    expect(row(el, 'p').getAttribute('aria-selected')).toBe('true');
    expect(row(el, 'q').getAttribute('aria-selected')).toBe('false');
    row(el, 'r').querySelector<HTMLButtonElement>('.jc-wf-toggle')!.click();
    await flush(f);
    expect(row(el, 'r').getAttribute('aria-expanded')).toBe('false');
  });

  it('opens on the deepest failed span once: Close keeps it closed, a new trace selects again', async () => {
    const { f, navigate } = open();
    await flush(f);
    expect(selected(navigate)).toEqual(['f1']);
    f.componentRef.setInput('span', 'f1');
    await flush(f);
    (f.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('button[aria-label="Close"]')!.click();
    f.componentRef.setInput('span', undefined);
    await flush(f);
    expect(selected(navigate)).toEqual(['f1', null]);
    f.componentRef.setInput('traceId', 'bb'.repeat(16));
    await flush(f);
    expect(selected(navigate)).toEqual(['f1', null, 'f1']);
  });

  it('ignores spans whose parents loop: a real failure is selected, and the badge does not hang', async () => {
    spans.push(bad('self', 'self', 0), bad('x', 'y', 0), bad('y', 'x', 0));
    try {
      const { f, navigate, el } = open();
      await flush(f);
      expect(selected(navigate)).toEqual(['f1']);
      el.querySelector<HTMLButtonElement>('[data-testid="trace-failed"]')!.click();
      await flush(f);
      expect(selected(navigate)).toEqual(['f1', 'f1']);
    } finally { spans.length -= 3; }
  });

  it('keeps a span chosen by the link', async () => {
    const { f, navigate } = open({ span: 'q' });
    await flush(f);
    expect(navigate).not.toHaveBeenCalled();
  });

  it('the failed badge is a button that selects the deepest failure and focuses its row, opening collapsed branches', async () => {
    const { f, navigate, el } = open({ span: 'q' });
    await flush(f);
    row(el, 'r').querySelector<HTMLButtonElement>('.jc-wf-toggle')!.click();
    await flush(f);
    expect(row(el, 'f1')).toBeNull();
    const badge = el.querySelector<HTMLButtonElement>('[data-testid="trace-failed"]')!;
    expect(badge.tagName).toBe('BUTTON');
    expect(badge.textContent!.trim()).toBe('3 failed');
    badge.click();
    await flush(f);
    expect(selected(navigate)).toEqual(['f1']);
    expect(document.activeElement).toBe(row(el, 'f1'));
  });

  it('Close hands the focus back to the row, and the target shows as text without the query or user info', async () => {
    const { f, el } = open({ span: 'q' });
    await flush(f);
    expect(row(el, 'r').getAttribute('aria-selected')).toBe('false');
    const target = el.querySelector<HTMLElement>('.jc-wf-target')!;
    expect(target.textContent).toBe('card.demo:8443/svc/Do');
    expect(target.title).toBe('card.demo:8443/svc/Do');
    expect(el.textContent).not.toContain('secret');
    f.componentRef.setInput('span', 'f1');
    await flush(f);
    el.querySelector<HTMLButtonElement>('button[aria-label="Close"]')!.click();
    await flush(f);
    expect(document.activeElement).toBe(row(el, 'f1'));
  });
});
