import { DecimalPipe } from '@angular/common';
import { JuiceGrid } from '@juice-js/layout';
import { JuiceCard } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { EMPTY, catchError, interval, map, of, throwError, switchMap, takeWhile, tap, timer } from 'rxjs';
import { ApiService } from '../core/api.service';
import { PlatformLevel } from '../core/models';
import { PluralPipe, formatAgo, formatBytes, formatDuration, formatPercent, humanise } from './format';
import { LoadError } from './load-error';
import { apiResource } from './resource';
import { loadErrorText } from './telemetry';

/** How often the panel reads again: the platform samples every 15 s, so faster shows nothing new. */
const REFRESH_MS = 15_000;

const LEVEL_CLASS: Record<PlatformLevel, string> = {
  ok: 'jc-health-healthy', warn: 'jc-health-degraded', bad: 'jc-health-unhealthy', unknown: 'jc-health-unknown',
};

/**
 * What people call the platform's own workers and backlogs (the names in LeasedWorkers and WorkerPulse: the core's, and the backlog lines the status
 * reports). A name this map doesn't know (a module's worker) is humanised; the raw name stays in the row's title.
 */
export const PLATFORM_LABELS: Readonly<Record<string, string>> = {
  discovery: 'Discovery', health: 'Health evaluation', 'incident-notices': 'Incident notices', 'notifications-holds': 'Notification holds',
  'notifications-release': 'Notification release', retention: 'Retention', rules: 'Rule evaluation', sampler: 'Platform sampler',
  outbox: 'Outbox', other: 'Other work',
};

/**
 * The name of a worker, backlog or ClickHouse caller for people. A ClickHouse read is named `juice:<caller>`; an API read's caller is
 * `api:<route>` ("juice:api:/traces/query" is "API: traces query"; the route's parameters are left out).
 */
export function platformLabel(name: string): string {
  const raw = String(name ?? '');
  const caller = raw.replace(/^juice:/, '');
  const route = /^(api|inbox):(.*)$/.exec(caller);
  if (route) {
    const words = route[2].split('/').filter(s => s && !/^\{.*\}$/.test(s)).map(s => humanise(s).toLowerCase()).join(' ');
    return `${route[1] === 'api' ? 'API' : 'Inbox'}: ${words || 'root'}`;
  }
  return Object.hasOwn(PLATFORM_LABELS, caller) ? PLATFORM_LABELS[caller] : humanise(caller);
}

const SIGNAL_WORDS: Record<string, string> = { logs: 'Log', metrics: 'Metric', traces: 'Trace' };

/** An exporter's sending queue by what it does: "clickhouse/logs" is "Log write queue"; an exporter this doesn't know is "<name> queue" in words. */
export function exporterLabel(exporter: string): string {
  const name = String(exporter ?? '');
  const m = /^clickhouse\/(logs|metrics|traces)$/.exec(name);
  return m ? `${SIGNAL_WORDS[m[1]]} write queue` : `${humanise(name.replace(/\//g, ' '))} queue`;
}

export function formatRate(perSecond: number | null | undefined): string {
  if (perSecond === null || perSecond === undefined) return '—';
  return perSecond >= 1000 ? `${(perSecond / 1000).toFixed(perSecond >= 100_000 ? 0 : 1)}k/s` : `${perSecond.toFixed(perSecond >= 10 ? 0 : 1)}/s`;
}

/**
 * The Platform page's status panel (Phase 11 R8; on Admin › Platform since Overview 2.2), for operators: the workers, ingestion, ClickHouse and disk,
 * each green, amber or red against fixed shares of its bound. A viewer doesn't see it. The capacity view is the capacity module's Overview panel.
 */
