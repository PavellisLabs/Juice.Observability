import { JuiceScrollRegion, JuiceSplitPanel, type JuiceSplitSizes } from '@juice-js/layout';
import { LinkPipe, ObservabilityLinks } from '../core/options';
import { OBSERVABILITY_ICON_PROVIDERS } from '../shared/icons';
import { JuiceIcon } from '@juice-js/icons';
import { JuiceIconButton, JuiceButton, JuiceTable, JuiceCard } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, afterRenderEffect, computed, effect, inject, input, signal, viewChild } from '@angular/core';
import { apiResource } from '../shared/resource';
import { Router, RouterLink } from '@angular/router';
import { ApiService } from '../core/api.service';
import { ContextService, MAX_SEARCH_MS } from '../core/context.service';
import { Span } from '../core/models';
import { DurationPipe, TimeText, formatDuration, plainTraceId, preciseTime, PluralPipe } from '../shared/format';
import { LoadError } from '../shared/load-error';
import { ContextBar, KeyValueTable } from '../shared/ui';
import { InstanceMetric, LogTable, TargetMax, loadErrorText, logSeverityClass, logSeverityName, readableName, redirectTarget, requestPath, spanStatusCode, Loading } from '../shared/telemetry';
import { LogBody } from '../shared/log-body';
import { TraceFindingsPanel } from '../shared/trace-findings';
import { MessageCard, foldedTransports, isMessagingSpan } from '../shared/message-card';

interface Row { span: Span; depth: number; children: number; offset: number; selfError: boolean; slowest: boolean; }

/** Where the separator above the spans remembers a size the user chose. */
const TOP_SPLIT_KEY = 'pavellis.observability.trace.vsplit';
const MaxUsageInstances = 8;
/** How many log records the inline Logs section reads: the first page of the Logs page's size. */
const LogsShown = 200;
/** Related logs: how far either side of the selected span. */
const RelatedMarginMs = 1000;
const UsageMarginMs = 2 * 60_000;

/**
 * .NET's built-in System.Runtime meter (.NET 9+). Counters arrive as a rate per second. The thread pool's queue length is
 * a level that .NET reports as a counter.
 */
const UsageMetrics = [
  { title: 'CPU', name: 'dotnet.process.cpu.time', level: false, format: (v: number) => `${Math.round(v * 100)} % of a core` },
  { title: 'Memory', name: 'dotnet.process.memory.working_set', level: false, format: (v: number) => `${Math.round(v / 1048576)} MiB` },
  { title: 'GC pause', name: 'dotnet.gc.pause.time', level: false, format: (v: number) => `${Math.round(v * 10000) / 10} ms/s` },
  { title: 'Thread pool queue', name: 'dotnet.thread_pool.queue.length', level: true, format: (v: number) => String(Math.round(v * 10) / 10) },
];

const HttpMethods = /^(GET|HEAD|POST|PUT|DELETE|PATCH|OPTIONS|CONNECT|TRACE)$/;

/** A span's name for a reader: a server span named after a route template shows its method and request path (`GET /orders/42`). */
export function spanName(span: Span): string {
  return span.kind === 'Server' ? readableName(span.name, span.attributes['url.path']) : span.name;
}

/** Where a client span named just `POST` went: the RPC service and method, else the URL's host and path (never its query or user info). A server span shown by its request path: its route template, the operation it is grouped under. */
export function spanTarget(span: Span): string | null {
  if (span.kind === 'Server') return requestPath(span.name, span.attributes['url.path']) ? span.name : null;
  if ((span.kind !== 'Client' && span.kind !== 'Producer') || !HttpMethods.test(span.name)) return null;
  const a = span.attributes;
  let target = [a['rpc.service'], a['rpc.method']].filter(Boolean).join('/');
  const url = a['url.full'] ?? a['http.url'];
  if (!target && url) {
    try { const u = new URL(url); if (/^https?:$/.test(u.protocol)) target = u.host + u.pathname; } catch { /* not a URL: the address below */ }
  }
  target ||= a['server.address'] ?? '';
  return target ? (target.length > TargetMax ? target.slice(0, TargetMax) + '…' : target) : null;
}

/** The failed span deepest in the tree (a span whose parent is missing is a root); the earliest started wins a tie. */
export function deepestFailed(spans: Span[]): Span | null {
  const byId = new Map(spans.map(s => [s.spanId, s]));
  const depth = (s: Span) => { let d = 0; for (let p = byId.get(s.parentSpanId ?? ''); p && d <= spans.length; p = byId.get(p.parentSpanId ?? '')) d++; return d; };
  let best: Span | null = null, bestDepth = -1;
  for (const s of spans) {
    if (s.status !== 'Error') continue;
    const d = depth(s);
    if (d > bestDepth || (d === bestDepth && preciseTime(s.startedAt) < preciseTime(best!.startedAt))) { best = s; bestDepth = d; }
  }
  return best;
}

/** Time ticks (% of the trace, label) at a round step, 1, 2 or 5 × 10ⁿ ms, about five of them; none so near the end that its label runs off (#455). */
export function roundTicks(total: number): { at: number; label: string }[] {
  const raw = total / 6, unit = 10 ** Math.floor(Math.log10(raw));
  const step = [1, 2, 5, 10].map(m => m * unit).find(s => s >= raw)!;
  // Zero in the unit of the other ticks; whole seconds without decimals.
  const label = (ms: number) => ms === 0 ? (step >= 1000 ? '0 s' : '0 ms') : formatDuration(ms).replace(/\.0+ s$/, ' s');
  if (!(step > 0)) return [{ at: 0, label: '0 ms' }];
  return Array.from({ length: Math.floor(total * 0.85 / step) + 1 }, (_, i) => ({ at: 100 * i * step / total, label: label(i * step) }));
}

