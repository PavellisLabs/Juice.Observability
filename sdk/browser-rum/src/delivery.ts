import { ExportResultCode, type ExportResult } from '@opentelemetry/core';
import { JsonLogsSerializer, JsonTraceSerializer } from '@opentelemetry/otlp-transformer';
import type { LogRecordExporter, ReadableLogRecord } from '@opentelemetry/sdk-logs';
import type { ReadableSpan, SpanExporter } from '@opentelemetry/sdk-trace';
import { RumLimits } from './attributes.js';

export type Consent = 'granted' | 'pending' | 'denied';
type Signal = 'traces' | 'logs';
type Item = ReadableSpan | ReadableLogRecord;

/** Items held while consent is pending; more are dropped. */
const maxHeld = 100;
/** Bytes of keepalive bodies a page may have in flight at once (Fetch standard). */
const keepaliveQuota = 65536;

/**
 * Sends OTLP/HTTP JSON to the Gateway with `fetch`: keepalive (it outlives the page), no credentials, and text/plain so the request is
 * CORS-simple (no preflight). Nothing leaves while consent is pending (at most 100 items wait in memory), and nothing ever after a denial.
 */
export class Delivery {
  private held: [Signal, Item][] = [];
  private inFlight = 0;

  constructor(private readonly url: (signal: Signal) => string, private readonly fetch: typeof globalThis.fetch,
    private readonly cleanSpan: (span: ReadableSpan) => ReadableSpan, public consent: Consent) {}

  readonly spans: SpanExporter = { export: (items, done) => this.take('traces', items, done), shutdown: async () => {} };
  readonly logs: LogRecordExporter = { export: (items, done) => this.take('logs', items, done), forceFlush: async () => {}, shutdown: async () => {} };

  grant(): void {
    if (this.consent !== 'pending') return;
    this.consent = 'granted';
    for (const signal of ['traces', 'logs'] as const) {
      const items = this.held.filter(([s]) => s === signal).map(([, item]) => item);
      if (items.length) this.send(signal, items);
    }
    this.held = [];
  }

  deny(): void {
    this.consent = 'denied';
    this.held = [];
  }

  private take(signal: Signal, items: Item[], done: (result: ExportResult) => void): void {
    if (this.consent === 'granted') this.send(signal, items);
    else if (this.consent === 'pending') this.held.push(...items.slice(0, maxHeld - this.held.length).map(i => [signal, i] as [Signal, Item]));
    done({ code: ExportResultCode.SUCCESS });
  }

  private send(signal: Signal, items: Item[]): void {
    const body = signal === 'traces'
      ? JsonTraceSerializer.serializeRequest((items as ReadableSpan[]).map(this.cleanSpan))
      : JsonLogsSerializer.serializeRequest(items as ReadableLogRecord[]);
    if (!body) return;
    // The Gateway refuses a body over its limit: halve the batch until each part fits.
    if (body.length > RumLimits.MaxBodyBytes) {
      if (items.length > 1) {
        const half = Math.ceil(items.length / 2);
        this.send(signal, items.slice(0, half));
        this.send(signal, items.slice(half));
      }
      return;
    }
    // The browser refuses a keepalive request once the page's keepalive bodies in flight pass 64 KiB together: past that, a plain request.
    const keepalive = this.inFlight + body.length <= keepaliveQuota;
    if (keepalive) this.inFlight += body.length;
    this.fetch(this.url(signal), { method: 'POST', body: body as BodyInit, keepalive, credentials: 'omit', headers: { 'Content-Type': 'text/plain' } })
      .catch(() => { /* lost: the Gateway neither buffers nor retries, and neither does the page */ })
      .finally(() => { if (keepalive) this.inFlight -= body.length; });
  }
}
