import type { ReadableSpan } from '@opentelemetry/sdk-trace';
import { describe, expect, it } from 'vitest';
import { cleanSpan } from '../src/attributes';

const span = (attributes: ReadableSpan['attributes']) => ({ name: 'HTTP GET', attributes, status: { code: 2, message: 'Failed for jane@example.com' }, events: [{ name: 'fetchStart', attributes: { x: 1 } }],
  links: [{ context: {} }], spanContext: () => ({ traceId: 't' }) }) as unknown as ReadableSpan;

describe('cleanSpan', () => {
  it('attribute_allowlist_drops_http_url_and_user_agent', () => {
    const out = cleanSpan(span({
      'http.url': 'https://API.example.com/orders/42?token=abc&sort=price&page=2#x',
      'http.user_agent': 'Mozilla/5.0',
      'user_agent.original': 'Mozilla/5.0',
      'http.method': 'GET',
      'http.status_code': 200,
      'http.host': 'api.example.com',
      'juice.rum.route': '/cart',
      'enduser.id': 'jane',
    }), ['page', 'sort'], url => url.startsWith('https://api.example.com/'));
    expect(out.attributes).toEqual({
      'http.request.method': 'GET',
      'http.response.status_code': 200,
      'server.address': 'api.example.com',
      'url.template': '/orders/:id',
      // Allowlisted keys only, each value normalized as a route segment.
      'url.query': 'sort=price&page=:id',
      'juice.rum.propagated': true,
      'juice.rum.route': '/cart',
    });
    expect(out.events).toEqual([{ name: 'fetchStart', attributes: {} }]);
    expect(out.links).toEqual([]);
    expect(out.status).toEqual({ code: 2 });
    expect(out.spanContext().traceId).toBe('t');
  });

  it('reads the current semantic conventions too and caps values', () => {
    const out = cleanSpan(span({ 'url.full': 'https://shop.example.com/a', 'http.request.method': 'POST', 'http.response.status_code': 500,
      'juice.rum.route': '/' + 'x'.repeat(400) }), [], () => false);
    expect(out.attributes['http.request.method']).toBe('POST');
    expect(out.attributes['http.response.status_code']).toBe(500);
    expect(out.attributes['url.template']).toBe('/a');
    expect(out.attributes['url.query']).toBeUndefined();
    expect(out.attributes['juice.rum.propagated']).toBe(false);
    expect((out.attributes['juice.rum.route'] as string).length).toBe(256);
  });
});