/** Services as the request reaches them: the root's first, then by each one's earliest span (#455). */
export function requestOrder(services: string[], spans: Span[], root: string | undefined): string[] {
  const first = new Map<string, number>();
  for (const s of spans) first.set(s.service, Math.min(first.get(s.service) ?? Infinity, preciseTime(s.startedAt)));
  return [...services].sort((a, b) => Number(b === root) - Number(a === root) || first.get(a)! - first.get(b)!);
}

/** A stable colour per service, from a small palette that reads in both themes. */

/**
 * A trace as a waterfall (Console requirements §6): the span hierarchy with timing relative to the trace start, so
 * parallel calls show side by side; errors and the slowest spans marked; subtrees collapsible. The selected span is
 * in the URL (`span`), with its details, its logs, and links to its service, its dependency, and the metrics and logs
 * around it (§7).
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  // Fills the window; the waterfall and the span scroll on their own (styles.scss).
  // Side by side (above 900 px) a named scroll region: when findings, logs and usage leave the panes too little room, the page scrolls here (#342).
  host: { class: 'jc-fill-page', '[attr.role]': 'sideBySide() ? "region" : null', '[attr.aria-label]': 'sideBySide() ? "Trace details" : null', 'data-juice-scroll': 'y',
    '(wheel)': 'keepInView = null', '(pointerdown)': 'keepInView = null', '(keydown)': 'keepInView = null' },
  providers: OBSERVABILITY_ICON_PROVIDERS,
  imports: [PluralPipe, JuiceScrollRegion, JuiceSplitPanel, JuiceIcon, JuiceIconButton, JuiceButton, JuiceTable, JuiceCard, LinkPipe, RouterLink, TimeText, ContextBar, KeyValueTable, LogTable, LogBody, DurationPipe, InstanceMetric, LoadError, TraceFindingsPanel, Loading, MessageCard],
  template: `
    <jc-context-bar>
      <a [routerLink]="['traces'] | jcLink" [queryParams]="ctx.keep()" class="jc-crumb">Traces</a>
      <span class="jc-crumb-sep">›</span>
      <h1 class="jc-title-clamp" data-testid="trace-title" [title]="title()">{{ title() }}</h1>
      <span class="jc-mono jc-muted" data-testid="trace-id">{{ id() }}</span>
    </jc-context-bar>
    @if (trace.isLoading()) { <jc-loading [refresh]="trace.hasValue()" /> }
    @if (noSpans(); as f) {
      <!-- No span has this id, but logs carry it: the findings say why (not sampled, or spans missing), and the logs are what there is. -->
      <jc-trace-findings [findings]="f" [root]="shownRoot()" (log)="showLog($event)" />
      <section id="jc-trace-logs" juiceCard class="jc-card" aria-label="Logs of this trace" data-testid="trace-logs"><jc-log-table [query]="orphanLogs()" /></section>
    } @else if (trace.error() && !(missing() && findings.isLoading())) { <jc-load-error what="the trace" [detail]="error()" (retry)="trace.reload()" /> }

    @if (trace.value(); as t) {
      <div class="jc-summary">
        <span><strong>{{ root()?.service }}</strong> · {{ root()?.name }}</span>
        <span><jc-time [at]="startIso()" precision="second" /></span>
        <span>{{ total() | duration }}</span>
        @if (rootStatus(); as st) { <span class="jc-badge" [class]="st.cls" data-testid="trace-status">{{ st.text }}</span> }
        <span>{{ t.spans.length }} {{ t.spans.length | jcPlural: 'span' }} · {{ services().length }} {{ services().length | jcPlural: 'service' }}</span>
        @if (errors() > 0) {
          <button type="button" class="jc-badge jc-health-unhealthy" data-testid="trace-failed" [attr.aria-label]="errors() + ' failed: go to the deepest failure'" (click)="jumpToFailure()">{{ errors() }} failed</button>
        }
        <button juiceButton variant="ghost" (click)="showErrorsOnly.set(!showErrorsOnly())">{{ showErrorsOnly() ? 'Show all spans' : 'Error paths only' }}</button>
        <button juiceButton variant="ghost" type="button" data-testid="trace-logs-toggle" aria-controls="jc-trace-logs" [attr.aria-expanded]="showLogs()" (click)="showLogs.set(!showLogs())">Logs</button>
        <button juiceButton variant="ghost" [attr.aria-expanded]="showUsage()" (click)="toggleUsage()">Resource usage</button>
        @if (auditLink(); as link) {
          @if ('route' in link) { <a juiceButton variant="ghost" [routerLink]="link.route" data-testid="audit-link">Audit records ↗</a> }
          @else { <a juiceButton variant="ghost" [href]="link.href" target="_blank" rel="noopener" data-testid="audit-link">Audit records ↗</a> }
        }
        @if (t.truncated) { <span class="jc-muted">Showing the first {{ t.spans.length }} spans.</span> }
      </div>
      <div class="jc-legend">@for (s of keyed(); track s) { <span><i [style.background]="color(s)"></i>{{ s }}</span> }
        @if (busiest().length > 5) { <span><i [style.background]="color('')"></i>Other: {{ busiest().slice(5).join(', ') }}</span> }</div>
      <!-- Side by side, a separator between the findings (with the logs and usage when open) and the spans resizes the two: fitted to the
           findings until resized, then remembered in this browser. Stacked below 900 px. With none of them shown the spans take the height. -->
      <juice-split-panel orientation="vertical" class="jc-trace-v" [class.jc-with-top]="hasTop()" [stacked]="!sideBySide()" [sizes]="topSizes()"
        (sizesChange)="topSized = true" (keydown.enter)="refitTop($event)" [min]="5" [minSize]="80" [storageKey]="TOP_SPLIT_KEY" label="Resize the findings" controls="jc-trace-top">
      <juice-scroll-region #top juiceSplitStart id="jc-trace-top" class="jc-trace-top" label="Findings, logs and usage">
      @if (findings.value(); as f) { <jc-trace-findings [findings]="f" [root]="shownRoot()" [spans]="t.spans" (span)="select($event)" (log)="showLog($event)" /> }

      @if (showLogs()) {
        <section id="jc-trace-logs" juiceCard class="jc-card jc-trace-logs" aria-label="Logs of this trace" data-testid="trace-logs" data-juice-scroll="both">
          @if (logs.isLoading()) { <jc-loading [refresh]="logs.hasValue()" /> }
          @if (logs.error()) { <jc-load-error what="the logs of this trace" [detail]="logsError()" (retry)="logs.reload()" /> }
          @else if (logs.hasValue()) {
            @if (logRows().length === 0) {
              <p class="jc-muted" data-testid="trace-logs-empty">No logs carry this trace's id. The service may not log inside its spans, or its logs aren't exported.</p>
            } @else {
              <table juiceTable class="jc-table jc-logs">
                <thead><tr><th>Time</th><th>Service</th><th>Severity</th><th>Span</th><th>Message</th></tr></thead>
                <tbody>
                  @for (r of logView(); track $index) {
                    <tr data-testid="trace-log-row" [attr.data-log-at]="r.log.timestamp" [class.jc-selected]="(!!r.span && r.span.spanId === selectedId()) || isLogAt(r.log.timestamp)" [class.jc-clickable]="!!r.span" (click)="selectLog(r.span)">
                      <td class="jc-nowrap"><jc-time [at]="r.log.timestamp" precision="millisecond" /></td>
                      <td class="jc-nowrap"><i class="jc-dot" [style.background]="color(r.log.service)"></i> {{ r.log.service }}</td>
                      <td><span class="jc-badge" [class]="severityClass(r.log.severityNumber)" [attr.title]="r.log.severity || null">{{ severityName(r.log.severityNumber, r.log.severity) }}</span></td>
                      <td class="jc-nowrap">
                        @if (r.span) { <button type="button" class="jc-link-button" data-testid="trace-log-span" [attr.aria-pressed]="r.span.spanId === selectedId()"
                          (click)="selectLog(r.span); $event.stopPropagation()">{{ r.span.name }}</button> } @else { — }
                      </td>
                      <td class="jc-log-msg"><jc-log-body [body]="r.log.body" [truncated]="r.log.bodyTruncated" [attributes]="r.log.attributes" /></td>
                    </tr>
                  }
                </tbody>
              </table>
              <div class="jc-more">
                <span class="jc-muted" data-testid="trace-logs-count">{{ logs.value()?.nextCursor ? 'Showing the newest ' + logRows().length + ' of this trace; ' : logRows().length + ' ' + (logRows().length | jcPlural: 'record') + '. ' }}</span>
                <a data-testid="trace-logs-open-all" [routerLink]="['logs'] | jcLink" [queryParams]="logsLink()">{{ logs.value()?.nextCursor ? 'open all in Logs' : 'Open in Logs' }} ↗</a>
              </div>
            }
          }
        </section>
      }

      @if (showUsage()) {
        <section juiceCard class="jc-card jc-trace-usage">
          <juice-scroll-region label="Resource usage">
            @for (i of instances(); track i.id) {
              <h3>{{ i.service }} · {{ i.name }}</h3>
              <div class="jc-usage-charts">
                @for (m of usageMetrics; track m.name) {
                  <jc-instance-metric [title]="m.title" [name]="m.name" [format]="m.format" [level]="m.level" [instanceId]="i.id"
                    [from]="usageWindow().from" [to]="usageWindow().to" [marks]="usageMarks()" />
                }
              </div>
            } @empty {
              <p class="jc-muted">The spans of this trace name no known instance.</p>
            }
            @if (hiddenInstances() > 0) { <p class="jc-muted">And {{ hiddenInstances() }} more instances.</p> }
            <p class="jc-muted jc-small">Dashed lines mark the trace. No data: the host does not collect the <code>System.Runtime</code> meter.</p>
          </juice-scroll-region>
        </section>
      }
      </juice-scroll-region>

      <!-- Side by side, a separator resizes the two (remembered in this browser); stacked below 900 px. With no span open the waterfall takes the width. -->
      <juice-split-panel juiceSplitEnd class="jc-trace"[class.jc-with-detail]="selected()" [stacked]="!sideBySide()" [sizes]="[62, 38]" [min]="30" [minSize]="340"
        storageKey="pavellis.observability.trace.split" label="Resize the waterfall" controls="jc-trace-waterfall">
        <div juiceSplitStart id="jc-trace-waterfall" class="jc-waterfall" role="tree" aria-label="Spans" data-juice-scroll="y" [attr.tabindex]="sideBySide() ? 0 : null">
          <div class="jc-wf-head"><span>Span</span><span class="jc-wf-scale">
            @for (tick of ticks(); track tick.at) { <span [style.left.%]="tick.at">{{ tick.label }}</span> }</span></div>
          @for (r of visible(); track r.span.spanId) {
            <div class="jc-wf-row" role="treeitem" [attr.data-span-id]="r.span.spanId" [attr.aria-level]="r.depth + 1"
                 [attr.aria-selected]="r.span.spanId === rowId()" [attr.aria-expanded]="r.children > 0 ? !collapsed().has(r.span.spanId) : null"
                 [class.jc-selected]="r.span.spanId === rowId()" [class.jc-wf-error]="r.selfError" [class.jc-wf-path]="failure().path.has(r.span.spanId)" (click)="select(r.span.spanId)" tabindex="0" (keydown.enter)="select(r.span.spanId)">
              <span class="jc-wf-name" [style.padding-left.px]="r.depth * 14">
                @if (r.children > 0) {
                  <button class="jc-wf-toggle" (click)="toggle(r.span.spanId, $event)" [attr.aria-label]="collapsed().has(r.span.spanId) ? 'Expand' : 'Collapse'">
                    {{ collapsed().has(r.span.spanId) ? '▸' : '▾' }}</button>
                } @else { <span class="jc-wf-toggle"></span> }
                <i class="jc-dot" [style.background]="color(r.span.service)"></i>
                <span class="jc-wf-label" [title]="r.span.service + ' ' + name(r.span)"><span class="jc-wf-service">{{ r.span.service }}</span>&nbsp;{{ name(r.span) }}</span>
                @if (target(r.span); as t) { <span class="jc-muted jc-wf-target" [title]="t">{{ t }}</span> }
                @if (statusCode(r.span); as st) { <span class="jc-badge" [class]="st.cls">{{ st.text }}</span> }
                @if (redirect(r.span); as to) { <span class="jc-muted jc-wf-target" [title]="to">→ {{ to }}</span> }
                @if (failure().path.has(r.span.spanId)) { <span class="jc-sr-only">(leads to a failure)</span> }
                @if (r.selfError) { <juice-icon class="jc-wf-icon jc-bad" title="Failed" name="error" /> }
                @if (r.slowest) { <juice-icon class="jc-wf-icon" title="Among the slowest spans" name="schedule" /> }
                @if (collapsed().has(r.span.spanId)) { <span class="jc-muted jc-small">+{{ r.children }}</span> }
              </span>
              <span class="jc-wf-track">
                <span class="jc-wf-bar" [style.left.%]="r.offset" [style.width.%]="width(r.span)" [style.background]="color(r.span.service)"></span>
                <!-- Kept inside the track: a span near the trace's end has its label end at the track's end, not past it. -->
                <span class="jc-wf-time" [style.left]="'min(' + r.offset + '%, calc(100% - 4.5em))'">{{ r.span.durationMs | duration }}</span>
              </span>
            </div>
          }
        </div>

        <!-- On a wide page the detail scrolls on its own (a message card makes it long): a named scroll region, reachable by keyboard. -->
        @if (selected(); as s) {
          <aside juiceSplitEnd juiceCard class="jc-card jc-span-detail" data-juice-scroll="y" [attr.tabindex]="sideBySide() ? 0 : null" [attr.aria-label]="'Span ' + name(s)">
            <div class="jc-row"><h2 #spanTitle tabindex="-1" data-testid="span-detail-title">{{ name(s) }}@if (target(s); as t) { <span class="jc-muted jc-small"> {{ t }}</span> }</h2><button juiceIconButton (click)="close(s.spanId)" aria-label="Close"><juice-icon name="close" /></button></div>
            <div class="jc-span-facts">
              <span class="jc-badge" [class.jc-health-unhealthy]="s.status === 'Error'" [class.jc-health-healthy]="s.status === 'Ok'">{{ s.status }}</span>
              <span>{{ s.kind }}</span><span>{{ s.durationMs | duration }}</span>
              <span>at +{{ offsetMs(s) | duration }}</span>
            </div>
            @if (s.statusMessage) { <p class="jc-error">{{ s.statusMessage }}</p> }

            <nav class="jc-actions">
              @if (s.serviceId) { <a juiceButton [routerLink]="['services', s.serviceId] | jcLink" [queryParams]="ctx.keep()" [title]="'Service ' + s.service">Service {{ s.service }}</a> }
              @if (s.target; as target) {
                <a juiceButton [routerLink]="(target.kind === 'service' ? ['services', target.id] : ['resources', target.id]) | jcLink" [queryParams]="ctx.keep()"
                   [title]="(target.kind === 'service' ? 'Calls ' : 'Uses ') + target.name">
                  {{ target.kind === 'service' ? 'Calls' : 'Uses' }} {{ target.name }}</a>
              }
              @if (s.serviceId) {
                <a juiceButton [routerLink]="['services', s.serviceId] | jcLink" [queryParams]="aroundSpan(s, { tab: 'metrics' })">Metrics around</a>
                <a juiceButton [routerLink]="['services', s.serviceId] | jcLink" [queryParams]="aroundSpan(s, { tab: 'logs' })">Service logs around</a>
                <a juiceButton [routerLink]="['services', s.serviceId] | jcLink" [queryParams]="ctx.keep({ tab: 'traces', op: s.name, entry: isEntry(s) ? 1 : null })" [title]="'Other traces of ' + s.name">Other traces of {{ s.name }}</a>
              }
            </nav>

            @if (isMessaging(s)) { <jc-message-card [span]="s" [spans]="spans()" (select)="openFromCard($event)" /> }
            <h3>Logs of this span</h3>
            <jc-log-table [query]="spanLogQuery()" [compact]="true" />
            @if (nearLogs.error()) {
              <h3>Related logs</h3>
              <jc-load-error what="related logs" [detail]="nearLogsError()" [focusAfter]="spanTitle" (retry)="nearLogs.reload()" />
            }
            @if (related().length) {
              <h3>Related logs</h3>
              <p class="jc-muted jc-small">This trace's logs while the span ran, recorded under another span: often its parent, or a span the app doesn't export.</p>
              <ul class="jc-related-logs" data-testid="span-related-logs">
                @for (l of related(); track $index) {
                  <li data-testid="span-related-log"><jc-time [at]="l.log.timestamp" precision="millisecond" />
                    <span class="jc-badge" [class]="severityClass(l.log.severityNumber)">{{ severityName(l.log.severityNumber, l.log.severity) }}</span>
                    @if (l.span; as owner) {
                      <!-- A link to the span (the Console's chip, its touch size); following it moves the focus to that span's row. -->
                      <a class="jc-chip" data-testid="related-log-span" [routerLink]="[]" [queryParams]="{ span: owner.spanId }" queryParamsHandling="merge" [replaceUrl]="true"
                        (click)="focusSpan(owner.spanId)">{{ l.label }}</a>
                    }
                    @else { <span class="jc-chip jc-muted">{{ l.label }}</span> }
                    <span class="jc-related-body">{{ l.log.body }}</span></li>
                }
              </ul>
            }

            <h3>Span</h3>
            <jc-kv [values]="{ 'service': s.service, 'environment': s.environment, 'instance': s.instance, 'host': s.host,
              'trace id': id(), 'span id': s.spanId, 'parent span id': s.parentSpanId, 'started': s.startedAt,
              'instrumentation scope': s.scope ? s.scope + (s.scopeVersion ? ' ' + s.scopeVersion : '') : null }" />
            <h3>Attributes</h3>
            <jc-kv [values]="s.attributes" empty="No attributes." />
            @if (s.events.length) {
              <h3>Events</h3>
              @for (e of s.events; track $index) {
                <div class="jc-event" [class.jc-wf-error]="e.name === 'exception'">
                  <strong>{{ e.name }}</strong> <span class="jc-muted">+{{ eventOffset(s, e.at) | duration }}</span>
                  <jc-kv [values]="e.attributes" empty="" />
                </div>
              }
            }
            @if (s.links.length) {
              <h3>Links</h3>
              @for (l of s.links; track l.spanId) {
                <a [routerLink]="['traces', l.traceId] | jcLink" [queryParams]="ctx.keep({ span: l.spanId })" class="jc-mono">{{ l.traceId }} / {{ l.spanId }}</a>
              }
            }
          </aside>
        }
      </juice-split-panel>
      </juice-split-panel>
    }`,
})
export class TracePage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  /** The trace the page last chose a span for: it opens on the deepest failure once, and leaves the selection to the user after. */
  private autoSelected = '';
  private readonly links = inject(ObservabilityLinks);
  /** Wider than 900 px the waterfall and the detail scroll side by side (the styles stack them below): only then are they tab stops. */
  protected readonly sideBySide = signal(true);

  private readonly top = viewChild('top', { read: ElementRef });
  /** Findings, logs or usage shown above the spans: only then is there a separator between them. */
  protected readonly hasTop = computed(() => !!this.findings.value() || this.showLogs() || this.showUsage());
  /** Their share of the height, fitted to them until the user resizes it or a stored size replaces it (`topSized`). */
  protected readonly topSizes = signal<JuiceSplitSizes>([25, 75]);
  protected topSized = false;
  private refit?: () => void;
  protected readonly TOP_SPLIT_KEY = TOP_SPLIT_KEY;
  /** The failing span opened on load, kept in view while the panes settle around it; let go at the first wheel, press or key. */
  private keepInView: string | null = null;

  constructor() {
    // Fitted, at most half: a short list of findings leaves the rest of the height to the spans, a long one scrolls in its card.
    afterRenderEffect(onCleanup => {
      this.hasTop();
      const region = this.top()?.nativeElement as HTMLElement | undefined, top = region?.firstElementChild as HTMLElement | null | undefined, pane = region?.parentElement, split = pane?.parentElement;
      if (!top || !pane || !split || typeof ResizeObserver === 'undefined') return;
      const fit = () => {
        const parts = [...top.querySelectorAll<HTMLElement>(':scope > jc-trace-findings > .jc-findings, :scope > section')];
        const extent = split.clientHeight - (split.querySelector<HTMLElement>(':scope > .juice-split-panel__separator')?.offsetHeight ?? 0);
        if (this.topSized || !this.sideBySide() || !parts.length || extent <= 0) return;
        const own = (p: HTMLElement) => (p.classList.contains('jc-findings') ? p.scrollHeight + p.offsetHeight - p.clientHeight : p.offsetHeight);
        const height = parts.reduce((sum, p) => sum + own(p), 0) + (parts.length - 1) * parseFloat(getComputedStyle(top).rowGap || '0')
          + parseFloat(getComputedStyle(pane).paddingBlockEnd || '0');
        const share = Math.round(Math.min(50, (height / extent) * 100) * 10) / 10;
        if (share !== this.topSizes()[0]) this.topSizes.set([share, 100 - share]);
      };
      fit();
      this.refit = fit;
      // Again when a part changes height (details opened, logs loaded) or the page does. The spans' pane resizing with it takes the
      // opened span along: revealed before the fit, it would be left below the shrunk pane.
      const spans = split.querySelector<HTMLElement>(':scope > .juice-split-panel__pane > .jc-trace');
      const resized = new ResizeObserver(entries => {
        fit();
        if (this.keepInView && entries.some(e => e.target === spans)) this.reveal(this.keepInView, false);
      });
      for (const el of [split, spans, ...top.querySelectorAll<HTMLElement>(':scope > section, .jc-findings > *')]) if (el) resized.observe(el);
      onCleanup(() => { resized.disconnect(); this.refit = undefined; });
    });
    const wide = this.host.nativeElement.ownerDocument.defaultView?.matchMedia?.('(min-width: 901px)');
    if (wide) {
      const update = () => this.sideBySide.set(wide.matches);
      update();
      wide.addEventListener('change', update);
      inject(DestroyRef).onDestroy(() => wide.removeEventListener('change', update));
    }
    effect(() => {
      const t = this.trace.value();
      if (!t || t.traceId === this.autoSelected) return;
      this.autoSelected = t.traceId;
      const failed = this.span() ? null : this.deepestRendered();
      if (failed) { this.select(failed.spanId); this.reveal(failed.spanId, false); this.keepInView = failed.spanId; }
    });
    // A finding's log line: once the logs are on screen, scroll to it (or to the logs, when the line isn't among those shown).
    effect(() => {
      const at = this.logAt();
      if (!at || (!this.logs.hasValue() && !this.noSpans())) return;
      afterNextRender(() => {
        const rows = [...this.host.nativeElement.querySelectorAll<HTMLElement>('[data-log-at]')];
        const row = rows.find(r => preciseTime(r.dataset['logAt']!) === preciseTime(at));
        (row ?? this.host.nativeElement.querySelector('#jc-trace-logs'))?.scrollIntoView({ block: 'center' });
      }, { injector: this.injector });
    });
  }

  /** A trace id, or a W3C traceparent such as a Juice.Audit record before 10.4 holds; links from either open the trace. */
  readonly traceId = input.required<string>();
  readonly span = input<string>();
  /** 'on' shows the resource usage strip; in the URL so a shared link keeps it. */
  readonly usage = input<string>();

  protected readonly id = computed(() => plainTraceId(this.traceId()));
  protected readonly trace = apiResource({ params: () => this.id(), stream: ({ params }) => this.api.trace(params) });
  protected readonly error = computed(() => loadErrorText(this.trace.error()));
  /** Trace findings (#267): never in the way, so a failed call only leaves the panel out. */
  protected readonly findings = apiResource({
    params: () => ({ id: this.id(), window: this.ctx.absolute() }),
    stream: ({ params }) => this.api.traceFindings(params.id, params.window),
  });
  protected readonly missing = computed(() => (this.trace.error() as { status?: number } | undefined)?.status === 404);
  /** No span has this id, but logs carry it: the findings, with the not-sampled or spans-missing finding. */
  protected readonly noSpans = computed(() => (this.missing() && this.findings.value()?.summary.spans === 0 ? this.findings.value()! : null));
  protected readonly orphanLogs = computed(() => ({ traceId: this.id(), ...this.ctx.window(MAX_SEARCH_MS) }));
  private readonly logAt = signal<string | null>(null);
  protected isLogAt(at: string) { const t = this.logAt(); return !!t && preciseTime(t) === preciseTime(at); }
  protected showLog(e: { timestamp: string; spanId: string | null }) {
    this.showLogs.set(true);
    this.logAt.set(e.timestamp);
    const own = e.spanId && this.spanById().has(e.spanId) ? e.spanId : this.spanAt(e.timestamp)?.spanId;
    if (own) this.select(own);
  }
  /** A log whose span isn't in the trace (not exported): the innermost span running when it was written, which leads to it. */
  private spanAt(timestamp: string) {
    const t = preciseTime(timestamp);
    return this.spans().filter(s => preciseTime(s.startedAt) <= t && t <= preciseTime(s.startedAt) + s.durationMs)
      .reduce<Span | undefined>((inner, s) => (!inner || preciseTime(s.startedAt) >= preciseTime(inner.startedAt) ? s : inner), undefined);
  }
  /** The host's audit records of this trace (`auditLink`): the requests it served and the data they changed. */
  protected readonly auditLink = computed(() => this.links.audit(this.id()));
  protected readonly collapsed = signal(new Set<string>());
  protected readonly showErrorsOnly = signal(false);
  protected readonly selectedId = computed(() => this.span() ?? null);
  private readonly folded = computed(() => foldedTransports(this.spans()));
  /** The waterfall row that stands for the selection: a folded transport span has none, so its process span's row is marked. */
  protected readonly rowId = computed(() => { const id = this.selectedId(); return (id && this.folded().get(id)?.spanId) ?? id; });

  protected readonly spans = computed(() => this.trace.value()?.spans ?? []);
  // Sub-millisecond precision: spans of a fast in-process flow start microseconds apart.
  protected readonly start = computed(() => Math.min(...this.spans().map(s => preciseTime(s.startedAt))));
  protected readonly startIso = computed(() => (Number.isFinite(this.start()) ? new Date(this.start()).toISOString() : null));
  protected readonly total = computed(() =>
    Math.max(0.001, Math.max(...this.spans().map(s => preciseTime(s.startedAt) + s.durationMs)) - this.start()));
  /** What the page is called: the root span as "service · operation"; the trace's id (shown beside it) until the spans are known. */
  protected readonly title = computed(() => { const r = this.root(); return r ? `${r.service} · ${spanName(r)}` : this.id(); });
  /** The trace's root as the waterfall shows it: a transport's folded delivery span gives way to its process span. */
  private readonly storedRoot = computed(() => this.spans().find(s => !s.parentSpanId) ?? this.spans()[0]);
  protected readonly root = computed(() => { const r = this.storedRoot(); return (r && this.folded().get(r.spanId)) ?? r; });
  /** For the findings' summary, which describes the stored root: the shown root's name, status and duration, only when that is a folded delivery span. */
  protected readonly shownRoot = computed(() => {
    const r = this.root();
    return r && r !== this.storedRoot() ? { name: spanName(r), status: r.status, durationMs: r.durationMs } : null;
  });
  protected readonly rootStatus = computed(() => { const r = this.root(); return r ? spanStatusCode(r) : null; });
  protected readonly statusCode = spanStatusCode;
  protected readonly redirect = redirectTarget;
  protected readonly services = computed(() => [...new Set(this.spans().map(s => s.service))]);
  protected readonly errors = computed(() => this.spans().filter(s => s.status === 'Error').length);
  /** The failed spans and, above them, the ancestors that lead to one: the path the waterfall marks and "error paths only" keeps. */
  protected readonly failure = computed(() => {
    const parentOf = new Map(this.spans().map(s => [s.spanId, s.parentSpanId]));
    const failed = new Set(this.spans().filter(s => s.status === 'Error').map(s => s.spanId));
    const path = new Set<string>();
    for (const id of failed) {
      for (let p = parentOf.get(id); p && parentOf.has(p) && !path.has(p); p = parentOf.get(p)) path.add(p);
    }
    return { failed, path };
  });
  protected readonly isMessaging = isMessagingSpan;
  /** Where a trace starts in this service, as the API's `entry` reads it: a request, a message, or a root. */
  protected isEntry(s: Span) {
    return s.kind === 'Server' || s.kind === 'Consumer' || !s.parentSpanId || (s.scope === 'Juice' && s.kind === 'Internal' && s.name.startsWith('deliver '));
  }
  protected readonly target = spanTarget;
  protected readonly name = spanName;
  protected readonly selected = computed(() => this.spans().find(s => s.spanId === this.selectedId()) ?? null);
  protected readonly spanLogQuery = computed(() => {
    const s = this.selected();
    return s ? { spanId: s.spanId, ...this.windowAround(s) } : {};
  });

  /** This trace's logs while the selected span ran (a second either side), for those recorded under another span; exact matches are listed above. */
  protected readonly nearLogs = apiResource({
    params: () => {
      const s = this.selected();
      if (!s) return undefined;
      const start = preciseTime(s.startedAt);
      return { traceId: this.id(), from: new Date(start - RelatedMarginMs).toISOString(), to: new Date(start + s.durationMs + RelatedMarginMs).toISOString() };
    },
    stream: ({ params }) => this.api.logs({ ...params, limit: LogsShown }),
  });
  protected readonly nearLogsError = computed(() => loadErrorText(this.nearLogs.error()));
  protected readonly related = computed(() => {
    const s = this.selected();
    return (this.nearLogs.value()?.items ?? []).filter(l => l.spanId !== s?.spanId).map(log => {
      const span = log.spanId ? this.spanById().get(log.spanId) : undefined;
      const label = !span ? 'a span not in this trace' : `${span.spanId === s?.parentSpanId ? 'parent · ' : ''}${spanName(span)}`;
      return { log, span, label };
    });
  });

  protected readonly showUsage = computed(() => this.usage() === 'on');

  /** The inline Logs section: nothing is read until it is first opened. */
  protected readonly showLogs = signal(false);
  /** A trace's records are asked over its own time, with room either side (a log line lands a moment after its span starts), the first page only. */
  protected readonly logs = apiResource({
    params: () => (this.showLogs() && this.trace.hasValue() ? { traceId: this.id(), from: this.usageWindow().from, to: this.usageWindow().to } : undefined),
    stream: ({ params }) => this.api.logs({ ...params, limit: LogsShown }),
  });
  /** The Logs page over the same window the section read (the trace and 2 minutes either side), so "all" are the ones this section is the newest of. */
  protected readonly logsLink = computed(() => ({ ...this.ctx.keep({ trace: this.id(), from: this.usageWindow().from, to: this.usageWindow().to, range: null }) }));
  protected readonly logsError = computed(() => loadErrorText(this.logs.error()));
  /** Oldest first, so the lines read as the trace ran. */
  protected readonly logRows = computed(() => [...(this.logs.value()?.items ?? [])].sort((a, b) => preciseTime(a.timestamp) - preciseTime(b.timestamp)));
  protected readonly severityClass = logSeverityClass;
  protected readonly severityName = logSeverityName;
  private readonly spanById = computed(() => new Map(this.spans().map(s => [s.spanId, s] as const)));
  /** Each record with its span, looked up once. */
  protected readonly logView = computed(() => this.logRows().map(log => ({ log, span: (log.spanId ? this.spanById().get(log.spanId) : undefined) ?? null })));
  protected selectLog(span: Span | null) { if (span) this.select(span.spanId); }
  /** The instances that served this trace, in the order they joined it. */
  private readonly allInstances = computed(() => {
    const byId = new Map<string, { id: string; name: string; service: string }>();
    for (const s of this.spans()) {
      if (s.instanceId && !byId.has(s.instanceId)) byId.set(s.instanceId, { id: s.instanceId, name: s.instance ?? s.instanceId, service: s.service });
    }
    return [...byId.values()];
  });
  protected readonly instances = computed(() => this.allInstances().slice(0, MaxUsageInstances));
  protected readonly hiddenInstances = computed(() => this.allInstances().length - this.instances().length);
  /** Metrics are exported every few seconds, so a short trace needs a margin to have any points beside it. */
  protected readonly usageWindow = computed(() => ({
    from: new Date(this.start() - UsageMarginMs).toISOString(),
    to: new Date(this.start() + this.total() + UsageMarginMs).toISOString(),
  }));
  protected readonly usageMarks = computed(() => [new Date(this.start()).toISOString(), new Date(this.start() + this.total()).toISOString()]);
  protected readonly usageMetrics = UsageMetrics;

  /** Depth-first order with depth; spans whose parent is missing are roots. Children start-ordered. */
  private readonly rows = computed<Row[]>(() => {
    // A transport's duplicate consumer span has no row: its process span takes its place (the message card links to it).
    const folded = this.folded();
    const parentOf = new Map(this.spans().map(s => [s.spanId, s.parentSpanId]));
    const spans = this.spans().filter(s => !folded.has(s.spanId));
    const ids = new Set(spans.map(s => s.spanId));
    const byParent = new Map<string | null, Span[]>();
    for (const s of spans) {
      const up = s.parentSpanId && folded.has(s.parentSpanId) ? parentOf.get(s.parentSpanId) ?? null : s.parentSpanId;
      const parent = up && ids.has(up) ? up : null;
      byParent.set(parent, [...(byParent.get(parent) ?? []), s]);
    }
    const slowest = new Set([...spans].sort((a, b) => b.durationMs - a.durationMs).slice(0, Math.max(1, Math.ceil(spans.length * 0.05))).map(s => s.spanId));
    const rows: Row[] = [];
    const walk = (parent: string | null, depth: number) => {
      for (const s of (byParent.get(parent) ?? []).sort((a, b) => a.startedAt.localeCompare(b.startedAt))) {
        rows.push({
          span: s, depth, children: byParent.get(s.spanId)?.length ?? 0,
          offset: 100 * (preciseTime(s.startedAt) - this.start()) / this.total(),
          selfError: s.status === 'Error', slowest: slowest.has(s.spanId) && spans.length > 3,
        });
        walk(s.spanId, depth + 1);
      }
    };
    walk(null, 0);
    return rows;
  });

  /** Hides collapsed subtrees; "error paths only" keeps failed spans and their ancestors. */
  protected readonly visible = computed(() => {
    const rows = this.rows();
    const { failed, path } = this.failure();
    const keep = this.showErrorsOnly() ? new Set([...failed, ...path]) : null;
    const out: Row[] = [];
    let hiddenBelow: number | null = null;
    for (const r of rows) {
      if (hiddenBelow !== null && r.depth > hiddenBelow) continue;
      hiddenBelow = null;
      if (keep && !keep.has(r.span.spanId)) continue;
      out.push(r);
      if (this.collapsed().has(r.span.spanId)) hiddenBelow = r.depth;
    }
    return out;
  });

  protected readonly ticks = computed(() => roundTicks(this.total()));
  /** The coloured services, in request order. */
  protected readonly keyed = computed(() => requestOrder(this.busiest().slice(0, 5), this.spans(), this.root()?.service));

  /** Services by span count, busiest first. */
  protected readonly busiest = computed(() => {
    const counts = new Map<string, number>();
    for (const s of this.spans()) counts.set(s.service, (counts.get(s.service) ?? 0) + 1);
    return [...counts].sort((a, b) => b[1] - a[1]).map(([service]) => service);
  });

  /** The five busiest services take the chart series (never cycled); the rest share a neutral "Other". Names are always shown. */
  color(service: string) {
    const i = this.busiest().indexOf(service);
    return i >= 0 && i < 5 ? `var(--jc-series-${i + 1})` : 'var(--jc-muted)';
  }

  width(span: Span) {
    return Math.max(0.3, 100 * span.durationMs / this.total());
  }

  offsetMs(span: Span) {
    return preciseTime(span.startedAt) - this.start();
  }

  eventOffset(span: Span, at: string) {
    return preciseTime(at) - preciseTime(span.startedAt);
  }

  toggle(spanId: string, event: Event) {
    event.stopPropagation();
    const next = new Set(this.collapsed());
    if (!next.delete(spanId)) next.add(spanId);
    this.collapsed.set(next);
  }

  toggleUsage() {
    void this.router.navigate([], { queryParams: { usage: this.showUsage() ? null : 'on' }, queryParamsHandling: 'merge', replaceUrl: true });
  }

  select(spanId: string | null) {
    void this.router.navigate([], { queryParams: { span: spanId }, queryParamsHandling: 'merge', replaceUrl: true });
  }

  /** Only spans with a row: one whose parents loop back on it is never drawn, so it can't be the one to select. */
  private deepestRendered() { return deepestFailed(this.rows().map(r => r.span)); }

  /** Selects the deepest failed span, opens the branches above it and focuses its row. */
  protected jumpToFailure() {
    const failed = this.deepestRendered();
    if (!failed) return;
    const { path } = this.failure();
    this.collapsed.set(new Set([...this.collapsed()].filter(id => !path.has(id))));
    this.select(failed.spanId);
    this.reveal(failed.spanId, true);
  }

  /** Closing the detail would drop the focus with it: the row it showed gets it back. */
  /** A span opened from the message card: the detail starts at its top and its heading takes the focus, so the reader isn't left where the old one was. */
  protected openFromCard(spanId: string) {
    void this.router.navigate([], { queryParams: { span: spanId }, queryParamsHandling: 'merge', replaceUrl: true }).then(() => afterNextRender(() => {
      const detail = this.host.nativeElement.querySelector<HTMLElement>('.jc-span-detail');
      if (detail) detail.scrollTop = 0;
      detail?.querySelector<HTMLElement>('[data-testid="span-detail-title"]')?.focus();
    }, { injector: this.injector }));
  }

  /** Enter on the separator: the split puts back the size it started with, a placeholder here; the fitted size is the reset one. */
  protected refitTop(e: Event) {
    if (!(e.target as HTMLElement).matches('.jc-trace-v > .juice-split-panel__separator')) return;
    this.topSized = false;
    try { localStorage.removeItem(TOP_SPLIT_KEY); } catch { /* storage blocked */ }
    this.topSizes.set([...this.topSizes()]);
    this.refit?.();
  }

  protected close(spanId: string) {
    this.select(null);
    this.reveal(spanId, true);
  }

  /** Focuses a span's row once it is selected (a related log's span link). */
  protected focusSpan(spanId: string) { this.reveal(spanId, true); }

  private reveal(spanId: string, focus: boolean) {
    afterNextRender(() => {
      const row = Array.from(this.host.nativeElement.querySelectorAll<HTMLElement>('.jc-wf-row')).find(r => r.dataset['spanId'] === spanId);
      row?.scrollIntoView?.({ block: 'nearest' });
      if (focus) row?.focus();
    }, { injector: this.injector });
  }

  private windowAround(span: Span) {
    const start = new Date(span.startedAt).getTime();
    return { from: new Date(start - 60_000).toISOString(), to: new Date(start + span.durationMs + 60_000).toISOString() };
  }

  /** The service page over a window around this span, so its metrics and logs line up with it. */
  aroundSpan(span: Span, extra: Record<string, string>) {
    return { ...this.ctx.around(span.startedAt, span.durationMs), ...extra };
  }
}
