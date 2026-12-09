import { LinkPipe } from '../core/options';
import { JuiceGrid } from '@juice-js/layout';
import { JuiceCard } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { apiResource } from '../shared/resource';
import { RouterLink } from '@angular/router';
import { map } from 'rxjs';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { HealthState } from '../core/models';
import { ReasonPipe, SubjectPipe, TimeText, PluralPipe } from '../shared/format';
import { ContextBar, HealthBadge } from '../shared/ui';
import { SeverityBadge } from '../shared/severity';
import { loadErrorText, Loading } from '../shared/telemetry';
import { PlatformPanel } from '../shared/platform-panel';
import { LoadError } from '../shared/load-error';
import { ModuleSlots } from '../modules/module-slots';

const ORDER: HealthState[] = ['Critical', 'Unhealthy', 'Degraded', 'Offline', 'Unknown', 'Healthy'];

/** How many rows each list shows: the overview orients, the alerts and services pages list everything. */
const SHOWN = 10;

/**
 * Where an investigation starts (Console requirements §4, §21 step 1): what is firing and which services are not
 * healthy, each one click from its service page. Orientation, not a dashboard.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PluralPipe, JuiceGrid, JuiceCard, LinkPipe, RouterLink, ContextBar, HealthBadge, SeverityBadge, TimeText, PlatformPanel, ModuleSlots, LoadError, SubjectPipe, Loading],
  template: `
    <jc-context-bar><h1>Overview</h1></jc-context-bar>
    @if (health.isLoading() || alerts.isLoading()) { <jc-loading [refresh]="health.hasValue()" /> }

    @if (health.error()) {
      <section juiceCard class="jc-card"><jc-load-error what="service health" [detail]="error()" (retry)="health.reload()" /></section>
    } @else if (health.isLoading() || (health.hasValue() && !fresh())) {
      <section aria-labelledby="jc-health-title" [attr.aria-busy]="health.hasValue() ? null : 'true'">
        <div role="status" data-testid="health-stale-banner">
          @if (staleSince(); as since) {
            <p class="jc-stale-banner jc-small">Health data is stale: last evaluated <jc-time [at]="since" precision="minute" />. Counts below may be out of date.</p>
          }
        </div>
        <h2 id="jc-health-title" class="jc-small jc-muted" data-testid="service-health-title">Service health</h2>
        <juice-grid min="8rem" class="jc-tiles" [class.jc-tiles-stale]="!!staleSince()">
          @for (s of order; track s) {
            <a juiceCard class="jc-card jc-tile" [attr.data-state]="s" [class.jc-tile-zero]="!counts()[s]"
              [class.jc-tile-alarm]="(s === 'Critical' || s === 'Unhealthy') && !!counts()[s]"
              [routerLink]="['services'] | jcLink" [queryParams]="ctx.keep({ state: s })">
              <jc-health [state]="s" />
              <strong class="jc-tile-count">{{ health.hasValue() ? (counts()[s] ?? 0) : '–' }}</strong>
              <span class="jc-tile-label jc-muted">{{ (counts()[s] ?? 0) | jcPlural: 'service' }}</span>
            </a>
          }
        </juice-grid>
      </section>
    }

    <section juiceCard class="jc-card">
      <div class="jc-row">
        <h2>Firing alerts @if (firing().length) { <span class="jc-muted">({{ firing().length }} firing@if (criticalCount()) { · {{ criticalCount() }} critical severity})</span> }</h2>
        @if (firing().length) { <a [routerLink]="['alerts'] | jcLink" [queryParams]="ctx.keep({ state: 'firing' })">All firing alerts</a> }
      </div>
      @if (alerts.error()) {
        <jc-load-error what="firing alerts" [detail]="alertsError()" (retry)="alerts.reload()" />
      } @else if (!alerts.hasValue()) {
        <div class="jc-reserve-rows" aria-hidden="true"></div>
      } @else {
        @for (a of firingShown(); track a.id) {
          <div class="jc-list-row">
            <jc-severity [severity]="a.severity" />
            <a [routerLink]="['alerts', a.id] | jcLink" [queryParams]="ctx.keep()">{{ a.rule }}</a>
            <span [attr.title]="a.subjectKey">{{ a.subjectKey | jcSubject }}</span>
            <span class="jc-muted">fired <jc-time [at]="a.firedAt" mode="relative" />@if (a.acknowledgedBy) { · acknowledged by {{ a.acknowledgedBy }} }</span>
          </div>
        } @empty { <p class="jc-muted">Nothing firing.</p> }
        @if (firing().length > shown) {
          <p class="jc-more"><span class="jc-muted">Critical first, then the newest; {{ firing().length - shown }} more.</span>
            <a [routerLink]="['alerts'] | jcLink" [queryParams]="ctx.keep({ state: 'firing' })">See all {{ firing().length }}</a></p>
        }
      }
    </section>

    @if (!health.hasValue() && !health.error()) {
      <section juiceCard class="jc-card" aria-hidden="true"><h2>Services needing attention</h2><div class="jc-reserve-rows"></div></section>
    }
    @if (fresh()) {
    <section juiceCard class="jc-card" data-testid="overview-first-run">
      <h2>Waiting for first telemetry (about 2 min)</h2>
      <p class="jc-muted">No health data yet. A service appears here about 2 minutes after its first span.</p>
    </section>
    } @else if (health.hasValue()) {
    <section juiceCard class="jc-card">
      <h2>Services needing attention @if (attention().length) { <span class="jc-muted">({{ attention().length }})</span> }</h2>
      @for (h of attention().slice(0, shown); track h.subjectId + h.environment) {
        <div class="jc-list-row">
          <jc-health [state]="h.state" [stale]="h.stale" />
          <a [routerLink]="['services', h.subjectId] | jcLink" [queryParams]="ctx.keep({ env: h.environment })">{{ h.subjectName }}</a>
          <span class="jc-muted">{{ h.environment }}</span>
          <span>{{ h.reasons.slice(0, 3).map(reason).join(' · ') }}</span>
          <span class="jc-muted">since <jc-time [at]="h.since" mode="relative" /></span>
        </div>
      } @empty { <p class="jc-muted">Every evaluated service is healthy.</p> }
      @if (attention().length > shown) {
        <p class="jc-more"><span class="jc-muted">The worst first; {{ attention().length - shown }} more. The counts above open each state's list:</span>
          @for (s of order; track s) { @if (s !== 'Healthy' && counts()[s]) {
            <a [routerLink]="['services'] | jcLink" [queryParams]="ctx.keep({ state: s })">{{ counts()[s] }} {{ s.toLowerCase() }}</a>
          } }</p>
      }
    </section>
    }

    <jc-platform-panel />
    <jc-module-slots kind="overview" />`,
})
export class OverviewPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  protected readonly order = ORDER;
  protected readonly shown = SHOWN;
  private readonly reasonPipe = new ReasonPipe();
  protected readonly reason = (r: string) => this.reasonPipe.transform(r);

  protected readonly health = apiResource({
    params: () => this.ctx.environment(),
    stream: ({ params }) => this.api.health({ subjectType: 'service', environment: params }).pipe(map(p => p.items)),
  });
  protected readonly alerts = apiResource({
    params: () => this.ctx.environment(),
    stream: ({ params }) => this.api.allAlerts({ state: 'firing', environment: params }).pipe(map(p => p.items)),
  });
  protected readonly error = computed(() => loadErrorText(this.health.error()));
  /** No service at all, in no environment filter: nothing has been discovered yet (a first run), so the cards would only say 0 and the list "healthy". */
  protected readonly fresh = computed(() => this.health.hasValue() && this.health.value()!.length === 0 && !this.ctx.environment());
  protected readonly alertsError = computed(() => loadErrorText(this.alerts.error()));
  /** Critical first, then the newest. */
  protected readonly firing = computed(() => [...(this.alerts.value() ?? [])].sort((a, b) =>
    Number(b.severity === 'Critical') - Number(a.severity === 'Critical')
    || (b.firedAt ?? '').localeCompare(a.firedAt ?? '')));
  protected readonly firingShown = computed(() => this.firing().slice(0, SHOWN));
  protected readonly criticalCount = computed(() => this.firing().filter(a => a.severity === 'Critical').length);
  protected readonly counts = computed(() => {
    const counts: Partial<Record<HealthState, number>> = {};
    for (const h of this.health.value() ?? []) counts[h.state] = (counts[h.state] ?? 0) + 1;
    return counts;
  });
  /** The newest evaluation when every health row is stale (the platform's health pass has stopped, as `platform-health-stalled` reports), else null. */
  protected readonly staleSince = computed(() => {
    const rows = this.health.value() ?? [];
    if (!rows.length || !rows.every(h => h.stale)) return null;
    return rows.reduce((newest, h) => (Date.parse(h.evaluatedAt) > Date.parse(newest) ? h.evaluatedAt : newest), rows[0].evaluatedAt);
  });
  protected readonly attention = computed(() => (this.health.value() ?? [])
    .filter(h => h.state !== 'Healthy')
    .sort((a, b) => ORDER.indexOf(a.state) - ORDER.indexOf(b.state)));
}
