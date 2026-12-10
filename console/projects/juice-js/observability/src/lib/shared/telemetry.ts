import { CopyId } from './copy-id';
import { LinkPipe } from '../core/options';
import { JuiceOption, JuiceSelect, JuiceField, JuiceButton, JuiceProgress, JuiceSpinner, JuiceTable, JuiceTableScroll } from '@juice-js/ui';
import { JuiceGrid } from '@juice-js/layout';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, linkedSignal, signal } from '@angular/core';
import { apiResource } from './resource';
import { LiveRefresh, newOnTicks } from './live';
import { NewRows } from './new-rows';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { ApiService, Query } from '../core/api.service';
import { ContextService, MAX_SEARCH_MS } from '../core/context.service';
import { DurationPipe, TimeText, formatTime, formatUnit, humanise, PluralPipe } from './format';
import { cursorList } from './paging';
import { LoadError } from './load-error';
import { LogBody } from './log-body';
import { Chart, ChartMarker, bandFor, markerGlyph, withGaps } from './ui';
import { BaselineBand, Span, TraceSummary } from '../core/models';
import { map } from 'rxjs';

/** Shows a request's failure as a short line instead of a broken page. */
export function problemText(error: unknown): string {
  const e = error as { status?: number; error?: { title?: string; detail?: string } } | undefined;
  if (!e) return '';
  if (e.status === 0) return 'The Pavellis Observability API cannot be reached.';
  const text = [e.error?.title, e.error?.detail].filter(Boolean).join(': ');
  // The API words its own refusals ("Busy, try again"); a bare one is a proxy's or a down service's, and only a 429 is about load (#210).
  return text || bareStatusText(e.status);
}

/**
 * The reason shown in a "Couldn't load …" block: the problem's `title` only. Its `detail` may carry server internals, so it isn't shown for
 * a failed read (forms and actions still show it through {@link problemText}, where the detail is the validation message the user needs).
 */
export function loadErrorText(error: unknown): string {
  const e = error as { status?: number; error?: { title?: string } } | undefined;
  if (!e) return '';
  if (e.status === 0) return 'The Pavellis Observability API cannot be reached.';
  return e.error?.title || bareStatusText(e.status);
}

/** A path or address is cut here when shown as a span's target. */
export const TargetMax = 200;

/** The request path of a span named after a route template (`GET {controller}/{action}`), which doesn't say which page it was. */
export function requestPath(name: string, path: string | null | undefined): string | null {
  if (!path || !/\{.*\}/.test(name)) return null;
  return path.length > TargetMax ? path.slice(0, TargetMax) + '…' : path;
}

/** How a span or trace is named to a reader: a route-template name becomes its method and request path (`GET /orders/42`); any other name is kept. */
export function readableName(name: string, path: string | null | undefined): string {
  const p = requestPath(name, path);
  if (!p) return name;
  const method = name.split(' ', 1)[0];
  return /^[A-Z]+$/.test(method) ? `${method} ${p}` : p;
}

/** An HTTP status's badge class (#263): 2xx healthy, 3xx plain, 4xx degraded, 5xx unhealthy. */
export function httpStatusClass(code: string | number): string {
  return ({ '2': 'jc-health-healthy', '4': 'jc-health-degraded', '5': 'jc-health-unhealthy' } as Record<string, string>)[String(code)[0]] ?? '';
}

/** A server or client span's HTTP status, or its gRPC one, as a short chip (#263); null for any other span. */
export function spanStatusCode(span: Span): { text: string; cls: string } | null {
  if (span.kind !== 'Server' && span.kind !== 'Client') return null;
  // The key before semantic conventions 1.23 too: older instrumentations still send it.
  const http = span.attributes['http.response.status_code'] || span.attributes['http.status_code'];
  if (http) return { text: http, cls: httpStatusClass(http) };
  const grpc = span.attributes['rpc.grpc.status_code'];
  return grpc ? { text: `gRPC ${grpc}`, cls: grpc === '0' ? 'jc-health-healthy' : 'jc-health-degraded' } : null;
}

/** Where a redirect sent the client, when the span recorded its Location header (a string array, as the Collector stores it, or a string). */
export function redirectTarget(span: Span): string | null {
  let location = span.attributes['http.response.header.location'] ?? '';
  if (location.startsWith('[')) {
    try { location = String((JSON.parse(location) as unknown[])[0] ?? ''); } catch { /* shown as recorded */ }
  }
  return !location ? null : location.length > TargetMax ? location.slice(0, TargetMax) + '…' : location;
}

