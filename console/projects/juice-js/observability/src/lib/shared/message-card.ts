import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ContextService } from '../core/context.service';
import { LinkPipe } from '../core/options';
import { Span } from '../core/models';
import { DurationPipe } from './format';

const MessageId = 'messaging.message.id';
const HalfDayMs = 12 * 3_600_000;

/** A span that sends, receives or handles a message: Consumer or Producer, or Juice's messaging and outbox spans. */
export function isMessagingSpan(s: Span): boolean {
  const component = s.attributes['juice.component'];
  return s.kind === 'Consumer' || s.kind === 'Producer' || component === 'messaging' || component === 'outbox';
}

const isJuiceProcess = (s: Span) => s.scope === 'Juice' && s.kind === 'Consumer';

/**
 * A transport's consumer span (RabbitMQ.Client's `deliver <rk>`) whose only child is the Juice process span of the same message: the same
 * processing twice. Mapped to that child; an errored one, or one with other children, is never folded.
 */
export function foldedTransports(spans: Span[]): Map<string, Span> {
  const children = new Map<string, Span[]>();
  for (const s of spans) if (s.parentSpanId) children.set(s.parentSpanId, [...(children.get(s.parentSpanId) ?? []), s]);
  const folded = new Map<string, Span>();
  for (const t of spans) {
    const id = t.attributes[MessageId], kids = children.get(t.spanId) ?? [];
    if (t.kind !== 'Consumer' || t.scope === 'Juice' || t.status === 'Error' || !id || kids.length !== 1) continue;
    if (isJuiceProcess(kids[0]) && kids[0].attributes[MessageId] === id) folded.set(t.spanId, kids[0]);
  }
  return folded;
}

/** Telemetry text is untrusted: an id goes into a search link only when it can't split the `attr` list or carry control characters. */
export function linkableId(id: string | undefined): id is string {
  // eslint-disable-next-line no-control-regex
  return !!id && id.length <= 256 && !id.includes(',') && !/[\u0000-\u001f\u007f]/.test(id);
}

/** What a messaging span's message was, how it was handled and how it ended; fields the span doesn't carry are left out. */
@Component({
  selector: 'jc-message-card',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterLink, LinkPipe, DurationPipe],
  template: `
    <section class="jc-message-card" data-testid="message-card" aria-labelledby="jc-message-card-title">
      <h3 id="jc-message-card-title">Message</h3>
      <dl class="jc-facts">
        @if (a()['juice.message_type']; as type) { <dt>Type</dt><dd>{{ type }}</dd> }
        @if (id(); as id) { <dt>Message ID</dt><dd>{{ id }}</dd> }
        @if (destination(); as d) { <dt>Destination</dt><dd>{{ d }}</dd> }
        @if (a()['juice.delivery.attempt']; as attempt) {
          <dt>Attempt</dt><dd data-testid="message-attempt">{{ attempt }}@if (a()['juice.delivery.redelivered'] === 'true') { · redelivered }</dd>
        }
        @if (handlers().length) {
          <dt>Handlers</dt>
          <dd><ul>
            @for (h of handlers(); track h.spanId) {
              <li data-testid="message-handler"><button type="button" class="jc-link-button" (click)="select.emit(h.spanId)">{{ h.name.slice(7) }}</button>
                <span class="jc-muted"> {{ h.status }} · {{ h.durationMs | duration }}</span></li>
            }
          </ul></dd>
        }
        <dt>Outcome</dt><dd data-testid="message-outcome">{{ outcome() }}</dd>
        @if (a()['juice.delivery.retry_count']; as retries) { <dt>Retries</dt><dd>{{ retries }}</dd> }
        <dt>Duration</dt><dd>{{ span().durationMs | duration }}</dd>
        @if (transport(); as t) {
          <dt>Received by</dt>
          <dd><button type="button" class="jc-link-button" data-testid="message-transport" (click)="select.emit(t.spanId)">{{ t.scope }} · {{ t.name }}</button></dd>
        }
        @if (processedBy(); as p) {
          <dt>Processed by</dt>
          <dd><button type="button" class="jc-link-button" data-testid="message-processed-by" (click)="select.emit(p.spanId)">{{ p.name }}</button></dd>
        }
        @if (a()['juice.correlation_id']; as c) {
          <dt>Correlation</dt>
          <dd>@if (linkable(c)) { <a [routerLink]="['traces'] | jcLink" [queryParams]="search('juice.correlation_id', c)" data-testid="message-correlation">{{ c }}</a> } @else { {{ c }} }</dd>
        }
        @if (causation(); as c) {
          <dt>Caused by</dt>
          <dd>@if (linkable(c)) { <a [routerLink]="['traces'] | jcLink" [queryParams]="search(messageId, c)" data-testid="message-causation">{{ c }}</a> } @else { {{ c }} }</dd>
        }
      </dl>
      @if (processing(); as id) {
        <a [routerLink]="['traces'] | jcLink" [queryParams]="search(messageId, id)" data-testid="message-processing">Processing trace</a>
      }
    </section>`,
})
export class MessageCard {
  readonly span = input.required<Span>();
  /** The trace's spans: the handlers, the `send` span and the transport are found among them. */
  readonly spans = input.required<Span[]>();
  readonly select = output<string>();

  private readonly ctx = inject(ContextService);
  protected readonly messageId = MessageId;
  protected readonly linkable = linkableId;
  protected readonly a = computed(() => this.span().attributes);
  protected readonly id = computed(() => this.a()[MessageId] ?? '');
  private readonly children = computed(() => this.spans().filter(s => s.parentSpanId === this.span().spanId));
  protected readonly handlers = computed(() => this.children().filter(s => s.name.startsWith('handle ')));
  protected readonly destination = computed(() => {
    const send = this.children().find(s => s.kind === 'Producer');
    return this.a()['messaging.destination.name'] ?? send?.attributes['messaging.destination.name'] ?? send?.name.replace(/^send /, '');
  });
  protected readonly outcome = computed(() => this.a()['juice.dispatch.result'] ?? this.a()['juice.delivery.outcome'] ?? this.span().status);
  protected readonly causation = computed(() => {
    const c = this.a()['juice.causation_id'];
    return c && c !== this.id() ? c : null;
  });
  /** The transport span folded into this process span (hidden in the waterfall), so it can still be opened. */
  protected readonly transport = computed(() => {
    const id = [...foldedTransports(this.spans())].find(([, process]) => process.spanId === this.span().spanId)?.[0];
    return this.spans().find(s => s.spanId === id) ?? null;
  });
  /** On a folded transport span (it has no waterfall row): its Juice process span, the way back to the waterfall. */
  protected readonly processedBy = computed(() => foldedTransports(this.spans()).get(this.span().spanId) ?? null);
  /** A transport's delivery whose Juice processing isn't in this trace: the processing's own trace, found by the message id. */
  protected readonly processing = computed(() => {
    const s = this.span();
    if (s.kind !== 'Consumer' || s.scope === 'Juice' || !linkableId(this.id())) return null;
    return this.children().some(c => isJuiceProcess(c) && c.attributes[MessageId] === this.id()) ? null : this.id();
  });

  /** A traces search on one attribute over the span's start ±12 h, no later than now. */
  protected search(key: string, value: string) {
    const start = new Date(this.span().startedAt).getTime();
    return this.ctx.keep({ attr: `${key}=${value}`, from: new Date(start - HalfDayMs).toISOString(), to: new Date(Math.min(Date.now(), start + HalfDayMs)).toISOString(), range: null });
  }
}
