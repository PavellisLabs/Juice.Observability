// init() end to end in a page: what reaches the endpoint, which requests carry traceparent, consent and delivery.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { init, type RumConfig, type RumHandle } from '../src/index';

const endpoint = 'https://shop.example.com/rum';
const appKey = `jrk_${'a'.repeat(32)}`;
const posts = (signal: string) => `${endpoint}/v1/rum/${appKey}/${signal}`;

let sent: { url: string; init?: RequestInit }[];
let beacons: { url: string; data: Blob }[];
let handle: RumHandle | undefined;
// The test's own error events are handled: not reported as uncaught.
addEventListener('error', e => e.preventDefault());

beforeEach(() => {
  sent = [];
  beacons = [];
  sessionStorage.clear();
  history.replaceState(null, '', '/');
  vi.stubGlobal('fetch', vi.fn(async (url: string | URL | Request, init?: RequestInit) => {
    sent.push({ url: String(url), init });
    return new Response(null, { status: 202 });
  }));
  Object.defineProperty(navigator, 'sendBeacon', { configurable: true, value: (url: string, data: Blob) => (beacons.push({ url, data }), true) });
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
const appRequests = (pattern: RegExp) => sent.filter(s => pattern.test(s.url));
const traceparent = (s: { init?: RequestInit }) => new Headers(s.init?.headers).get('traceparent');
const throwError = (message: string) => dispatchEvent(new ErrorEvent('error', { error: new Error(message), message }));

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
    dispatchEvent(new Event('pageshow'));
    handle!.setConsent('granted');
    throwError('boom again');
    await handle!.shutdown();
    const own = sent.filter(s => s.url.startsWith(endpoint));
    expect(own.length).toBeGreaterThan(0);
    for (const s of own) {
      expect(traceparent(s)).toBeNull();
      expect(s.init).toMatchObject({ method: 'POST', keepalive: true, credentials: 'omit' });
      expect(new Headers(s.init!.headers).get('content-type')).toBe('application/json');
    }
    // Nor does the SDK trace its own posts.
    expect(spans().filter(s => attr(s, 'url.template') === '/rum/v1/rum/:token/traces')).toEqual([]);
  });

  it('pending_consent_no_storage_no_send_buffer_100', async () => {
    const setItem = vi.spyOn(Storage.prototype, 'setItem');
    start({ consent: 'pending' });
    for (let i = 0; i < 150; i++) throwError(`boom ${i}`);
    await new Promise(r => setTimeout(r, 50));
    dispatchEvent(new Event('pagehide'));
    await new Promise(r => setTimeout(r, 50));
    expect(sent.filter(s => s.url.startsWith(endpoint))).toEqual([]);
    expect(beacons).toEqual([]);
    expect(setItem).not.toHaveBeenCalled();
    dispatchEvent(new Event('pageshow'));

    handle!.setConsent('granted');
    await handle!.shutdown();
    expect(setItem).toHaveBeenCalled();
    // 151 items were made (the page view and 150 errors); 100 were held.
    expect(spans().length + logs().length).toBe(100);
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
    expect(sent.filter(s => s.url.startsWith(endpoint))).toEqual([]);
    expect(traceparent(appRequests(/\/api\/a$/)[0])).toBeNull();
    expect(setItem).not.toHaveBeenCalled();
    // Granting after a denial changes nothing.
    handle!.setConsent('granted');
    await handle!.shutdown();
    expect(sent.filter(s => s.url.startsWith(endpoint))).toEqual([]);
    setItem.mockRestore();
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

  it('pagehide_uses_beacon_text_plain', async () => {
    start();
    throwError('boom');
    dispatchEvent(new Event('pagehide'));
    await vi.waitFor(() => expect(beacons.map(b => b.url)).toContain(posts('logs')));
    for (const b of beacons) expect(b.data.type).toBe('text/plain');
    const body = JSON.parse(await beacons.find(b => b.url === posts('logs'))!.data.text());
    expect(body.resourceLogs[0].scopeLogs[0].logRecords[0].eventName).toBe('juice.rum.error');
    dispatchEvent(new Event('pageshow'));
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
