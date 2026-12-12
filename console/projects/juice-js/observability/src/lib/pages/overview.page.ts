import { LinkPipe } from '../core/options';
import { JuiceGrid } from '@juice-js/layout';
import { JuiceButton, JuiceCard } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { apiResource } from '../shared/resource';
import { RouterLink } from '@angular/router';
import { map } from 'rxjs';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { Alert } from '../core/models';
import { PluralPipe, TimeText } from '../shared/format';
import { Chart, ChartMarker, ChartSeries, ContextBar } from '../shared/ui';
import { loadErrorText, Loading } from '../shared/telemetry';
import { LoadError } from '../shared/load-error';
import { ModuleSlots } from '../modules/module-slots';
import { HealthBar } from '../shared/overview/health-bar';
import { OverviewNumber } from '../shared/overview/overview-number';
import { PlatformSummary } from '../shared/overview/platform-summary';
import { attentionRows, chartCaption, overviewStatus, span } from '../shared/overview/overview-text';

const DAY_MS = 86_400_000;
const TONE_CLASS = { ok: 'jc-health-healthy', warn: 'jc-health-degraded', bad: 'jc-health-critical' } as const;

/**
 * Where an investigation starts (Console requirements §4, §21 step 1; board M, docs/overview.md): one plain status line, four key numbers, what needs
 * someone now, the services' health, and the last 24 hours. Every sentence is a fixed template over the data (shared/overview/overview-text.ts).
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PluralPipe, JuiceGrid, JuiceCard, JuiceButton, LinkPipe, RouterLink, ContextBar, TimeText, ModuleSlots, LoadError, Loading, Chart,
    HealthBar, OverviewNumber, PlatformSummary],
  styles: `
    .jc-ov-status { display: flex; align-items: center; gap: 16px; flex-wrap: wrap; }
    .jc-ov-status h2 { margin: 0; font-size: var(--jc-font-fig); font-weight: 600; }
    .jc-ov-status p { margin: 4px 0 0; overflow-wrap: anywhere; }
    /* The whole summary, with room for it: when the text would get less than 14rem beside the icon, the action wraps under it. */
    .jc-ov-status-text { flex: 1 1 14rem; min-width: 0; }
    .jc-ov-icon { width: 44px; height: 44px; border-radius: 50%; display: grid; place-items: center; font-size: var(--jc-font-2xl); font-weight: 600; flex: none; }
    .jc-ov-number { display: flex; flex-direction: column; gap: 4px; min-width: 0; margin-bottom: 0; }
    .jc-ov-number h2 { margin: 0; font-size: var(--jc-font-sm); font-weight: 500; }
    .jc-ov-value { font-size: var(--jc-font-fig); font-weight: 600; font-variant-numeric: tabular-nums; margin: 0; }
    .jc-ov-number p { margin: 0; }
    .jc-ov-numbers { margin: 12px 0; }
    .jc-ov-main { display: grid; grid-template-columns: minmax(0, 1.6fr) minmax(0, 1fr); gap: 12px; align-items: start; }
    .jc-ov-side { display: flex; flex-direction: column; gap: 12px; min-width: 0; }
    .jc-ov-side > * { margin-bottom: 0; }
    @media (max-width: 900px) { .jc-ov-main { grid-template-columns: minmax(0, 1fr); } }
    .jc-ov-row { display: grid; grid-template-columns: 10px minmax(0, 1fr) auto; gap: 12px; align-items: center; padding: 10px 0; border-top: 1px solid var(--jc-border); }
    .jc-ov-row > div { min-width: 0; }
    .jc-ov-cut { display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .jc-ov-dot { width: 10px; height: 10px; border-radius: 50%; background: currentColor; }
    .jc-ov-head { display: flex; justify-content: space-between; align-items: baseline; }
    .jc-ov-head h2 { margin: 0; }`,
  template: `
    <jc-context-bar><h1>Overview</h1>
      <p class="jc-muted jc-small" data-testid="overview-scope">{{ ctx.environment() || 'All environments' }}@if (updatedAt(); as at) { · updated <jc-time [at]="at" mode="relative" /> }</p>
    </jc-context-bar>
    @if (health.isLoading() || alerts.isLoading()) { <jc-loading [refresh]="health.hasValue()" /> }

    <div role="status" data-testid="overview-status">
      @if (health.error()) {
        <section juiceCard class="jc-card"><jc-load-error what="service health" [detail]="error()" (retry)="health.reload()" /></section>
      } @else if (fresh()) {
        <section juiceCard class="jc-card" data-testid="overview-first-run">
          <h2>Waiting for first telemetry (about 2 min)</h2>
          <p class="jc-muted">No health data yet. A service appears here about 2 minutes after its first span.</p>
        </section>
      } @else if (status(); as s) {
        <section juiceCard class="jc-card jc-ov-status" [attr.data-tone]="s.tone">
          <span class="jc-ov-icon" [class]="tone[s.tone]" aria-hidden="true">{{ s.tone === 'ok' ? '✓' : '!' }}</span>
          <div class="jc-ov-status-text">
            <h2>{{ s.title }}</h2>
            @if (s.body) { <p class="jc-muted">{{ s.body }}</p> }
          </div>
          @if (s.action; as a) {
            <a juiceButton variant="primary" data-testid="overview-action" [routerLink]="a.route | jcLink" [queryParams]="ctx.keep(a.query ?? {})">{{ a.label }}</a>
          }
        </section>
      }
    </div>

    @if (!fresh()) {
      <juice-grid min="12rem" class="jc-ov-numbers">
        <section juiceCard class="jc-card jc-ov-number" data-testid="number-healthy">
          <h2 class="jc-muted">Healthy services</h2>
          <p class="jc-ov-value">{{ health.hasValue() ? healthy() : '—' }}@if (health.hasValue()) { <span class="jc-muted jc-small"> of {{ health.value()!.length }}</span> }</p>
        </section>
        <section juiceCard class="jc-card jc-ov-number" data-testid="number-firing">
          <h2 class="jc-muted">Firing alerts</h2>
          @if (alerts.error()) { <jc-load-error what="firing alerts" [detail]="alertsError()" (retry)="alerts.reload()" /> }
          @else {
            <p class="jc-ov-value">{{ alerts.hasValue() ? firing().length : '—' }}</p>
            @if (alerts.hasValue()) { <p class="jc-muted jc-small">{{ firingText() }}</p> }
          }
        </section>
        <section juiceCard class="jc-card jc-ov-number" data-testid="number-incidents">
          <h2 class="jc-muted">Open incidents</h2>
          @if (summaryError()) { <jc-load-error what="open incidents" [detail]="summaryError()" (retry)="summary.reload()" /> }
          @else {
            <p class="jc-ov-value">{{ summary.value()?.incidents?.open ?? '—' }}</p>
            @if (incidentsText(); as t) { <p class="jc-muted jc-small">{{ t }}</p> }
          }
        </section>
        <jc-overview-number>
          <section juiceCard class="jc-card jc-ov-number" data-testid="number-uptime">
            <h2 class="jc-muted">Service uptime, 30 days</h2>
            @if (summaryError()) { <jc-load-error what="service uptime" [detail]="summaryError()" (retry)="summary.reload()" /> }
            @else {
              <p class="jc-ov-value">{{ uptime() }}</p>
              @if (summary.value()?.uptime; as u) {
                <p class="jc-muted jc-small">{{ u.ratio === null ? 'Not enough history yet' : u.services + ' ' + (u.services | jcPlural: 'service') }}</p>
              }
            }
          </section>
        </jc-overview-number>
      </juice-grid>

      <div class="jc-ov-main">
        <section juiceCard class="jc-card" aria-labelledby="jc-ov-attention" data-testid="attention">
          <div class="jc-ov-head">
            <h2 id="jc-ov-attention">Needs your attention</h2>
            <a [routerLink]="['alerts'] | jcLink" [queryParams]="ctx.keep({ state: 'firing' })">See all</a>
          </div>
          @if (attention(); as list) {
            @for (r of list.rows; track r.key) {
              <div class="jc-ov-row" data-testid="attention-row">
                <span class="jc-ov-dot" [class]="'jc-health-' + r.state.toLowerCase()" aria-hidden="true"></span>
                <div>
                  <strong class="jc-ov-cut" [attr.title]="r.title">{{ r.title }}</strong>
                  <span class="jc-ov-cut jc-muted jc-small" [attr.title]="r.detail">{{ r.detail }}</span>
                </div>
                <a [routerLink]="r.route | jcLink" [queryParams]="ctx.keep(r.query ?? {})" [attr.aria-label]="'Open ' + r.title">Open</a>
              </div>
            } @empty { <p class="jc-muted">Nothing needs your attention.</p> }
            @if (list.more) {
              <p class="jc-more"><span class="jc-muted">The most urgent first. {{ list.more }} more:</span>
                @for (c of stateCounts(); track c.state) {
                  <a [routerLink]="['services'] | jcLink" [queryParams]="ctx.keep({ state: c.state })">{{ c.count }} {{ c.state.toLowerCase() }}</a>
                }
                @if (firing().length) { <a [routerLink]="['alerts'] | jcLink" [queryParams]="ctx.keep({ state: 'firing' })">{{ firing().length }} firing {{ firing().length | jcPlural: 'alert' }}</a> }
              </p>
            } @else if (list.rows.length) { <p class="jc-muted jc-small">The most urgent first. Nothing else needs you right now.</p> }
          }
        </section>

        <div class="jc-ov-side">
          @if (health.value(); as rows) {
            <section juiceCard class="jc-card" data-testid="service-health">
              <h2>Service health</h2>
              <jc-health-bar [health]="rows" />
            </section>
          }
          @if (!summaryMissing()) {
            <section juiceCard class="jc-card" data-testid="alerts-chart">
              <h2>Last 24 hours</h2>
              @if (summaryError()) { <jc-load-error what="alerts per hour" [detail]="summaryError()" (retry)="summary.reload()" /> }
              @else {
                <jc-chart title="Alerts per hour" [series]="series()" [markers]="markers()" [loading]="!summary.hasValue()" [format]="whole" [minInterval]="1" />
                @if (caption(); as c) { <p class="jc-muted jc-small" data-testid="chart-caption">{{ c }}</p> }
              }
            </section>
          }
          <jc-platform-summary />
        </div>
      </div>
    }

    <jc-module-slots kind="overview" />`,
})
export class OverviewPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  protected readonly tone = TONE_CLASS;
  protected readonly whole = (v: number) => String(Math.round(v));

  protected readonly health = apiResource({
    params: () => this.ctx.environment(),
    stream: ({ params }) => this.api.health({ subjectType: 'service', environment: params }).pipe(map(p => p.items)),
  });
  protected readonly alerts = apiResource({
    params: () => this.ctx.environment(),
    stream: ({ params }) => this.api.allAlerts({ state: 'firing', environment: params }).pipe(map(p => p.items)),
  });
  protected readonly summary = apiResource({ params: () => this.ctx.environment(), stream: ({ params }) => this.api.overview(params) });
  protected readonly releases = apiResource({
    params: () => this.ctx.environment(),
    stream: ({ params }) => this.api.releases({ environment: params, from: new Date(Date.now() - DAY_MS).toISOString() }),
  });

  protected readonly error = computed(() => loadErrorText(this.health.error()));
  protected readonly alertsError = computed(() => loadErrorText(this.alerts.error()));
  /** An API before 2.2 has no `/overview`: its numbers read "—", with no error. */
  protected readonly summaryMissing = computed(() => (this.summary.error() as { status?: number } | undefined)?.status === 404);
  protected readonly summaryError = computed(() => (this.summary.error() && !this.summaryMissing() ? loadErrorText(this.summary.error()) : ''));
  /** No service at all, in no environment filter: nothing has been discovered yet (a first run), so the numbers would only say 0. */
  protected readonly fresh = computed(() => this.health.hasValue() && this.health.value()!.length === 0 && !this.ctx.environment());
  /** When the health shown was read. */
  protected readonly updatedAt = computed(() => (this.health.value() ? new Date().toISOString() : null));

  protected readonly firing = computed<Alert[]>(() => this.alerts.value() ?? []);
  private readonly incidents = computed(() => this.summary.value()?.incidents.items ?? []);
  protected readonly healthy = computed(() => (this.health.value() ?? []).filter(h => h.state === 'Healthy').length);

  protected readonly status = computed(() => {
    const health = this.health.value();
    if (!health || (!this.alerts.hasValue() && !this.alerts.error())) return null;
    return overviewStatus({ health, alerts: this.alerts.value() ?? null, incidents: this.incidents(), environment: this.ctx.environment() || null });
  });
  protected readonly attention = computed(() => {
    const health = this.health.value();
    return health && (this.alerts.hasValue() || this.alerts.error()) ? attentionRows(health, this.firing(), this.incidents(), Date.now()) : null;
  });
  /** The states the list's "more" links open, worst first. */
  protected readonly stateCounts = computed(() => (['Critical', 'Unhealthy', 'Degraded', 'Offline'] as const)
    .map(state => ({ state, count: (this.health.value() ?? []).filter(h => h.state === state).length })).filter(c => c.count));

  protected readonly firingText = computed(() => {
    const critical = this.firing().filter(a => a.severity === 'Critical').length;
    const acknowledged = this.firing().filter(a => a.acknowledgedBy).length;
    return [critical ? `${critical} critical` : '', acknowledged ? `${acknowledged} acknowledged` : ''].filter(Boolean).join(' · ') || (this.firing().length ? '' : 'Nothing firing');
  });
  protected readonly incidentsText = computed(() => {
    const incidents = this.summary.value()?.incidents;
    if (!incidents) return '';
    if (!incidents.open) return 'None open';
    // A cut list may have left the oldest out; an assignee is only one incident's.
    const oldest = incidents.truncated ? undefined : incidents.items.reduce((o, i) => (Date.parse(i.createdAt) < Date.parse(o.createdAt) ? i : o), incidents.items[0]);
    const only = incidents.open === 1 ? incidents.items[0] : undefined;
    return [oldest ? `oldest ${span(oldest.createdAt, Date.now())}` : '', only ? (only.assigneeName ? `Assigned to ${only.assigneeName}` : 'Unassigned') : ''].filter(Boolean).join(' · ');
  });
  protected readonly uptime = computed(() => {
    const ratio = this.summary.value()?.uptime.ratio;
    // Rounded down: 99.996 % up must not read as 100.00 %.
    return ratio === null || ratio === undefined ? '—' : `${(Math.floor(ratio * 10_000) / 100).toFixed(2)}%`;
  });

  protected readonly series = computed<ChartSeries[]>(() => {
    const hours = this.summary.value()?.alertsPerHour ?? [];
    return [
      { name: 'Alerts fired', points: hours.map(h => ({ at: h.hour, value: h.fired })) },
      { name: 'Critical', points: hours.map(h => ({ at: h.hour, value: h.critical })) },
    ];
  });
  private readonly serviceName = computed(() => {
    const names = new Map((this.health.value() ?? []).map(h => [h.subjectId, h.subjectName]));
    return (id: string) => names.get(id);
  });
  protected readonly markers = computed<ChartMarker[]>(() => (this.releases.value()?.items ?? [])
    .map(r => ({ at: r.startedAt, kind: 'Deployment', label: `${r.toVersion} of ${this.serviceName()(r.serviceId) ?? 'a service'}` })));
  protected readonly caption = computed(() => {
    const summary = this.summary.value();
    if (!summary) return '';
    const releases = this.releases.value();
    return chartCaption(summary.alertsPerHour, this.firing(), releases?.items ?? [], releases?.truncated ?? false, this.serviceName(), Date.now());
  });
}
