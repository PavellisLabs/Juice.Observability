import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, of } from 'rxjs';
import { describe, expect, it } from 'vitest';
import { ApiService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { LogRecord } from '../../projects/juice-js/observability/src/lib/core/models';
import { LogTable } from '../../projects/juice-js/observability/src/lib/shared/telemetry';

const log = (body: string, over: Partial<LogRecord> = {}): LogRecord => ({
  timestamp: '2026-12-08T10:00:00.000Z', severity: 'Information', severityNumber: 9, service: 'hd-identity', environment: null, instance: null,
  body, bodyTruncated: false, traceId: 'f3'.repeat(16), spanId: null, attributes: {}, ...over,
});

function setup(api: Record<string, unknown>) {
  const fake = new Proxy({ tenant$: EMPTY, tenantKnown: () => false, ...api } as Record<string, unknown>, {
    get: (t, name: string) => (name in t ? t[name] : () => EMPTY),
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({ providers: [provideRouter([{ path: '**', children: [] }]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
    { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }] });
}

async function settle(f: { detectChanges(): void; whenStable(): Promise<unknown> }) {
  for (let i = 0; i < 3; i++) { f.detectChanges(); await f.whenStable(); }
  f.detectChanges();
}

describe('#312: a request the sampler dropped', () => {
  it("a log line of an unsampled trace says so and links the trace's logs; sampled or unknown lines link the trace", async () => {
    setup({ logs: () => of({ items: [log('dropped', { sampled: false }), log('kept', { sampled: true, traceId: 'aa'.repeat(16) }), log('unknown', { traceId: 'bb'.repeat(16) })], nextCursor: null, truncated: false }) });
    const f = TestBed.createComponent(LogTable);
    await settle(f);
    const cells = [...f.nativeElement.querySelectorAll('tbody tr')].map((r: Element) => r.lastElementChild!);
    const dropped = cells[0].querySelector('[data-testid=log-not-sampled]') as HTMLAnchorElement;
    expect(dropped.textContent!.trim()).toBe('Not sampled');
    expect(dropped.getAttribute('href')).toContain(`trace=${'f3'.repeat(16)}`);
    expect(dropped.getAttribute('href')).not.toContain('/traces/');
    // An hour either side of the line, so the trace's logs are found however old it is.
    expect(dropped.getAttribute('href')).toContain('from=2026-12-08T09:00:00.000Z');
    expect(dropped.getAttribute('href')).toContain('to=2026-12-08T11:00:00.000Z');
    expect(cells.slice(1).map(c => c.querySelector('a')!.getAttribute('href')!.includes('/traces/'))).toEqual([true, true]);
  });

});
