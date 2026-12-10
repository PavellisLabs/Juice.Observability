import { context, propagation, trace, TraceFlags, type Attributes, type TextMapPropagator } from '@opentelemetry/api';
import { W3CTraceContextPropagator } from '@opentelemetry/core';
import { registerInstrumentations } from '@opentelemetry/instrumentation';
import { DocumentLoadInstrumentation } from '@opentelemetry/instrumentation-document-load';
import { FetchInstrumentation } from '@opentelemetry/instrumentation-fetch';
import { XMLHttpRequestInstrumentation } from '@opentelemetry/instrumentation-xml-http-request';
import { resourceFromAttributes } from '@opentelemetry/resources';
import { BatchLogRecordProcessor, LoggerProvider } from '@opentelemetry/sdk-logs';
import { BatchSpanProcessor, SamplingDecision, StackContextManager, TracerProvider } from '@opentelemetry/sdk-trace';
import { cleanSpan, RumAttributes, RumEvents } from './attributes.js';
import { Delivery } from './delivery.js';
import { watchErrors } from './errors/index.js';
import { normalizeOrigin } from './origin.js';
import { normalizeRoute } from './route.js';
import { newId, Sessions } from './session.js';
import { watchVitals } from './vitals/index.js';

export { RumAttributes, RumEvents, type RumErrorKind, type RumVitalName, type RumVitalRating } from './attributes.js';
export { normalizeOrigin } from './origin.js';
export { normalizeRoute } from './route.js';

export interface RumConfig {
  /** The Gateway, such as `https://rum.example.com`. */
  endpoint: string;
  /** The registration's app key (`jrk_…`): a public identifier, not a secret. */
  appKey: string;
  /** Share of sessions whose page views, vitals and API calls are sent, 0..1 (default 1). Errors are always sent. */
  sampleRate?: number;
  /** Origins besides the page's own that get `traceparent` (exact origins, no wildcards). */
  propagateTo?: string[];
  /** Query parameter names kept on API calls (their values normalized); every other one is dropped. */
  queryAllowlist?: string[];
  /** `pending`: nothing is stored or sent until `setConsent('granted')`. Default `granted`. */
  consent?: 'granted' | 'pending';
  /** The current route template (`/orders/:id`) from the app's router; the normalized path when it gives none. */
  route?: () => string | undefined;
}

export interface RumHandle {
  setConsent(state: 'granted' | 'denied'): void;
  /** A new page view in a single-page app, with its route template. */
  setRoute(template: string): void;
  shutdown(): Promise<void>;
}

const escape = (s: string) => s.replace(/[.*+?^${}()|[\]\\/]/g, '\\$&');

