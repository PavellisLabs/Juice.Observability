import { ErrorHandler } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, of } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { LogBody, fillTemplate } from '../../projects/juice-js/observability/src/lib/shared/log-body';
import { LogsPage } from '../../projects/juice-js/observability/src/lib/pages/logs.page';
import { TracePage } from '../../projects/juice-js/observability/src/lib/pages/trace.page';

describe('fillTemplate', () => {
  it('fills named tokens, with a format or an alignment, a sigil key and a dotted key', () => {
    const a = { StatusCode: '500', Detail: 'pool exhausted', Method: 'POST', Message: 'refused', X: '7', '@Order': 'o-1', 'order.id': '42' };
    expect(fillTemplate('{Method} failed with {StatusCode}: {Detail}', a)).toBe('POST failed with 500: pool exhausted');
    expect(fillTemplate('Charge failed: {Message}', a)).toBe('Charge failed: refused');
    expect(fillTemplate('{X:0.00}|{X,8}|{@Order}|{order.id}', a)).toBe('7|7|o-1|42');
  });

  it('leaves unknown, case-mismatched, unclosed and non-template tokens as written; {{ and }} are braces', () => {
    const a = { StatusCode: '500' };
    expect(fillTemplate('{Missing} {statuscode}', a)).toBe('{Missing} {statuscode}');
    expect(fillTemplate('{{x}} {StatusCode}', a)).toBe('{x} 500');
    expect(fillTemplate('failed {Stat', a)).toBe('failed {Stat');
    for (const same of ['{}', '{ }', '{"a":1,"b":{"c":2}}', 'plain']) expect(fillTemplate(same, a)).toBe(same);
    expect(fillTemplate('{{{StatusCode}}}', a)).toBe('{500}');
  });

  it('returns a body with nothing to fill unchanged, and caps a filled one', () => {
    const json = '{"x":"{{h}}"} then {"a":{"b":1}}';
    expect(fillTemplate(json, {})).toBe(json);
    const filled = fillTemplate('{A}'.repeat(1365), { A: 'a'.repeat(1024) });
    expect(filled.length).toBeLessThan(4200);
    expect(filled.endsWith('(truncated)')).toBe(true);
  });

  it('is one pass, and a hostile body or value is inert text', () => {
    expect(fillTemplate('{A} {B}', { A: '{B}', B: 'b' })).toBe('{B} b');
    expect(fillTemplate('{A}', { A: '$& $1 $$ `' })).toBe('$& $1 $$ `');
    expect(fillTemplate('{__proto__} {constructor} {toString} {0} {a{b}} {', { b: 'B' })).toBe('{__proto__} {constructor} {toString} {0} {aB} {');
    expect(fillTemplate('{__proto__}', JSON.parse('{"__proto__":"own"}'))).toBe('own');
  });
});