function bareStatusText(status: number | undefined): string {
  if (status === 429) return 'Busy, try again: the platform is answering as many queries as it allows.';
  if (status === 503) return 'Service unavailable: try again in a moment.';
  return `Request failed (${status}).`;
}

/**
 * A read in flight. With nothing on screen yet it is the spinner, centred over the area without taking room; a refresh above
 * what is already shown keeps the thin bar. A telemetry read (one given its request) also says, after 5 s, that the store is slow,
 * so a slow or unreachable store isn't silent for the query's whole time limit (#211); nothing is said before then.
 */
@Component({
  selector: 'jc-loading',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceProgress, JuiceSpinner],
  template: `@if (refresh()) { <juice-progress class="jc-loading-bar" label="Loading" /> }
    @else { <div class="jc-loading-area"><juice-spinner variant="brand" label="Loading" /></div> }
    @if (request() !== undefined) {
      <p class="jc-muted jc-small jc-loading-status" role="status" data-testid="loading-status">@if (slow()) { Still working: the telemetry store is slow to answer. }</p>
    }`,
})
export class Loading {
  /** The telemetry request in flight: a new one, while still loading, starts the 5 s again. */
  readonly request = input<unknown>();
  /** Something is already on screen, so this is a refresh: the bar, not the spinner. */
  readonly refresh = input(false);
  protected readonly slow = signal(false);
  constructor() {
    effect(onCleanup => {
      this.request();
      this.slow.set(false);
      const timer = setTimeout(() => this.slow.set(true), 5000);
      onCleanup(() => clearTimeout(timer));
    });
  }
}

/**
 * Traces matching a query in the current context, newest first (Console requirements §5): enough per row to pick a
 * useful one, and one click to its waterfall.
 */
@Component({
  selector: 'jc-trace-table',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PluralPipe, JuiceButton, JuiceTable, JuiceTableScroll, LinkPipe, RouterLink, TimeText, DurationPipe, LoadError, Loading, CopyId, NewRows],
  template: `
    @if (traces.first.isLoading()) { <jc-loading [request]="request()" [refresh]="traces.first.hasValue()" /> }
    @if (traces.first.error()) { <jc-load-error what="traces" [detail]="error()" (retry)="traces.first.reload()" /> }
    @if (traces.first.hasValue()) {
      @if (rows().length === 0) { <p class="jc-muted">No traces match in this window.</p> }
      @else {
        @if (live?.on()) { <jc-new-rows [count]="fresh()" [cap]="limit()" [noun]="['trace', 'traces']" testid="traces-new" (show)="traces.first.reload()" /> }
        <juice-table-scroll label="Traces"><table juiceTable class="jc-table">
          <thead><tr><th>Start</th><th>Root operation</th><th>Duration</th><th juiceNum>Spans</th><th>HTTP</th><th>Status</th><th>Instance</th></tr></thead>
          <tbody>
            @for (t of rows(); track t.traceId) {
              <tr>
                <td class="jc-nowrap"><jc-time [at]="t.startedAt" precision="millisecond" /></td>
                <td><a [routerLink]="['traces', t.traceId] | jcLink" [queryParams]="ctx.keep()">{{ t.rootService }} · {{ name(t) }}</a>
                  <jc-copy-id [value]="t.traceId" what="trace ID" />
                  @if (path(t)) { <div class="jc-muted jc-small">{{ t.rootOperation }}</div> }
                  @if (t.services.length > 1) { <div class="jc-muted jc-small">{{ t.services.join(' → ') }}</div> }</td>
                <td class="jc-nowrap"><span class="jc-bar" [style.width.px]="barWidth(t.durationMs)"></span>{{ t.durationMs | duration }}</td>
                <td juiceNum>{{ t.spanCount }}</td>
                <td>@if (t.rootStatusCode; as code) { <span class="jc-badge" [class]="statusClass(code)">{{ code }}</span> }</td>
                <td>@if (t.errorCount > 0) { <span class="jc-badge jc-health-unhealthy">{{ t.errorCount }} {{ t.errorCount | jcPlural: 'error' }}</span> }
                    @else { <span class="jc-badge jc-health-healthy">ok</span> }</td>
                <td class="jc-muted jc-small">{{ t.rootInstance ?? t.rootHost ?? '—' }}</td>
              </tr>
            }
          </tbody>
        </table></juice-table-scroll>
        <div class="jc-more">
          <span class="jc-muted">{{ rows().length }} {{ rows().length | jcPlural: 'trace' }}{{ traces.hasMore() ? ', newest first' : '' }}</span>
          @if (traces.hasMore()) {
            <button juiceButton variant="ghost" (click)="traces.more()" [disabled]="traces.loadingMore()">{{ traces.loadingMore() ? 'Loading…' : 'Older traces' }}</button>
          }
          @if (traces.moreError()) { <span class="jc-error">{{ moreError() }}</span> }
        </div>
      }
    }`,
})
export class TraceTable {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  readonly query = input<Query>({});
  readonly limit = input(50);