/** Starts browser monitoring: page views, web vitals, errors, page load and API calls, sent to the Gateway. */
export function init(config: RumConfig): RumHandle {
  const sampleRate = Math.min(Math.max(config.sampleRate ?? 1, 0), 1);
  const queryAllowlist = config.queryAllowlist ?? [];
  const origins = [location.origin];
  for (const raw of config.propagateTo ?? []) {
    const origin = normalizeOrigin(raw);
    if (origin) origins.push(origin);
    else console.warn(`@juice-js/observability-rum: propagateTo "${raw}" is not an exact origin; no trace context goes there`);
  }
  // Matched against the instrumentations' parsed URL, so "https://api.example.com" never matches "https://api.example.com.evil.com".
  const propagateTo = origins.map(o => new RegExp(`^${escape(o)}([/?#]|$)`));
  const propagates = (url: string) => propagateTo.some(p => p.test(url));

  const sessions = new Sessions(sampleRate, config.consent !== 'pending');
  let routeSet: string | undefined;
  let pageView = newId();
  const common = (): Attributes => ({
    [RumAttributes.Route]: normalizeRoute(config.route?.() ?? routeSet ?? location.pathname),
    [RumAttributes.Session]: sessions.current().id,
    [RumAttributes.PageView]: pageView,
  });

  // The SDK's own posts use fetch as it is before the instrumentations wrap it: never traced, never given traceparent.
  const endpoint = config.endpoint.replace(/\/+$/, '');
  const delivery = new Delivery(signal => `${endpoint}/v1/rum/${encodeURIComponent(config.appKey)}/${signal}`, globalThis.fetch.bind(globalThis),
    span => cleanSpan(span, queryAllowlist, propagates), config.consent === 'pending' ? 'pending' : 'granted');

  const resource = resourceFromAttributes({ 'network.effective_type': (navigator as { connection?: { effectiveType?: string } }).connection?.effectiveType ?? 'unknown' });
  const batch = { maxExportBatchSize: 100, disableAutoFlushOnDocumentHide: true };
  const tracerProvider = new TracerProvider({
    resource,
    // Per session: an unsampled session records no span, so its requests carry no trace context either.
    sampler: { shouldSample: () => ({ decision: sessions.current().sampled ? SamplingDecision.RECORD_AND_SAMPLED : SamplingDecision.NOT_RECORD }) },
    spanProcessors: [
      { onStart: span => span.setAttributes(common()), onEnd: () => {}, forceFlush: async () => {}, shutdown: async () => {} },
      new BatchSpanProcessor({ exporter: delivery.spans, ...batch }),
    ],
  });
  const loggerProvider = new LoggerProvider({ resource, processors: [new BatchLogRecordProcessor({ exporter: delivery.logs, ...batch })] });
  const tracer = tracerProvider.getTracer('@juice-js/observability-rum');
  const logger = loggerProvider.getLogger('@juice-js/observability-rum');

  // traceparent only for sampled spans: the instrumentations ask only for the allowed origins, this drops an unsampled context.
  const w3c = new W3CTraceContextPropagator();
  const sampledOnly: TextMapPropagator = {
    inject: (ctx, carrier, setter) => {
      if ((trace.getSpanContext(ctx)?.traceFlags ?? 0) & TraceFlags.SAMPLED) w3c.inject(ctx, carrier, setter);
    },
    extract: ctx => ctx,
    fields: () => w3c.fields(),
  };
  context.setGlobalContextManager(new StackContextManager().enable());
  propagation.setGlobalPropagator(sampledOnly);
  const unregister = registerInstrumentations({
    tracerProvider,
    instrumentations: [
      new DocumentLoadInstrumentation(),
      new FetchInstrumentation({ propagateTraceHeaderCorsUrls: propagateTo }),
      new XMLHttpRequestInstrumentation({ propagateTraceHeaderCorsUrls: propagateTo }),
    ],
  });

  let stopped = false;
  const event = (eventName: string, attributes: Attributes) => {
    if (!stopped) logger.emit({ eventName, attributes: { ...common(), ...attributes } });
  };
  const viewed = () => tracer.startSpan('page_view').end();
  const stopErrors = watchErrors(a => event(RumEvents.Error, a));
  // Registered before the flush listeners below, so the final INP and CLS go out with the flush when the page is hidden.
  watchVitals(a => sessions.current().sampled && event(RumEvents.WebVital, a));
  const flush = () => Promise.all([tracerProvider.forceFlush(), loggerProvider.forceFlush()]).then(() => {});
  const onHidden = () => document.visibilityState === 'hidden' && void flush();
  const onPageHide = () => { delivery.beacon = true; void flush(); };
  const onPageShow = () => { delivery.beacon = false; };
  document.addEventListener('visibilitychange', onHidden);
  addEventListener('pagehide', onPageHide);
  addEventListener('pageshow', onPageShow);
  viewed();

  const stop = async () => {
    if (stopped) return;
    stopped = true;
    stopErrors();
    document.removeEventListener('visibilitychange', onHidden);
    removeEventListener('pagehide', onPageHide);
    removeEventListener('pageshow', onPageShow);
    unregister();
    propagation.disable();
    context.disable();
    await Promise.all([tracerProvider.shutdown(), loggerProvider.shutdown()]);
  };

  return {
    setConsent(state) {
      if (state === 'granted') {
        if (delivery.consent !== 'pending') return;
        sessions.allowStorage();
        delivery.grant();
      } else {
        delivery.deny();
        void stop();
      }
    },
    setRoute(template) {
      if (stopped) return;
      routeSet = template;
      pageView = newId();
      viewed();
    },
    shutdown: stop,
  };
}