describe('jc-log-body attributes', () => {
  const open = async (body: string, attributes: Record<string, string>) => {
    TestBed.resetTestingModule();
    const f = TestBed.createComponent(LogBody);
    f.componentRef.setInput('body', body);
    f.componentRef.setInput('attributes', attributes);
    f.detectChanges();
    return f;
  };
  const el = (f: { nativeElement: HTMLElement }, id: string) => f.nativeElement.querySelector(`[data-testid="${id}"]`) as HTMLButtonElement | null;

  it('shows the filled body as text; a value is never markup', async () => {
    const f = await open('Charge failed ({Reason})', { Reason: '<b>x</b>\u0007\r\npool' });
    const pre = f.nativeElement.querySelector('pre')!;
    expect(pre.textContent).toBe('Charge failed (<b>x</b>\u0007\r\npool)');
    expect(pre.querySelector('b')).toBeNull();
  });

  it('clamps a filled body over 240 characters with Show more', async () => {
    const f = await open('{V}', { V: 'y'.repeat(1024) });
    expect(el(f, 'log-body-toggle')!.textContent!.trim()).toBe('Show more');
  });

  it('has no Attributes button without attributes', async () => {
    expect(el(await open('plain', {}), 'log-attrs-toggle')).toBeNull();
  });

  it('the Attributes button is a real button that opens a panel with every attribute, stack trace line breaks included', async () => {
    const stack = 'at A()\n   at B()';
    const f = await open('x', { 'exception.message': 'boom', 'exception.stacktrace': stack, Reason: 'r', empty: '' });
    const button = el(f, 'log-attrs-toggle')!;
    expect(button.tagName).toBe('BUTTON');
    expect(button.textContent!.trim()).toBe('Attributes (3)');
    expect(button.getAttribute('aria-label')).toBe('Attributes (3) of this log message');
    expect(button.getAttribute('aria-expanded')).toBe('false');
    expect(el(f, 'log-attrs')).toBeNull();
    button.focus();
    button.click();   // Enter and Space on a button dispatch this click
    f.detectChanges();
    expect(button.getAttribute('aria-expanded')).toBe('true');
    expect(document.activeElement).toBe(button);
    const panel = el(f, 'log-attrs')!;
    expect(panel.id).toBe(button.getAttribute('aria-controls'));
    const cells = Array.from(panel.querySelectorAll('td'));
    expect(cells.map(c => c.textContent)).toEqual(['boom', stack, 'r']);
    button.click();
    f.detectChanges();
    expect(button.getAttribute('aria-expanded')).toBe('false');
  });

  it('a click on the button does not reach the row', async () => {
    const f = await open('x', { a: 'b' });
    const row = vi.fn();
    f.nativeElement.addEventListener('click', row);
    el(f, 'log-attrs-toggle')!.click();
    expect(row).not.toHaveBeenCalled();
  });
});

describe('log lists pass the attributes', () => {
  const rec = { timestamp: '2026-11-30T10:00:00.110Z', severity: 'Error', severityNumber: 17, service: 'shop/payments', environment: null, instance: null,
    body: 'Charge failed ({Reason})', bodyTruncated: false, traceId: 'ef'.repeat(16), spanId: 'r', attributes: { Reason: 'pool exhausted' } };
  const setup = (api: Record<string, () => unknown>) => {
    const fake = new Proxy({ tenant$: EMPTY, tenantKnown: () => false } as Record<string, unknown>, {
      get: (t, name: string) => name in t ? t[name] : () => (api[name]?.() ?? EMPTY),
    });
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [provideRouter([{ path: '**', children: [] }]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
        { provide: ErrorHandler, useValue: { handleError: () => { /* ignore */ } } },
        { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => true }, { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => true },
        { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
    });
  };
  const logs = () => of({ items: [rec], truncated: false, nextCursor: null });

  it('the Logs page fills the body and offers the attributes', async () => {
    setup({ logs, resources: () => of({ items: [], nextCursor: null }) });
    const f = TestBed.createComponent(LogsPage);
    f.detectChanges(); await f.whenStable(); f.detectChanges();
    expect(f.nativeElement.querySelector('pre.jc-body').textContent).toBe('Charge failed (pool exhausted)');
    expect(f.nativeElement.querySelector('[data-testid="log-attrs-toggle"]')).not.toBeNull();
  });

  it('the trace logs fill the body and offer the attributes', async () => {
    const span = { spanId: 'r', parentSpanId: null, service: 'shop/checkout', name: 'POST /orders', status: 'Ok', kind: 'Server', startedAt: '2026-11-30T10:00:00.000Z',
      durationMs: 120, attributes: {}, events: [], links: [] };
    setup({ trace: () => of({ traceId: rec.traceId, truncated: false, spans: [span] }), logs });
    const f = TestBed.createComponent(TracePage);
    f.componentRef.setInput('traceId', rec.traceId);
    f.detectChanges(); await f.whenStable(); f.detectChanges();
    (f.nativeElement.querySelector('[data-testid="trace-logs-toggle"]') as HTMLButtonElement).click();
    f.detectChanges(); await f.whenStable(); f.detectChanges();
    const logsEl = f.nativeElement.querySelector('[data-testid="trace-logs"]')!;
    expect(logsEl.querySelector('pre.jc-body')!.textContent).toBe('Charge failed (pool exhausted)');
    expect(logsEl.querySelector('[data-testid="log-attrs-toggle"]')).not.toBeNull();
  });
});