  /** "Older traces" appends the next page of the same search, over the same window. */
  protected readonly request = computed(() => ({ query: this.query(), env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute(), limit: this.limit() }));
  private readonly search = (p: ReturnType<typeof this.request>) => ({ environment: p.env, ...this.ctx.window(MAX_SEARCH_MS), limit: p.limit, ...p.query });
  protected readonly traces = cursorList(() => this.request(), this.search, q => this.api.traces(q));
  protected readonly rows = this.traces.items;
  protected readonly live = inject(LiveRefresh, { optional: true });
  /** On a live page, the newer traces the search finds now: offered, not slid in under the reader. */
  protected readonly fresh = newOnTicks(this.live, this.rows, t => t.startedAt,
    () => this.api.traces(this.search(this.request())).pipe(map(p => p.items)), () => this.traces.first.reload());
  protected readonly path = (t: TraceSummary) => requestPath(t.rootOperation, t.rootPath);
  protected readonly name = (t: TraceSummary) => readableName(t.rootOperation, t.rootPath);
  protected readonly statusClass = httpStatusClass;
  protected readonly longest = computed(() => Math.max(1, ...this.rows().map(t => t.durationMs)));
  /** Pixels, not a percentage: an auto-sized cell ignores a percentage width, so a full bar pushed the time into the next column. */
  protected barWidth(ms: number) { return Math.max(2, 80 * ms / this.longest()); }
  protected readonly error = computed(() => loadErrorText(this.traces.first.error()));
  protected readonly moreError = computed(() => problemText(this.traces.moreError()));
}

/**
 * Log records for a query in the current context (Console requirements §7): each with its trace and span, when the
 * record carries them.
 */
@Component({
  selector: 'jc-log-table',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PluralPipe, JuiceButton, JuiceTable, LinkPipe, RouterLink, TimeText, LoadError, LogBody, Loading, NewRows],
  template: `
    @if (logs.first.isLoading()) { <jc-loading [request]="request()" [refresh]="logs.first.hasValue()" /> }
    @if (logs.first.error()) { <jc-load-error what="logs" [detail]="error()" (retry)="logs.first.reload()" /> }
    @if (logs.first.hasValue()) {
      @if (rows().length === 0) { <p class="jc-muted">No log records match in this window.</p> }
      @else {
        @if (live?.on()) { <jc-new-rows [count]="fresh()" [cap]="200" [noun]="['record', 'records']" testid="logs-new" (show)="logs.first.reload()" /> }
        <div class="jc-logs-wrap"><table juiceTable class="jc-table jc-logs">
          <thead><tr><th>Time</th><th>Severity</th>@if (!compact()) { <th>Service</th> }<th>Message</th>@if (!compact()) { <th>Trace</th> }</tr></thead>
          <tbody>
            @for (l of rows(); track $index) {
              <tr>
                <td class="jc-nowrap"><jc-time [at]="l.timestamp" precision="millisecond" /></td>
                <td><span class="jc-badge" [class]="severityClass(l.severityNumber)" [attr.title]="l.severity || null">{{ severityName(l.severityNumber, l.severity) }}</span></td>
                @if (!compact()) { <td class="jc-nowrap">{{ l.service }}@if (l.instance) {<div class="jc-muted jc-small">{{ l.instance }}</div>}</td> }
                <td><jc-log-body [body]="l.body" [truncated]="l.bodyTruncated" [attributes]="l.attributes" /></td>
                @if (!compact()) { <td class="jc-nowrap">
                  @if (l.traceId && l.sampled === false) {
                    <a class="jc-muted" [routerLink]="['logs'] | jcLink" [queryParams]="{ ...ctx.around(l.timestamp, 0, hour), trace: l.traceId }" data-testid="log-not-sampled"
                      title="The app's sampler dropped this request, so it has no trace. Its logs are kept: this shows them.">Not sampled</a>
                  } @else if (l.traceId) {
                    <a class="jc-target" [routerLink]="['traces', l.traceId] | jcLink" [queryParams]="{ ...ctx.around(l.timestamp, 0, hour), span: l.spanId }">{{ l.spanId ? 'span' : 'trace' }} ↗</a>
                  } @else { <span class="jc-muted">—</span> }
                </td> }
              </tr>
            }
          </tbody>
        </table></div>
        <div class="jc-more">
          <span class="jc-muted">{{ rows().length }} {{ rows().length | jcPlural: 'record' }}{{ logs.hasMore() ? ', newest first' : '' }}</span>
          @if (logs.hasMore()) {
            <button juiceButton variant="ghost" (click)="logs.more()" [disabled]="logs.loadingMore()">{{ logs.loadingMore() ? 'Loading…' : 'Older logs' }}</button>
          }
          @if (logs.moreError()) { <span class="jc-error">{{ moreError() }}</span> }
        </div>
      }
    }`,
})
export class LogTable {
  protected readonly ctx = inject(ContextService);
  /** Links from a line carry an hour either side of it: a trace found only by its logs (not sampled) is looked for there. */
  protected readonly hour = 3_600_000;
  private readonly api = inject(ApiService);
  readonly query = input<Query>({});
  /** Inside a span: its service and trace are already on screen, so only time, severity and message. */
  readonly compact = input(false);