@Component({
  selector: 'jc-platform-panel',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceGrid, JuiceCard, DecimalPipe, LoadError, PluralPipe],
  template: `
    @if (!hidden()) {
      <section juiceCard class="jc-card jc-platform" [class.jc-platform-loading]="!o() && !error()" aria-labelledby="jc-platform-title">
        <div class="jc-row jc-platform-head">
          <h2 id="jc-platform-title">Platform status</h2>
          @if (o(); as o) {
            <span class="jc-badge" [class]="cls(o.status === 'ok' ? 'ok' : 'bad')">{{ o.status }}</span>
            <span class="jc-muted" title="When this replica last sampled the Collector, ClickHouse and PostgreSQL (every 15 s)">{{ o.sampledAt ? 'sampled ' + ago(o.sampledAt) : 'not sampled yet' }}</span>
          }
        </div>
        @if (error()) { <jc-load-error what="platform status" [detail]="error()" (retry)="retry()" /> }
        @if (o(); as o) {
          <juice-grid min="22.5rem">
            <div>
              <h3>Workers</h3>
              @for (w of o.workers; track w.name) {
                <div class="jc-list-row" [attr.title]="w.name">
                  <span class="jc-badge" [class]="cls(w.level, w.state)">{{ w.state }}</span>
                  <strong>{{ label(w.name) }}</strong>
                  @if (w.utilisation !== null) { <span title="Its recent passes against its interval">{{ pct(w.utilisation) }} busy</span> }
                  @if (w.lastPassEndedAt) { <span class="jc-muted">last pass {{ ago(w.lastPassEndedAt) }}</span> }
                </div>
              }
              @for (b of o.backlogs; track b.name) {
                <div class="jc-list-row" [attr.title]="b.name">
                  <span class="jc-badge" [class]="cls(b.level, b.state)">{{ b.state }}</span>
                  <strong>{{ label(b.name) }} backlog</strong>
                  <span class="jc-muted">{{ b.ageSeconds === null ? '—' : seconds(b.ageSeconds) }} of {{ seconds(b.lineSeconds) }}</span>
                </div>
              }
            </div>
            <div>
              <h3>Ingestion</h3>
              @if (o.ingestion; as i) {
                @for (s of i.signals; track s.name) {
                  <div class="jc-list-row">
                    <span class="jc-badge" [class]="cls(s.level)">{{ s.name }}</span>
                    <span>{{ rate(s.acceptedPerSecond) }} received</span>
                    <span [class.jc-muted]="!s.refusedPerSecond">{{ rate(s.refusedPerSecond) }} refused</span>
                    <span [class.jc-muted]="!s.droppedPerSecond">{{ rate(s.droppedPerSecond) }} dropped</span>
                  </div>
                }
                @for (q of i.queues; track q.exporter) {
                  <div class="jc-list-row" [attr.title]="q.exporter">
                    <span class="jc-badge" [class]="cls(q.level)">{{ pct(q.fill) }}</span>
                    <span>{{ queueLabel(q.exporter) }}</span>
                    <span class="jc-muted">{{ q.size | number }} of {{ q.capacity | number }}</span>
                  </div>
                }
              } @else { <p class="jc-muted">No figures: the Collector's metrics page isn't read (Telemetry:CollectorMetricsUrl), or the last sample is old.</p> }

              <h3>ClickHouse</h3>
              @if (o.clickHouse; as c) {
                <div class="jc-list-row">
                  <span class="jc-badge" [class]="cls(c.cpuLevel)">CPU</span>
                  <span>{{ c.cores === null ? '—' : c.cores.toFixed(1) }} of {{ c.coresAvailable ?? '—' }} cores</span>
                  <span class="jc-muted">{{ c.runningQueries }} {{ c.runningQueries | jcPlural: 'query' : 'queries' }} running</span>
                </div>
                <div class="jc-list-row">
                  <span class="jc-badge" [class]="cls(c.insertLevel)">inserts</span>
                  <span>p95 {{ ms(c.insertP95Seconds) }}</span>
                  <span class="jc-muted">{{ c.insertsInFlight === null ? '—' : c.insertsInFlight.toFixed(1) }} in flight</span>
                </div>
                @for (r of c.reads.slice(0, 6); track r.name) {
                  <div class="jc-list-row" [attr.title]="r.name">
                    <span class="jc-badge" [class]="cls(r.level)">p95 {{ ms(r.p95Seconds) }}</span>
                    <span>{{ label(r.name) }}</span><span class="jc-muted">{{ r.count }} in the last minute</span>
                  </div>
                }
              } @else { <p class="jc-muted">No figures: ClickHouse isn't sampled (ClickHouse:MonitorConnectionString), or didn't answer.</p> }

              <h3>Disk</h3>
              @if (o.disk; as d) {
                <div class="jc-list-row">
                  <span class="jc-badge" [class]="cls(d.level)">{{ d.daysUntilFull !== null ? days(d.daysUntilFull) + ' until full' : d.bytesPerDay === null ? 'no estimate yet' : d.bytesPerDay > 0 ? 'fits at retention' : 'not growing' }}</span>
                  <span>{{ bytes(d.used) }} used, {{ bytes(d.free) }} free</span>
                </div>
                <div class="jc-list-row">
                  <span>{{ bytes(d.bytesPerDay) }} a day@if (d.estimated) { <span class="jc-muted"> (estimated from today)</span> }</span>
                  <span class="jc-muted">at retention: {{ bytes(d.needAtRetention) }} of {{ bytes(d.total) }}</span>
                </div>
              } @else { <p class="jc-muted">No figures.</p> }
            </div>
          </juice-grid>
        }
      </section>
    }`,
})
export class PlatformPanel {
  private readonly api = inject(ApiService);

