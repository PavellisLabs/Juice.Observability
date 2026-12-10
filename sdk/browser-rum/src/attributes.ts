import type { Attributes } from '@opentelemetry/api';
import type { ReadableSpan } from '@opentelemetry/sdk-trace';
import { allowedQuery, normalizeRoute } from './route.js';

/** Attributes the SDK sets on each item; the Gateway drops every other one and stamps the resource attributes itself. */
export const RumAttributes = {
  Route: 'juice.rum.route',
  Session: 'juice.rum.session.id',
  PageView: 'juice.rum.page_view.id',
  Propagated: 'juice.rum.propagated',
  HttpMethod: 'http.request.method',
  UrlTemplate: 'url.template',
  ServerAddress: 'server.address',
  Query: 'url.query',
  Status: 'http.response.status_code',
  /** Milliseconds for LCP, INP, FCP and TTFB; the unitless score for CLS. */
  VitalName: 'juice.rum.vital.name',
  VitalValue: 'juice.rum.vital.value',
  VitalRating: 'juice.rum.vital.rating',
  ErrorKind: 'juice.rum.error.kind',
  ExceptionType: 'exception.type',
  ExceptionMessage: 'exception.message',
  ExceptionStacktrace: 'exception.stacktrace',
} as const;

export const RumEvents = { WebVital: 'juice.rum.web_vital', Error: 'juice.rum.error' } as const;

export type RumVitalName = 'LCP' | 'INP' | 'CLS' | 'FCP' | 'TTFB';
export type RumVitalRating = 'good' | 'needs-improvement' | 'poor';
export type RumErrorKind = 'error' | 'unhandledrejection';

/** RumLimits of the Gateway. */
export const RumLimits = { MaxBodyBytes: 65536, MaxItemsPerRequest: 500, MaxValueChars: 256, MaxMessageChars: 1024, MaxStackChars: 8192 } as const;

const allowed = new Set<string>(Object.values(RumAttributes));
const caps: Record<string, number> = { [RumAttributes.ExceptionMessage]: RumLimits.MaxMessageChars, [RumAttributes.ExceptionStacktrace]: RumLimits.MaxStackChars };

/** Only the allowlisted attributes, text values capped. */
function allowlisted(attributes: Attributes): Attributes {
  const out: Attributes = {};
  for (const [key, value] of Object.entries(attributes)) {
    if (!allowed.has(key) || value === undefined) continue;
    out[key] = typeof value === 'string' ? value.slice(0, caps[key] ?? RumLimits.MaxValueChars) : value;
  }
  return out;
}

/**
 * A span as the Gateway accepts it: an HTTP call's URL becomes server address, route template and allowlisted query (the URL itself, the user
 * agent and every other instrumentation attribute are dropped), the status keeps its code only, events lose their attributes and links go.
 */
export function cleanSpan(span: ReadableSpan, queryAllowlist: readonly string[], propagates: (url: string) => boolean): ReadableSpan {
  const a = span.attributes;
  const http: Attributes = {};
  const raw = a['url.full'] ?? a['http.url'];
  if (typeof raw === 'string') {
    try {
      const url = new URL(raw);
      http[RumAttributes.ServerAddress] = url.hostname;
      http[RumAttributes.UrlTemplate] = normalizeRoute(url.pathname);
      http[RumAttributes.Query] = allowedQuery(url.search, queryAllowlist);
      http[RumAttributes.Propagated] = propagates(url.href);
    } catch { /* not a URL: nothing kept */ }
  }
  http[RumAttributes.HttpMethod] = a['http.request.method'] ?? a['http.method'];
  http[RumAttributes.Status] = a['http.response.status_code'] ?? a['http.status_code'];
  return Object.create(span, {
    attributes: { value: allowlisted({ ...a, ...http }) },
    status: { value: { code: span.status.code } },
    events: { value: span.events.map(e => ({ ...e, attributes: {} })) },
    links: { value: [] },
  });
}
