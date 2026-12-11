import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, of, throwError } from 'rxjs';
import { HttpErrorResponse } from '@angular/common/http';
import { describe, expect, it, vi } from 'vitest';
import { ApiService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { LogRecord, Span, TraceFindings } from '../../projects/juice-js/observability/src/lib/core/models';
import { TracePage } from '../../projects/juice-js/observability/src/lib/pages/trace.page';

// A span's logs (owner, 10 Dec): an app that doesn't export its gRPC client spans writes "Token refresh failed" under the parent's span id, or under a span
// the trace doesn't have. The span panel keeps its exact matches, then lists this trace's other logs while the span ran, each saying whose they are; and a
// warning whose span isn't in the trace selects the span running when it was written.

const id = 'cd'.repeat(16);
const span = (spanId: string, parentSpanId: string | null, over: Partial<Span>): Span => ({
  spanId, parentSpanId, serviceId: null, service: 'hd-contents-demo', environment: null, instance: null, host: null, name: spanId, kind: 'Internal',
  startedAt: '2026-12-10T02:36:23.000Z', durationMs: 5, status: 'Ok', statusMessage: null, scope: null, scopeVersion: null, attributes: {}, events: [],
  links: [], target: null, instanceId: null, ...over,
});
const spans = [
  span('menu', null, { name: 'Menu.Grpc', startedAt: '2026-12-10T02:36:23.500Z', durationMs: 600 }),
  span('token', 'menu', { name: 'POST', kind: 'Client', status: 'Error', startedAt: '2026-12-10T02:36:23.930Z', durationMs: 25 }),
];
const log = (spanId: string | null, body: string, timestamp = '2026-12-10T02:36:23.953Z'): LogRecord => ({
  timestamp, severity: 'Warning', severityNumber: 13, service: 'hd-contents-demo', environment: null, instance: null, body, bodyTruncated: false,
  traceId: id, spanId, attributes: {},
});
const own = log('token', 'POST returned 400');
const inTrace = [own, log('menu', 'Token refresh failed: token endpoint returned 400'), log('9f9f9f9f9f9f9f9f', '[gRPC] GetMenu has no access token')];
const findings: TraceFindings = {
  traceId: id, summary: { rootService: 'hd-contents-demo', rootName: 'Menu.Grpc', status: null, durationMs: 600, usualMs: null, usualScope: 'route', spans: 2, services: 1, logs: 3 },
  findings: [{ kind: 'log', severity: 'warning', text: 'Warning log in hd-contents-demo: [gRPC] GetMenu has no access token', evidence: [{ log: { timestamp: '2026-12-10T02:36:23.954Z', spanId: '9f9f9f9f9f9f9f9f' } }] }],
};

async function open(selected?: string, failRelated = 0) {
  const reads: Record<string, unknown>[] = [];
  const api = { tenant$: EMPTY, tenantKnown: () => false, trace: () => of({ traceId: id, truncated: false, spans }), traceFindings: () => of(findings),
    logs: (q: Record<string, unknown>) => { reads.push(q); if (!q['spanId'] && failRelated-- > 0) return throwError(() => new HttpErrorResponse({ status: 500 })); return of({ items: q['spanId'] ? [own] : inTrace, nextCursor: null, truncated: false }); } } as Record<string, unknown>;
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({ providers: [provideRouter([{ path: '**', children: [] }]), provideNoopAnimations(),
    { provide: ApiService, useValue: new Proxy(api, { get: (t, name: string) => (name in t ? t[name] : () => EMPTY) }) },
    { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }] });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const f = TestBed.createComponent(TracePage);
  f.componentRef.setInput('traceId', id);
  if (selected) f.componentRef.setInput('span', selected);
  for (let i = 0; i < 4; i++) { f.detectChanges(); await f.whenStable(); }
  return { f, el: f.nativeElement as HTMLElement, navigate, reads };
}
const text = (e: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim() ?? '';

describe('span logs: exact first, then related by trace and time', () => {
  it('lists the trace\'s other logs while the span ran, each with its span: the parent, or one not in the trace', async () => {
    const { el, reads } = await open('token');
    const related = [...el.querySelectorAll('[data-testid=span-related-log]')].map(text);
    expect(related).toHaveLength(2);
    expect(related[0]).toContain('parent · Menu.Grpc');
    expect(related[0]).toContain('Token refresh failed');
    expect(related[1]).toContain('a span not in this trace');
    expect(related.some(r => r.includes('POST returned 400'))).toBe(false);
    // A second either side of the span, by trace id, not span id.
    expect(reads).toContainEqual(expect.objectContaining({ traceId: id, from: '2026-12-10T02:36:22.930Z', to: '2026-12-10T02:36:24.955Z' }));
    expect(reads.find(q => q['spanId'] === 'token')).toBeDefined();
  });

  it('a failed related read says so, and Retry reads again', async () => {
    const { f, el } = await open('token', 1);
    const error = el.querySelector('[data-testid=load-error]')!;
    expect(text(error)).toContain('related logs');
    document.body.appendChild(el); // focus needs a page
    const retry = error.querySelector<HTMLButtonElement>('[data-testid=load-error-retry]')!;
    retry.focus();
    retry.click();
    for (let i = 0; i < 4; i++) { f.detectChanges(); await f.whenStable(); }
    expect(el.querySelector('[data-testid=load-error]')).toBeNull();
    expect(el.querySelectorAll('[data-testid=span-related-log]')).toHaveLength(2);
    // The button went with the error: focus moves to the span's heading, not to the page.
    await new Promise(r => setTimeout(r));
    expect(document.activeElement?.getAttribute('data-testid')).toBe('span-detail-title');
    el.remove();
  });

  it('a related log\'s span label is a chip link to that span; following it focuses the span\'s row', async () => {
    const { f, el } = await open('token');
    document.body.appendChild(el); // focus needs a page
    const link = el.querySelector('[data-testid=related-log-span]') as HTMLAnchorElement;
    expect([link.tagName, link.classList.contains('jc-chip')]).toEqual(['A', true]);
    expect(new URL(link.href).searchParams.get('span')).toBe('menu');
    link.click();
    for (let i = 0; i < 3; i++) { f.detectChanges(); await f.whenStable(); }
    expect((document.activeElement as HTMLElement).dataset['spanId']).toBe('menu');
    el.remove();
  });

  it('a warning whose span isn\'t in the trace selects the innermost span running when it was written', async () => {
    const { el, navigate } = await open();
    (el.querySelector('[data-testid=finding-log]') as HTMLButtonElement).click();
    expect(navigate).toHaveBeenLastCalledWith([], expect.objectContaining({ queryParams: { span: 'token' } }));
  });
});