  /** The last read's failure, cleared by the next that succeeds: a failed read keeps the last figures and the 15 s reads going. */
  private readonly failed = signal<unknown>(undefined);
  /** Bumped by Retry: the stream below depends on it, so it subscribes afresh (a stream whose read failed completed without a value, which `reload()` can't restart). */
  private readonly attempt = signal(0);
  protected readonly overview = apiResource({
    params: () => this.attempt(),
    // Only for operators and admins (the tenant says so): a viewer never asks, so never gets the 403.
    // A new tenant answer starts afresh: a 403 before it doesn't stop the reads it allows.
    stream: ({ params: _attempt }) => this.api.tenant$.pipe(tap(() => this.failed.set(undefined)), switchMap(t => t.canOperate
      ? timer(0, REFRESH_MS).pipe(
        // Refused (a role taken away since sign-in): stop asking, rather than be refused every 15 s.
        takeWhile(() => (this.failed() as { status?: number } | undefined)?.status !== 403),
        switchMap(() => this.api.platformOverview().pipe(
        tap(() => this.failed.set(undefined)),
        catchError(e => { this.failed.set(e); return EMPTY; }))))
      : EMPTY)),
  });
  protected readonly o = computed(() => this.overview.value());
  /** Whether the user is an operator or admin, from the tenant (false until it is known). */
  private readonly canOperate = toSignal(this.api.tenant$.pipe(map(t => !!t.canOperate), catchError(e => {
    if ((e as { status?: number })?.status !== 403) return throwError(() => e);
    this.failed.set(e);
    return of(false);
  })), { initialValue: false });
  /** The API refused the tenant or the reads (a role taken away since sign-in): the page says which role it needs. */
  readonly refused = computed(() => (this.failed() as { status?: number } | undefined)?.status === 403);
  /** A viewer isn't an operator: no panel (and a refusal hides it too, without an error). */
  protected readonly hidden = computed(() => !this.canOperate() || this.refused());
  protected readonly error = computed(() => this.failed() && !this.hidden() ? loadErrorText(this.failed()) : '');

  /** Reads again now, rather than at the next 15 s tick. */
  protected retry() { this.failed.set(undefined); this.attempt.update(n => n + 1); }

  /** A tick a second, so "sampled … ago" counts up between the 15 s reads instead of standing at the read's figure. */
  private readonly tick = toSignal(interval(1000), { initialValue: 0 });
  protected ago(iso: string): string { this.tick(); return formatAgo(iso); }

  /** A state of `off` is a switch, not a fault or a pass: the neutral class, whatever its level says. */
  protected cls(level: PlatformLevel, state?: string): string { return `jc-badge ${state === 'off' ? 'jc-health-none' : LEVEL_CLASS[level]}`; }
  protected label(name: string): string { return platformLabel(name); }
  protected queueLabel(exporter: string): string { return exporterLabel(exporter); }
  protected pct(share: number): string { return formatPercent(share); }
  protected rate(perSecond: number | null): string { return formatRate(perSecond); }
  protected bytes(bytes: number | null): string { return formatBytes(bytes); }
  protected ms(seconds: number | null): string { return formatDuration(seconds === null ? null : seconds * 1000); }
  protected seconds(s: number): string { return s >= 120 ? `${Math.round(s / 60)} min` : `${Math.round(s)} s`; }
  protected days(d: number): string { return d >= 365 ? 'over a year' : `${Math.round(d)} days`; }
}