  /** "Older logs" appends the next page of the same search, over the same window. */
  protected readonly request = computed(() => ({ query: this.query(), env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() }));
  private readonly search = (p: ReturnType<typeof this.request>) => ({ environment: p.env, ...this.ctx.window(MAX_SEARCH_MS), limit: 200, ...p.query });
  protected readonly logs = cursorList(() => this.request(), this.search, q => this.api.logs(q));
  protected readonly rows = this.logs.items;
  protected readonly live = inject(LiveRefresh, { optional: true });
  /** On a live page, the newer records the search finds now: offered, not slid in under the reader. */
  protected readonly fresh = newOnTicks(this.live, this.rows, l => l.timestamp,
    () => this.api.logs(this.search(this.request())).pipe(map(p => p.items)), () => this.logs.first.reload());
  protected readonly error = computed(() => loadErrorText(this.logs.first.error()));
  protected readonly moreError = computed(() => problemText(this.logs.moreError()));

  severityClass(n: number) { return logSeverityClass(n); }
  severityName(n: number, text: string) { return logSeverityName(n, text); }
}

/**
 * The metrics reported for a scope (service, instance or host) and a chart of the one selected (Console requirements
 * §7): a counter as a rate, a gauge or histogram as an average.
 */
@Component({
  selector: 'jc-metric-explorer',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceOption, JuiceSelect, JuiceField, FormsModule, Chart, LoadError, Loading],
  template: `
    @if (metrics.isLoading()) { <jc-loading [request]="request()" [refresh]="metrics.hasValue()" /> }
    @if (metrics.error()) { <jc-load-error what="metrics" [detail]="metricsError()" (retry)="metrics.reload()" /> }
    @if (metrics.hasValue()) {
      @if (names().length === 0) { <p class="jc-muted">No metrics reported in this window.</p> }
      @else {
        <juice-field class="jc-field-wide" label="Metric">
          <juice-select [value]="selected()" (valueChange)="selected.set($any($event))">
            @for (m of names(); track m.name) { <juice-option [value]="m.name">{{ m.name }} <span class="jc-muted">({{ m.type }}{{ unit(m.unit) ? ', ' + unit(m.unit) : '' }})</span></juice-option> }
          </juice-select>
        </juice-field>
        @if (series.value(); as s) {
          <jc-chart [title]="title()" [series]="[{ name: s.name, points: points() }]" />
        }
      }
    }`,
})
export class MetricExplorer {
  private readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly live = inject(LiveRefresh, { optional: true });
  readonly scope = input<Query>({});
  readonly initial = input<string | null>(null);

