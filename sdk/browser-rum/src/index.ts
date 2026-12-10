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
  /** `pending`: nothing is stored or sent, and no trace context added, until `setConsent('granted')`. Default `granted`. */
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
/** Errors sent per page view; a message already sent in it is not sent again. */
const maxErrorsPerPageView = 100;
let live = false;

/** Starts browser monitoring: page views, web vitals, errors, page load and API calls, sent to the Gateway. One at a time per page. */
export function init(config: RumConfig): RumHandle {
  if (live) throw new Error('@juice-js/observability-rum: init() is already running on this page; call shutdown() first');
  live = true;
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
  let errorsSent = new Set<string>();
  const common = (): Attributes => ({
    [RumAttributes.Route]: normalizeRoute(config.route?.() ?? routeSet ?? location.pathname),
    [RumAttributes.Session]: sessions.current().id,
    [RumAttributes.PageView]: pageView,
  });

  // The SDK's own posts use fetch as it is before the instrumentations wrap it, and the instrumentations ignore the endpoint too:
  // never traced, never given traceparent.
  const endpoint = config.endpoint.replace(/\/+$/, '');
  const delivery = new Delivery(signal => `${endpoint}/v1/rum/${encodeURIComponent(config.appKey)}/${signal}`, globalThis.fetch.bind(globalThis),
    span => cleanSpan(span, queryAllowlist, propagates), config.consent === 'pending' ? 'pending' : 'granted');
  // The RUM path only: a Gateway at the page's own origin must not hide the page's API calls.
  const ignoreUrls = [new RegExp(`^${escape(endpoint)}/v1/rum/`)];

  const resource = resourceFromAttributes({ 'network.effective_type': (navigator as { connection?: { effectiveType?: string } }).connection?.effectiveType ?? 'unknown' });
  // Every second, not the trace default of 5: a tab closed without pagehide loses one second, not five.
  const batch = { maxExportBatchSize: 100, scheduledDelayMillis: 1000, disableAutoFlushOnDocumentHide: true };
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
  // A page that set up OpenTelemetry itself keeps its globals: then the SDK traces no API call (its propagator can't vouch for the host's).
  const globals = context.setGlobalContextManager(new StackContextManager().enable())
    && (propagation.setGlobalPropagator(sampledOnly) || (context.disable(), false));
  if (!globals) console.warn('@juice-js/observability-rum: the page already has an OpenTelemetry context manager or propagator; API calls are not traced');

  const unregisterDocumentLoad = registerInstrumentations({ tracerProvider, instrumentations: [new DocumentLoadInstrumentation()] });
  let unregisterApi: (() => void) | undefined;
  // API calls (and their traceparent) only once consent is given.
  const traceApiCalls = () => {
    if (!globals || unregisterApi) return;
    unregisterApi = registerInstrumentations({
      tracerProvider,
      instrumentations: [
        new FetchInstrumentation({ propagateTraceHeaderCorsUrls: propagateTo, ignoreUrls }),
        new XMLHttpRequestInstrumentation({ propagateTraceHeaderCorsUrls: propagateTo, ignoreUrls }),
      ],
    });
  };
  if (delivery.consent === 'granted') traceApiCalls();

  let stopped = false;
  const event = (eventName: string, attributes: Attributes) => {
    if (!stopped) logger.emit({ eventName, attributes: { ...common(), ...attributes } });
  };
  const viewed = () => tracer.startSpan('page_view').end();
  const stopErrors = watchErrors(a => {
    const message = String(a[RumAttributes.ExceptionMessage]);
    if (errorsSent.size >= maxErrorsPerPageView || errorsSent.has(message)) return;
    errorsSent.add(message);
    event(RumEvents.Error, a);
  });
  // Registered before the flush listeners below, so the final INP and CLS go out with the flush when the page is hidden.
  watchVitals(a => sessions.current().sampled && event(RumEvents.WebVital, a));
  const flush = () => void Promise.all([tracerProvider.forceFlush(), loggerProvider.forceFlush()]);
  const onHidden = () => document.visibilityState === 'hidden' && flush();
  document.addEventListener('visibilitychange', onHidden);
  addEventListener('pagehide', flush);
  viewed();
  // The first page view goes out at once, not on the 1 s batch: Edge drops a pagehide keepalive post to an origin the page never reached.
  flush();

  const stop = async () => {
    if (stopped) return;
    stopped = true;
    live = false;
    stopErrors();
    document.removeEventListener('visibilitychange', onHidden);
    removeEventListener('pagehide', flush);
    unregisterDocumentLoad();
    unregisterApi?.();
    if (globals) {
      propagation.disable();
      context.disable();
    }
    await Promise.all([tracerProvider.shutdown(), loggerProvider.shutdown()]);
  };

  return {
    setConsent(state) {
      if (state === 'granted') {
        if (delivery.consent !== 'pending' || stopped) return;
        sessions.allowStorage();
        delivery.grant();
        traceApiCalls();
      } else {
        delivery.deny();
        sessions.forget();
        void stop();
      }
    },
    setRoute(template) {
      if (stopped) return;
      routeSet = template;
      pageView = newId();
      errorsSent = new Set();
      viewed();
    },
    shutdown: stop,
  };
}
