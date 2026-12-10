// init() end to end in a page: what reaches the endpoint, which requests carry traceparent, consent and delivery.
import { context, propagation, ROOT_CONTEXT, trace, TraceFlags } from '@opentelemetry/api';
import { W3CTraceContextPropagator } from '@opentelemetry/core';
import { StackContextManager } from '@opentelemetry/sdk-trace';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { init, type RumConfig, type RumHandle } from '../src/index';

const endpoint = 'https://shop.example.com/rum';
const appKey = `jrk_${'a'.repeat(32)}`;
const posts = (signal: string) => `${endpoint}/v1/rum/${appKey}/${signal}`;

let sent: { url: string; init?: RequestInit }[];
let handle: RumHandle | undefined;
// The test's own error events are handled: not reported as uncaught.
addEventListener('error', e => e.preventDefault());

beforeEach(() => {
  sent = [];
  sessionStorage.clear();
  history.replaceState(null, '', '/');
  vi.stubGlobal('fetch', vi.fn(async (url: string | URL | Request, init?: RequestInit) => {
    sent.push({ url: String(url), init });
    return new Response(null, { status: 202 });
  }));
});

afterEach(async () => {
  await handle?.shutdown();
  handle = undefined;
  vi.unstubAllGlobals();
});

const start = (config: Partial<RumConfig> = {}) => (handle = init({ endpoint, appKey, ...config }));

/** The OTLP JSON bodies the SDK posted for a signal. */
const bodies = (signal: 'traces' | 'logs') => sent.filter(s => s.url === posts(signal))
  .map(s => JSON.parse(new TextDecoder().decode(s.init!.body as Uint8Array)));
const spans = () => bodies('traces').flatMap(b => b.resourceSpans.flatMap((r: any) => r.scopeSpans.flatMap((s: any) => s.spans)));
const logs = () => bodies('logs').flatMap(b => b.resourceLogs.flatMap((r: any) => r.scopeLogs.flatMap((s: any) => s.logRecords)));
const attr = (item: any, key: string) => {
  const v = item.attributes.find((a: any) => a.key === key)?.value;
  return v && (v.stringValue ?? v.boolValue ?? v.doubleValue ?? v.intValue);
};
const own = () => sent.filter(s => s.url.startsWith(endpoint));
const appRequests = (pattern: RegExp) => sent.filter(s => pattern.test(s.url));
const traceparent = (s: { init?: RequestInit }) => new Headers(s.init?.headers).get('traceparent');
const throwError = (message: string) => dispatchEvent(new ErrorEvent('error', { error: new Error(message), message }));
const tick = () => new Promise(r => setTimeout(r, 50));