  protected readonly request = computed(() => ({ scope: this.scope(), env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() }));
  protected readonly metrics = apiResource({
    params: () => this.request(),
    stream: ({ params }) => this.api.metrics({ environment: params.env, ...this.ctx.window(), ...params.scope }),
  });
  protected readonly names = computed(() => this.metrics.value()?.items ?? []);
  protected readonly selected = linkedSignal(() => {
    const names = this.names();
    // The app's own metrics first: host and runtime metrics say less about a service, and sort before most names.
    return names.find(m => m.name === this.initial())?.name
      ?? names.find(m => !/^(dotnet|process|system)./.test(m.name))?.name ?? names[0]?.name ?? null;
  });
  protected readonly series = apiResource({
    // Idle until a metric is chosen.
    params: () => this.selected() ? { name: this.selected()!, scope: this.scope(), env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() } : undefined,
    stream: ({ params }) => {
      this.window = this.ctx.window();
      return this.api.series({ name: params.name, environment: params.env, ...this.window, ...params.scope });
    },
    live: this.live,
  });
  private window = { from: '', to: '' };
  protected readonly points = computed(() => {
    const s = this.series.value();
    return s ? withGaps(s.points, this.window.from, this.window.to, s.stepSeconds) : [];
  });
  protected readonly title = computed(() => {
    const s = this.series.value();
    if (!s) return '';
    const what = s.aggregation === 'rate' ? 'rate per second' : 'average';
    const unit = formatUnit(s.unit);
    return `${s.name} — ${what}${unit ? ` (${unit}${s.aggregation === 'rate' ? '/s' : ''})` : ''}`;
  });
  protected readonly unit = formatUnit;
  protected readonly metricsError = computed(() => loadErrorText(this.metrics.error()));
}

/**
 * One resource metric of one instance around a moment, for the trace page. A counter reads as a rate. The window is
 * fixed by the trace, not the context bar's range.
 */
@Component({
  selector: 'jc-instance-metric',
  host: { '[attr.title]': 'null' },
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Chart],
  template: `<jc-chart [title]="title()" [series]="[{ name: name(), points: points() }]" [format]="format()" [marks]="marks()" />`,
})
export class InstanceMetric {
  private readonly api = inject(ApiService);
  readonly title = input.required<string>();
  readonly name = input.required<string>();
  readonly instanceId = input.required<string>();
  readonly from = input.required<string>();
  readonly to = input.required<string>();
  readonly marks = input<string[]>([]);
  readonly format = input<(v: number) => string>(v => String(Math.round(v * 100) / 100));
  /** Reads the metric as a level, even if the host reports it as a counter. */
  readonly level = input(false);

  private readonly series = apiResource({
    params: () => ({ name: this.name(), instanceId: this.instanceId(), from: this.from(), to: this.to(), ...(this.level() ? { level: true } : {}) }),
    stream: ({ params }) => this.api.series(params),
  });
  protected readonly points = computed(() => {
    const s = this.series.value();
    return s ? withGaps(s.points, this.from(), this.to(), s.stepSeconds) : [];
  });
}

/** Requests, error rate and p95 of a service (or one operation) over the window. */
@Component({
  selector: 'jc-service-stats',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceGrid, Chart, Loading],
  template: `
    @if (stats.isLoading()) { <jc-loading [request]="request()" [refresh]="stats.hasValue()" /> }
    @if (!stats.error()) {
      <!-- loading, the frames keep the charts' height: the content below doesn't move when the figures arrive -->
      <juice-grid min="18.75rem">
        <jc-chart [title]="rates().length > 1 ? 'Requests and messages per second' : rates()[0].title" [series]="rates()" [loading]="!stats.hasValue()"
          [band]="bandFor('ThroughputAbsent')" [markers]="changes()" [highlight]="lit()" />
        <jc-chart title="Error rate" [series]="[{ name: 'errors', points: pick('errorRate') }]" [format]="percent" [loading]="!stats.hasValue()"
          [band]="bandFor('ErrorRate')" [markers]="changes()" [highlight]="lit()" />
        <jc-chart title="p95 latency" [series]="[{ name: 'p95', points: pick('p95Ms') }]" [format]="ms" [loading]="!stats.hasValue()"
          [band]="bandFor('LatencyP95')" [markers]="changes()" [highlight]="lit()" />
      </juice-grid>
      @if (changes().length) {
        <details class="jc-changes" data-testid="chart-changes">
          <summary>Changes in this window ({{ changes().length }})</summary>
          <ul>@for (c of changes(); track c.at + c.label) { <li (mouseenter)="lit.set(c.at)" (mouseleave)="lit.set(null)"><span aria-hidden="true">{{ glyph(c.kind) }}</span> {{ c.time }} · {{ c.kindText }}: {{ c.label }}</li> }</ul>
        </details>
      }
    }`,
})
export class ServiceStatsCharts {
  private readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly live = inject(LiveRefresh, { optional: true });
  readonly query = input.required<Query>();
  /** A background operation's count is runs (polls, jobs, SQL), not requests. */
  readonly runs = input(false);
  private window = { from: '', to: '' };
  protected readonly percent = (v: number) => `${Math.round(v * 1000) / 10} %`;
  protected readonly ms = (v: number) => `${Math.round(v)} ms`;

