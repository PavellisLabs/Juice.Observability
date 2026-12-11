import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of, throwError } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { ApiService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { LogRecord, Span, TraceFindings } from '../../projects/juice-js/observability/src/lib/core/models';
import { TracePage } from '../../projects/juice-js/observability/src/lib/pages/trace.page';
import { floorEnd } from '../../projects/juice-js/observability/src/lib/shared/trace-findings';

const id = 'ab'.repeat(16);
const span = (spanId: string, parentSpanId: string | null, over: Partial<Span> = {}): Span => ({
  spanId, parentSpanId, serviceId: null, service: 'shop-web', environment: null, instance: null, host: null, name: spanId, kind: 'Server',
  startedAt: '2026-12-08T10:00:00.000Z', durationMs: 5, status: 'Ok', statusMessage: null, scope: null, scopeVersion: null, attributes: {}, events: [],
  links: [], target: null, instanceId: null, ...over,
});
const spans = [span('root', null, { name: 'GET /orders', durationMs: 18800 }), span('call', 'root', { name: 'POST auth.example.test', kind: 'Client' })];
const log = (timestamp: string, spanId: string | null): LogRecord => ({
  timestamp, severity: 'Error', severityNumber: 17, service: 'orders-api', environment: null, instance: null, body: 'refused', bodyTruncated: false,
  traceId: id, spanId, attributes: {},
});
const summary = { rootService: 'shop-web', rootName: 'GET /orders', status: '200', durationMs: 18800, usualMs: 63, usualScope: 'route' as const, spans: 2, services: 1, logs: 1 };
const findings: TraceFindings = {
  traceId: id, summary,
  findings: [
    { kind: 'hidden-failure', severity: 'error', text: 'The request answered 200, but a call failed.', evidence: [{ span: 'call' }] },
    { kind: 'log', severity: 'warning', text: 'orders-api logged: refused', evidence: [{ log: { timestamp: '2026-12-08T10:00:01.000Z', spanId: 'call' } }] },
    { kind: 'time', severity: 'info', text: 'Most of the time: auth.example.test (no telemetry).', evidence: [{ span: 'call' }] },
  ],
};
const http = (status: number) => throwError(() => new HttpErrorResponse({ status, error: { title: status === 404 ? 'Trace not found' : 'Failed' } }));

function open(api: { trace?: () => Observable<unknown>; traceFindings?: () => Observable<unknown>; logs?: () => Observable<unknown> }) {
  const base = { tenant$: EMPTY, tenantKnown: () => false, trace: () => of({ traceId: id, truncated: false, spans }), traceFindings: () => of(findings),
    logs: () => of({ items: [log('2026-12-08T10:00:01.000Z', 'call')], nextCursor: null, truncated: false }), ...api } as Record<string, unknown>;
  const fake = new Proxy(base, { get: (t, name: string) => (name in t ? t[name] : () => EMPTY) });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({ providers: [provideRouter([{ path: '**', children: [] }]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
    { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }] });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const f = TestBed.createComponent(TracePage);
  f.componentRef.setInput('traceId', id);
  return { f, navigate, el: f.nativeElement as HTMLElement };
}
async function settle(f: { detectChanges(): void; whenStable(): Promise<unknown> }) {
  for (let i = 0; i < 4; i++) { f.detectChanges(); await f.whenStable(); }
}
const text = (e: Element | null) => e?.textContent?.replace(/\s+/g, ' ').trim();

describe('trace findings (#267): the panel', () => {
  it('opens the trace with the summary, the problems by severity and the details collapsed', async () => {
    const { f, el } = open({});
    await settle(f);
    expect(text(el.querySelector('[data-testid=findings-summary]'))).toBe('shop-web GET /orders · 200 · 18.80 s (usual 63 ms for this route) · 2 spans in 1 service · 1 log line');
    const rows = [...el.querySelectorAll('[data-testid=finding]')];
    expect(rows.map(r => r.getAttribute('data-kind'))).toEqual(['hidden-failure', 'log', 'time']);
    expect(rows.map(r => r.querySelector('strong')!.textContent)).toEqual(['Error', 'Warning', 'Info']);
    expect(rows[2].closest('details')!.open).toBe(false);
    expect(text(el.querySelector('details > summary'))).toBe('Details (1)');
    expect(text(rows[0].querySelector('[data-testid=finding-span]'))).toBe('POST auth.example.test');
  });

  it('a span chip selects the span; a log chip opens the logs on its line', async () => {
    const { f, el, navigate } = open({});
    await settle(f);
    (el.querySelector('[data-testid=finding-span]') as HTMLButtonElement).click();
    expect(navigate).toHaveBeenLastCalledWith([], expect.objectContaining({ queryParams: { span: 'call' } }));
    (el.querySelector('[data-testid=finding-log]') as HTMLButtonElement).click();
    await settle(f);
    const row = el.querySelector('[data-testid=trace-log-row]')!;
    expect(row.classList).toContain('jc-selected');
    expect(el.querySelector('[data-testid=trace-logs]')).not.toBeNull();
  });

  it('says "No problems found" when only details remain', async () => {
    const { f, el } = open({ traceFindings: () => of({ ...findings, findings: findings.findings.filter(x => x.severity === 'info') }) });
    await settle(f);
    expect(text(el.querySelector('[data-testid=findings-none]'))).toBe('No problems found.');
  });

  it.each([404, 500])('a findings call that fails (%s) leaves the trace page as it was, without the panel', async status => {
    const { f, el } = open({ traceFindings: () => http(status) });
    await settle(f);
    expect(el.querySelector('[data-testid=trace-findings]')).toBeNull();
    expect(el.querySelectorAll('.jc-wf-row').length).toBeGreaterThan(0);
    expect(el.querySelector('jc-load-error')).toBeNull();
  });
});

describe('trace findings (#267): a trace with no spans', () => {
  const none = { traceId: id, summary: { ...summary, rootService: null, rootName: null, status: null, durationMs: null, usualMs: null, usualScope: null, spans: 0, services: 0, logs: 3 },
    findings: [{ kind: 'not-sampled' as const, severity: 'info' as const, text: "The app's sampler dropped this request: 3 log lines carry its id, no spans.", evidence: [] }] };

  it('shows the not-sampled finding and the logs instead of "not found"', async () => {
    const { f, el } = open({ trace: () => http(404), traceFindings: () => of(none) });
    await settle(f);
    expect(el.querySelector('jc-load-error')).toBeNull();
    expect(text(el.querySelector('[data-testid=findings-summary]'))).toBe('No spans · 3 log lines');
    const finding = el.querySelector('[data-testid=finding]')!;
    expect(finding.getAttribute('data-kind')).toBe('not-sampled');
    expect(finding.closest('details')).toBeNull();
    expect(el.querySelector('[data-testid=findings-none]')).toBeNull();
    expect(el.querySelector('[data-testid=trace-logs] jc-log-table')).not.toBeNull();
  });

  it("asks for the findings in the page's window, where a trace only its logs carry is looked for", async () => {
    const asked: unknown[] = [];
    const { f } = open({ trace: () => http(404), traceFindings: ((...args: unknown[]) => { asked.push(args[1]); return of(none); }) as () => Observable<unknown> });
    await TestBed.inject(Router).navigateByUrl('/?from=2026-12-01T09:00:00.000Z&to=2026-12-01T11:00:00.000Z');
    await settle(f);
    expect(asked.at(-1)).toEqual({ from: '2026-12-01T09:00:00.000Z', to: '2026-12-01T11:00:00.000Z' });
  });

  it('with no logs either, it is not found, as before', async () => {
    const { f, el } = open({ trace: () => http(404), traceFindings: () => http(404) });
    await settle(f);
    expect(text(el.querySelector('jc-load-error'))).toContain('Trace not found');
    expect(el.querySelector('[data-testid=trace-findings]')).toBeNull();
  });
});

describe('trace findings (#459): where the shrunk card ends', () => {
  const card = (problems: number, details: boolean) => {
    const el = document.createElement('section');
    el.innerHTML = '<h2>Findings</h2><p>summary</p>'
      + (problems ? '<ul class="jc-findings-list">' + '<li class="jc-finding">p</li>'.repeat(problems) + '</ul>' : '<p class="none">No problems found.</p>')
      + (details ? '<details class="jc-findings-details"><summary>Details (2)</summary><ul class="jc-findings-list"><li class="jc-finding">d</li></ul></details>' : '');
    return el;
  };

  it('takes the "Details (n)" line in under a lone problem, so it is never cut in half', () => {
    expect(floorEnd(card(1, true))?.textContent).toBe('Details (2)');
    expect(floorEnd(card(1, false))?.textContent).toBe('p');
  });

  it('ends at the first problem when more follow; with none, at the end of the card', () => {
    const two = card(2, true);
    expect(floorEnd(two)).toBe(two.querySelector('.jc-finding'));
    const none = card(0, true);
    expect(floorEnd(none)).toBe(none.querySelector('details'));
  });
});