describe('init', () => {
  it('traceparent_only_to_page_origin_and_propagateTo', async () => {
    start({ propagateTo: ['https://API.example.com:443/'] });
    for (const url of ['https://shop.example.com/api/a', 'https://api.example.com/b', 'https://api.example.com.evil.com/c', 'https://third.example.net/d', '/relative'])
      await fetch(url);
    const header = (url: string) => traceparent(appRequests(new RegExp(`^${url.replace(/[.?]/g, '\\$&')}$`))[0]);
    expect(header('https://shop.example.com/api/a')).toMatch(/^00-[0-9a-f]{32}-[0-9a-f]{16}-01$/);
    expect(header('https://api.example.com/b')).toMatch(/^00-/);
    expect(header('https://shop.example.com/relative')).toMatch(/^00-/);
    expect(header('https://api.example.com.evil.com/c')).toBeNull();
    expect(header('https://third.example.net/d')).toBeNull();
  });

  it('no_traceparent_unsampled', async () => {
    start({ sampleRate: 0 });
    await fetch('https://shop.example.com/api/a');
    expect(traceparent(appRequests(/\/api\/a$/)[0])).toBeNull();
  });

  it('propagateTo_wildcard_refused', async () => {
    vi.spyOn(console, 'warn').mockImplementation(() => {});
    start({ propagateTo: ['https://*.example.com', '*', 'https://api.example.com/path'] });
    await fetch('https://api.example.com/b');
    expect(traceparent(appRequests(/api\.example\.com\/b$/)[0])).toBeNull();
    expect(console.warn).toHaveBeenCalledTimes(3);
  });

  it('endpoint_never_gets_traceparent', async () => {
    start({ propagateTo: [new URL(endpoint).origin], consent: 'pending' });
    await fetch('https://shop.example.com/api/a');
    throwError('boom');
    // Held items go out when consent is given, outside any export: the SDK's own fetch must still be the uninstrumented one.
    dispatchEvent(new Event('pagehide'));
    handle!.setConsent('granted');
    throwError('boom again');
    // The page itself calling the endpoint's origin and path is not traced either (ignoreUrls).
    await fetch(`${endpoint}/v1/rum/${appKey}/logs`, { method: 'POST' });
    await handle!.shutdown();
    expect(own().length).toBeGreaterThan(1);
    for (const s of own()) expect(traceparent(s)).toBeNull();
    expect(spans().filter(s => attr(s, 'server.address') === 'shop.example.com' && String(attr(s, 'url.template')).startsWith('/rum'))).toEqual([]);
  });

  it('api_calls_traced_when_the_endpoint_is_the_page_origin', async () => {
    handle = init({ endpoint: 'https://shop.example.com', appKey });
    await fetch('https://shop.example.com/api/a');
    expect(traceparent(appRequests(/\/api\/a$/)[0])).toMatch(/^00-/);
  });

  it('posts_keepalive_text_plain_without_credentials', async () => {
    start();
    throwError('boom');
    await handle!.shutdown();
    expect(own().length).toBeGreaterThan(0);
    for (const s of own()) {
      expect(s.init).toMatchObject({ method: 'POST', keepalive: true, credentials: 'omit' });
      expect(new Headers(s.init!.headers).get('content-type')).toBe('text/plain');
    }
  });

  it('pagehide_flushes_with_keepalive', async () => {
    start();
    throwError('boom');
    dispatchEvent(new Event('pagehide'));
    await vi.waitFor(() => expect(own().map(s => s.url)).toContain(posts('logs')));
    expect(own().every(s => s.init?.keepalive === true)).toBe(true);
    expect(logs()[0].eventName).toBe('juice.rum.error');
  });

  it('spans_leave_within_a_second_without_pagehide', async () => {
    // A tab closed without pagehide (or a browser that never fires it) must not cost the spans: they go out on a 1 s batch, as logs do.
    start();
    await vi.waitFor(() => expect(spans().map(s => s.name)).toContain('page_view'), { timeout: 2500, interval: 100 });
  });

  it('first_page_view_sent_at_once_later_items_batched', async () => {
    vi.useFakeTimers();
    try {
      start();
      await vi.advanceTimersByTimeAsync(0);
      expect(spans().map(s => s.name)).toEqual(['page_view']);
      handle!.setRoute('/next');
      throwError('boom');
      await vi.advanceTimersByTimeAsync(900);
      expect([spans().length, logs().length]).toEqual([1, 0]);
      await vi.advanceTimersByTimeAsync(200);
      expect([spans().length, logs().length]).toEqual([2, 1]);
    } finally {
      vi.useRealTimers();
    }
  });

  it('keepalive_bodies_stay_within_the_shared_64kib_quota', async () => {
    // The browser refuses a keepalive request once the page's keepalive bodies in flight pass 64 KiB together.
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      sent.push({ url: String(url), init });
      return new Promise<Response>(() => {});   // still in flight
    }));
    start();
    for (let i = 0; i < 100; i++) throwError(`${i} ${'x'.repeat(1000)}`);
    dispatchEvent(new Event('pagehide'));
    await vi.waitFor(() => expect(logs().length).toBe(100));
    const size = (s: { init?: RequestInit }) => (s.init!.body as Uint8Array).length;
    expect(own().every(s => size(s) <= 65536)).toBe(true);
    const keepalive = own().filter(s => s.init!.keepalive);
    expect(keepalive.length).toBeGreaterThan(0);
    expect(keepalive.reduce((n, s) => n + size(s), 0)).toBeLessThanOrEqual(65536);
    expect(own().length).toBeGreaterThan(keepalive.length);
  });

  it('pending_consent_no_storage_no_send_buffer_100', async () => {
    const setItem = vi.spyOn(Storage.prototype, 'setItem');
    start({ consent: 'pending' });
    for (let i = 0; i < 150; i++) throwError(`boom ${i}`);
    // Not even trace context leaves while consent is pending: the API instrumentations aren't registered yet.
    await fetch('https://shop.example.com/api/a');
    expect(traceparent(appRequests(/\/api\/a$/)[0])).toBeNull();
    await tick();
    dispatchEvent(new Event('pagehide'));
    await tick();
    expect(own()).toEqual([]);
    expect(setItem).not.toHaveBeenCalled();

    handle!.setConsent('granted');
    await fetch('https://shop.example.com/api/b');
    expect(traceparent(appRequests(/\/api\/b$/)[0])).toMatch(/^00-/);
    await handle!.shutdown();
    expect(setItem).toHaveBeenCalled();
    // 101 items were kept (the page view and 100 errors, the cap per page view); 100 were held.
    expect(spans().filter(s => s.name === 'page_view').length + logs().length).toBe(100);
    expect(spans().some(s => attr(s, 'url.template') === '/api/a')).toBe(false);
    setItem.mockRestore();
  });

  it('denied_drops_and_stops', async () => {
    const setItem = vi.spyOn(Storage.prototype, 'setItem');
    start({ consent: 'pending' });
    throwError('before');
    handle!.setConsent('denied');
    throwError('after');
    await fetch('https://shop.example.com/api/a');
    await handle!.shutdown();
    expect(own()).toEqual([]);
    expect(traceparent(appRequests(/\/api\/a$/)[0])).toBeNull();
    expect(setItem).not.toHaveBeenCalled();
    // Granting after a denial changes nothing.
    handle!.setConsent('granted');
    await handle!.shutdown();
    expect(own()).toEqual([]);
    setItem.mockRestore();
  });

  it('deny_after_grant_removes_the_session_key', async () => {
    start();
    expect(sessionStorage.getItem('juice.rum.session')).not.toBeNull();
    await handle!.shutdown();
    start();
    await tick();   // the first page view went out at once, while consent was granted
    sent = [];
    throwError('held');
    handle!.setConsent('denied');
    await tick();
    expect(sessionStorage.getItem('juice.rum.session')).toBeNull();
    expect(own()).toEqual([]);
  });

  it('second_init_refused_while_live', async () => {
    start();
    expect(() => init({ endpoint, appKey })).toThrow(/already running/);
    await handle!.shutdown();
    expect(() => start()).not.toThrow();
  });

  it('init_beside_existing_otel_never_propagates_unsampled_and_shutdown_leaves_host_globals', async () => {
    // The host page set up OpenTelemetry first.
    const hostContext = new StackContextManager().enable();
    expect(context.setGlobalContextManager(hostContext)).toBe(true);
    expect(propagation.setGlobalPropagator(new W3CTraceContextPropagator())).toBe(true);
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    try {
      start({ sampleRate: 0 });
      expect(warn).toHaveBeenCalledWith(expect.stringMatching(/OpenTelemetry/));
      await fetch('https://shop.example.com/api/a');
      expect(traceparent(appRequests(/\/api\/a$/)[0])).toBeNull();
      throwError('still sent');
      await handle!.shutdown();
      expect(logs().length).toBe(1);
      expect(spans().filter(s => s.name.startsWith('HTTP'))).toEqual([]);

      // The host's globals are untouched: its propagator injects a sampled context, its context manager still carries context.
      const sampled = trace.setSpanContext(ROOT_CONTEXT, { traceId: '1'.repeat(32), spanId: '2'.repeat(16), traceFlags: TraceFlags.SAMPLED });
      const carrier: Record<string, string> = {};
      propagation.inject(sampled, carrier);
      expect(carrier.traceparent).toBe(`00-${'1'.repeat(32)}-${'2'.repeat(16)}-01`);
      expect(context.with(sampled, () => context.active())).toBe(sampled);
    } finally {
      warn.mockRestore();
      propagation.disable();
      context.disable();
    }
  });

  it('errors_sent_when_unsampled', async () => {
    start({ sampleRate: 0 });
    throwError('boom at https://shop.example.com/a?token=secret for jane@example.com');
    await handle!.shutdown();
    expect(spans()).toEqual([]);
    const [error] = logs();
    expect(error.eventName).toBe('juice.rum.error');
    expect(attr(error, 'juice.rum.error.kind')).toBe('error');
    expect(attr(error, 'exception.message')).toBe('boom at https://shop.example.com/a for ***email***');
    expect(attr(error, 'juice.rum.session.id')).toMatch(/^[0-9a-f]{32}$/);
    expect(attr(error, 'juice.rum.page_view.id')).toMatch(/^[0-9a-f]{32}$/);
  });

  it('at_most_100_errors_per_page_view_and_no_repeats', async () => {
    start();
    for (let i = 0; i < 3; i++) throwError('same');
    for (let i = 0; i < 120; i++) throwError(`boom ${i}`);
    handle!.setRoute('/next');
    throwError('same');
    await handle!.shutdown();
    const messages = logs().map(l => attr(l, 'exception.message'));
    expect(messages.filter(m => m === 'same').length).toBe(2);
    expect(messages.length).toBe(101);
  });

  it('spa_route_hook_used_else_normalized', async () => {
    history.replaceState(null, '', '/orders/42?token=x');
    let template: string | undefined = '/orders/:orderId';
    start({ route: () => template });
    template = undefined;
    handle!.setRoute('/users/:userId');
    history.replaceState(null, '', '/cart/abc123');
    handle!.setRoute('/cart/abc123');
    await handle!.shutdown();
    const views = spans().filter(s => s.name === 'page_view');
    expect(views.map(s => attr(s, 'juice.rum.route'))).toEqual(['/orders/:orderId', '/users/:userId', '/cart/abc123']);
    expect(new Set(views.map(s => attr(s, 'juice.rum.page_view.id'))).size).toBe(3);
  });

  it('errors_keep_the_route_and_page_view_they_happened_in', async () => {
    history.replaceState(null, '', '/orders/42');
    start();
    throwError('first');
    handle!.setRoute('/orders/:orderId');
    throwError('second');
    await handle!.shutdown();
    const [view1, view2] = spans().filter(s => s.name === 'page_view').map(s => attr(s, 'juice.rum.page_view.id'));
    expect(logs().map(l => [attr(l, 'exception.message'), attr(l, 'juice.rum.route'), attr(l, 'juice.rum.page_view.id')]))
      .toEqual([['first', '/orders/:id', view1], ['second', '/orders/:orderId', view2]]);
  });

  it('page_view_route_from_location_when_no_hook', async () => {
    history.replaceState(null, '', '/orders/42?token=x');
    start();
    await handle!.shutdown();
    expect(spans().filter(s => s.name === 'page_view').map(s => attr(s, 'juice.rum.route'))).toEqual(['/orders/:id']);
  });

  it('sends no resource attribute but the connection type', async () => {
    start();
    await handle!.shutdown();
    const [body] = bodies('traces');
    expect(body.resourceSpans[0].resource.attributes).toEqual([{ key: 'network.effective_type', value: { stringValue: 'unknown' } }]);
  });
});