  protected readonly request = computed(() => ({ query: this.query(), env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() }));
  protected readonly stats = apiResource({
    params: () => this.request(),
    stream: ({ params }) => {
      this.window = this.ctx.window();
      return this.api.serviceStats({ environment: params.env, ...this.window, ...params.query });
    },
    live: this.live,
  });
  /** The normal ranges baseline rules learned for the whole service in the chosen environment (none for one operation, or all environments). */
  private readonly baselines = apiResource({
    params: () => {
      const q = this.query();
      return q['serviceId'] && !q['operation'] && this.ctx.environment()
        ? { serviceId: q['serviceId'], environment: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() } : undefined;
    },
    stream: ({ params }) => this.api.baselines({ serviceId: params.serviceId, environment: params.environment, ...this.ctx.window() }).pipe(map(r => r.items)),
  });
  /** The service's changes in the window, newest last, for the charts' markers and the list under them. */
  private readonly timeline = apiResource({
    params: () => (this.query()['serviceId'] ? { serviceId: this.query()['serviceId'], env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() } : undefined),
    stream: ({ params }) => this.api.timeline({ serviceId: params.serviceId, environment: params.env, ...this.ctx.window() }),
    live: this.live,
  });
  protected readonly changes = computed(() => (this.timeline.value()?.entries ?? [])
    .filter(e => e.type === 'change')
    .map(e => ({ at: e.at, kind: e.state ?? 'Other', label: e.title, time: formatTime(e.at, 'minute'), kindText: humanise(e.state ?? 'Other') }) satisfies ChartMarker & Record<string, string>)
    .sort((a, b) => Date.parse(a.at) - Date.parse(b.at)));
  protected readonly glyph = markerGlyph;
  /** The change whose row is under the pointer: its line thickens on every chart. */
  protected readonly lit = signal<string | null>(null);

  bandFor(template: string): BaselineBand | null { return bandFor(this.baselines.value(), template); }

  /** Requests and messages are separate lines; a service with only one of them shows only that one. */
  rates() {
    const points = this.stats.value()?.points ?? [];
    const requests = this.runs() ? { title: 'Runs per second', name: 'runs/s', points: this.pick('requestsPerSecond') }
      : { title: 'Requests per second', name: 'requests/s', points: this.pick('requestsPerSecond') };
    const messages = { title: 'Messages per second', name: 'messages/s', points: this.pick('messagesPerSecond') };
    if (!points.some(p => p.messagesPerSecond > 0)) return [requests];
    return points.some(p => p.requestsPerSecond > 0) ? [requests, messages] : [messages];
  }

  pick(field: 'requestsPerSecond' | 'messagesPerSecond' | 'errorRate' | 'p95Ms') {
    const s = this.stats.value();
    return s ? withGaps(s.points.map(p => ({ at: p.at, value: p[field] })), this.window.from, this.window.to, s.stepSeconds) : [];
  }
}


/**
 * A log record's severity in one form whatever sent it (#212): the OpenTelemetry range's name, as the Severity filter words it, so
 * pino's `error` and .NET's `Error` read alike. A record with no number (0) keeps the text it was sent with.
 */
export function logSeverityName(n: number, text: string): string {
  return n >= 1 && n <= 24 ? ['Trace', 'Debug', 'Info', 'Warn', 'Error', 'Fatal'][Math.floor((n - 1) / 4)] : text || '—';
}

/** The badge class of a log record's OpenTelemetry severity number: error and above red, warn amber, info green, the rest neutral. */
export function logSeverityClass(n: number): string {
  return n >= 17 ? 'jc-health-unhealthy' : n >= 13 ? 'jc-health-degraded' : n >= 9 ? 'jc-health-healthy' : 'jc-health-none';
}
