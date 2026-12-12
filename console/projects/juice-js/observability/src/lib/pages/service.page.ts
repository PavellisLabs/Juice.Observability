import { JuiceScrollRegion } from '@juice-js/layout';
import { LinkPipe, OBSERVABILITY_CAN_ADMIN, ObservabilityLinks } from '../core/options';
import { InlineConfirm } from '../shared/confirm';
import { ChangeDetectionStrategy, Component, ElementRef, computed, effect, inject, input, linkedSignal, signal, untracked, viewChild } from '@angular/core';
import { LiveRefresh, newOnTicks } from '../shared/live';
import { NewRows } from '../shared/new-rows';
import { apiResource } from '../shared/resource';
import { JuiceBadge, JuiceButton, JuiceInput, JuiceTable, JuiceTableScroll, JuiceTruncate, JuiceCard, JuiceTab, JuiceTabs } from '@juice-js/ui';
import { Router, RouterLink } from '@angular/router';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, map, of, tap } from 'rxjs';
import { DurationPipe, PercentPipe, ReasonPipe, TimeText } from '../shared/format';
import { LoadError } from '../shared/load-error';
import { ConfidenceBadge, ContextBar, HealthBadge } from '../shared/ui';
import { LogTable, MetricExplorer, ServiceStatsCharts, TraceTable, loadErrorText, problemText, Loading } from '../shared/telemetry';
import { ReleaseList } from '../shared/releases';
import { ModuleSlots } from '../modules/module-slots';
import { EvidenceSections } from '../shared/evidence-sections';
import { SeverityBadge } from '../shared/severity';
import { relationText } from './topology.page';
import { Alert } from '../core/models';

const OPERATION_GROUPS = [
  { key: 'request', title: 'Requests', count: 'Requests' },
  { key: 'message', title: 'Messages', count: 'Messages' },
  { key: 'background', title: 'Background', count: 'Runs' },
] as const;
const TABS = ['overview', 'operations', 'dependencies', 'traces', 'logs', 'metrics', 'releases'] as const;
/** The days without telemetry after which an admin can forget a service (ServiceRetirement.UnusedAfter). */
const UNUSED_DAYS = 7;

/**
 * One service across its environments (Console requirements §8): health with reasons, instances, operations,
 * dependencies, traces, logs and metrics, without leaving the service. The tab and the selected operation are in the
 * URL, so the investigation can be shared and the back button returns to it.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  // Live while the time range is relative: every read below and in the tabs refreshes in place.
  providers: [LiveRefresh],
  imports: [JuiceButton, JuiceTable, JuiceCard, LinkPipe, RouterLink, JuiceTabs, JuiceTab, ContextBar, ReleaseList, HealthBadge, ConfidenceBadge, TraceTable, LogTable, MetricExplorer, ServiceStatsCharts, TimeText, DurationPipe, PercentPipe, ReasonPipe, ModuleSlots, EvidenceSections, LoadError, SeverityBadge, Loading, InlineConfirm, NewRows, JuiceBadge, JuiceInput, JuiceTableScroll, JuiceTruncate, JuiceScrollRegion],
  template: `
    <jc-context-bar>
      <a [routerLink]="['services'] | jcLink" [queryParams]="ctx.keep()" class="jc-crumb">Services</a>
      <span class="jc-crumb-sep">›</span>
      <h1 #title tabindex="-1">{{ service.value()?.key ?? '…' }}</h1>
      @if (service.value()?.signalPacks?.includes('juice')) { <span class="jc-badge jc-health-none" data-testid="service-juice" title="Sends Juice signals: the Juice rule templates and outbox figures apply">Juice</span> }
      @for (l of service.value()?.links ?? []; track l.url) { <a juiceButton variant="ghost" [href]="l.url" target="_blank" rel="noopener">{{ l.title }} ↗</a> }
      @if (liveState() === 'paused') {
        <!-- A fixed range came from a link: the way back to live (the time picker has no custom window to undo). -->
        <button type="button" class="jc-link-button jc-live-state jc-small" data-testid="service-live" data-state="paused" [title]="liveSentence()" (click)="resumeLive()">Resume live</button>
      } @else {
      <span class="jc-live-state jc-small" [class.jc-live-on]="live.on()" [class.jc-live-failed]="liveState() === 'failed'" role="status" data-testid="service-live"
        [attr.data-state]="liveState()" [attr.title]="liveSentence()"><span aria-hidden="true">{{ liveText() }}</span><span class="jc-sr-only">{{ liveSentence() }}</span></span>
      }
    </jc-context-bar>
    <p class="jc-sr-only" aria-live="polite" data-testid="service-live-change">{{ announcement() }}</p>
    @if (service.isLoading()) { <jc-loading [refresh]="service.hasValue()" /> }
    @if (service.error()) { <jc-load-error what="the service" [detail]="error()" (retry)="service.reload()" /> }

    @if (service.value(); as s) {
      @if (s.retiredAt) {
        <div class="jc-notice" data-testid="service-retired-notice">
          <p><strong>Retired <jc-time [at]="s.retiredAt" mode="relative" /></strong>, with no telemetry since <jc-time [at]="s.lastSeen" mode="relative" />. It isn't evaluated, and the
            Services list and topology leave it out unless asked. Telemetry from it brings it back.</p>
        </div>
      }
      <!-- Side by side when there is room, stacked below it. -->
      <div class="jc-svc-top"><div class="jc-svc-top-grid">
      <h2 class="jc-sr-only">Health by environment</h2>
      <div class="jc-health-strip">
        @for (h of health(); track h.environment) {
          <div juiceCard class="jc-card jc-health-card" [class.jc-selected]="h.environment === ctx.environment()">
            <div class="jc-row"><strong>{{ h.environment ?? 'no environment' }}</strong><jc-health [state]="h.state" [stale]="h.stale" /></div>
            <ul class="jc-reasons">
              @for (r of h.reasons; track r) {
                <li>
                  @if (dependencyOf(r); as dep) {
                    {{ r | reason }} — <a class="jc-text-link" [routerLink]="['services', dep.id] | jcLink" [queryParams]="ctx.keep()">open</a>
                  } @else { {{ r | reason }} }
                </li>
              }
            </ul>
            <div class="jc-muted jc-small">since <jc-time [at]="h.since" mode="relative" /> · evaluated <jc-time [at]="h.evaluatedAt" mode="relative" /></div>
            @if (h.environment && h.environment !== ctx.environment()) {
              <button juiceButton variant="ghost" (click)="ctx.set({ env: h.environment })">Investigate {{ h.environment }}</button>
            }
          </div>
        } @empty { <p class="jc-muted">{{ s.retiredAt ? 'Not evaluated while retired.' : 'No health evaluated yet: no data.' }}</p> }
      </div>

      <section juiceCard class="jc-card" data-testid="service-alerts">
        <h2>Firing alerts @if (alerts.hasValue() && !alerts.error()) { <span class="jc-muted" data-testid="service-alerts-count">({{ firing().length - resolved().size + newAlerts() }})</span> }</h2>
        @if (alerts.error()) {
          <jc-load-error what="firing alerts" [detail]="alertsError()" (retry)="alerts.reload()" />
        } @else if (alerts.hasValue()) {
          <juice-scroll-region label="Firing alerts">
          @for (a of firing(); track a.id) {
            <div class="jc-list-row jc-svc-alert" data-testid="service-alert">
              <jc-severity [severity]="a.severity" />
              <!-- With the environment beside it, the rule keeps 10ch and the environment gives way first (#464); the binding outranks
                   juiceTruncate's own min-inline-size: 0. -->
              <a [routerLink]="['alerts', a.id] | jcLink" [queryParams]="ctx.keep()" [juiceTruncate]="a.rule + ' · ' + (a.environment ?? '—')"
                [style.min-inline-size]="ctx.environment() ? null : '10ch'">{{ a.rule }}</a>
              <!-- The page's environment filter names it already: a row repeats it only when all are shown, so the rule keeps the room. -->
              @if (!ctx.environment()) { <span class="jc-muted jc-svc-env">{{ a.environment ?? '—' }}</span> }
              <span class="jc-muted">fired <jc-time [at]="a.firedAt" mode="relative" /></span>
              <!-- Always laid out, hidden until resolved: the row keeps its height when the badge appears. -->
              <juice-badge tone="ok" [class.jc-reserved]="!resolved().has(a.id)" [attr.data-testid]="resolved().has(a.id) ? 'service-alert-resolved' : null">Resolved</juice-badge>
            </div>
          } @empty {
            <!-- Kept laid out while a new alert waits behind "show", so the card doesn't move. -->
            <p class="jc-muted" [class.jc-reserved]="newAlerts()">No firing alerts.</p>
          }
          </juice-scroll-region>
          <!-- The line under the list: what fired since, while live; else the way to all of them on the Alerts page (#464). -->
          @if (live.on()) { <jc-new-rows [count]="newAlerts()" [cap]="200" [noun]="['firing alert', 'firing alerts']" testid="alerts-new" (show)="alerts.reload()" /> }
          @else if (firing().length) {
            <a class="jc-text-link jc-svc-all-alerts" data-testid="service-alerts-all" [routerLink]="['alerts'] | jcLink"
              [queryParams]="ctx.keep({ state: 'firing', service: id() })">All {{ firing().length }} in Alerts</a>
          }
        } @else { <div class="jc-reserve-rows" aria-hidden="true"></div> }
      </section>
      </div></div>

      <p class="jc-actions-row"><a juiceButton [routerLink]="['timeline'] | jcLink" [queryParams]="ctx.keep({ service: id() })" data-testid="service-timeline">Timeline</a></p>
      <juice-tabs label="Service" [selected]="current()" (selectedChange)="openTab($event)">
        <juice-tab value="overview" label="Overview">
          @if (current() === 'overview') {
            <jc-service-stats [query]="{ serviceId: id() }" />
            <h3>Instances</h3>
            <juice-table-scroll label="Instances"><table juiceTable class="jc-table">
              <thead><tr><th>Instance</th><th>Environment</th><th>Health</th><th>Version</th><th>State</th><th>Last seen</th><th><span class="jc-sr-only">Links</span></th></tr></thead>
              <tbody>
                @for (i of instances(); track i.id) {
                  <tr>
                    <td>{{ i.instanceKey }}@if (i.scraped) { <span class="jc-muted jc-small" title="A Prometheus scrape target: no process of this service reports its host"> (scrape target)</span> } @else if (i.keySource !== 'Observed') { <span class="jc-muted jc-small" title="No service.instance.id: derived from host and process"> (derived)</span> }@if (i.scrapeTarget) { <span class="jc-muted jc-small"> · metrics: scrape {{ i.scrapeTarget }}</span> }</td>
                    <td>{{ i.environment }}</td>
                    <td><jc-health [state]="i.health" /></td>
                    <td>{{ i.serviceVersion ?? '—' }}</td>
                    <td>{{ i.state }}</td>
                    <td><jc-time [at]="i.lastSeen" mode="relative" /></td>
                    <td class="jc-nowrap">
                      <a [routerLink]="[]" [queryParams]="ctx.keep({ tab: 'traces', instance: i.id })">traces</a> ·
                      <a [routerLink]="[]" [queryParams]="ctx.keep({ tab: 'logs', instance: i.id })">logs</a>
                      @if (i.hostResourceId) { · <a [routerLink]="['resources', i.hostResourceId] | jcLink" [queryParams]="ctx.keep()">host</a> }
                    </td>
                  </tr>
                } @empty { <tr><td colspan="7" class="jc-muted">No instances.</td></tr> }
              </tbody>
            </table></juice-table-scroll>
          }
        </juice-tab>

        <juice-tab value="operations" label="Operations">
          @if (current() === 'operations') {
            @if (operations.isLoading()) { <jc-loading [refresh]="operations.hasValue()" /> }
            @for (g of groups(); track g.key) {
              <details class="jc-op-group" [open]="g.key !== 'background' || backgroundOpen()" (toggle)="g.key === 'background' && backgroundOpen.set($any($event.target).open)" [attr.data-testid]="'operations-' + g.key">
                <summary><h3>{{ g.title }} <span class="jc-muted">({{ g.rows.length === g.all ? g.all : g.rows.length + " of " + g.all }})</span></h3></summary>
                @if (g.key === 'background' && g.all) {
                  <label class="jc-op-filter">Filter by name <input juiceInput type="search" [value]="backgroundFilter()" (input)="backgroundFilter.set($any($event.target).value)" data-testid="background-filter"></label>
                  <p class="jc-sr-only" role="status">{{ backgroundFilter().trim() ? g.rows.length + " of " + g.all + " background operations match." : "" }}</p>
                }
                @if (g.rows.length) {
            <juice-table-scroll [label]="g.title">
            <table juiceTable class="jc-table">
              <thead><tr><th>Operation</th><th>Kind</th><th juiceNum>{{ g.count }}</th><th juiceNum title="Average over the selected time range. The chart shows each moment, so a burst reads higher there.">Avg/s</th><th juiceNum>Errors</th><th juiceNum>p50</th><th juiceNum>p95</th><th juiceNum>p99</th><th>Last seen</th><th><span class="jc-sr-only">Links</span></th></tr></thead>
              <tbody>
                @for (o of g.rows; track o.name + o.kind) {
                  <!-- A span with no name can't be asked for by name (an empty op is no filter): its row is shown, not selectable, and links nowhere. -->
                  <tr [class.jc-clickable]="!!o.name" [class.jc-selected]="!!o.name && o.name === operation()" [attr.aria-current]="(!!o.name && o.name === operation()) || null"
                      [attr.tabindex]="o.name ? 0 : null" data-testid="operation-row"
                      (click)="select(o.name, $event)" (keydown.enter)="select(o.name, $event)" (keydown.space)="select(o.name, $event)">
                    <td class="jc-op-name">@if (o.name) { <a [routerLink]="[]" [queryParams]="traces(o.name)" data-testid="operation-traces" juiceTruncate>{{ o.name }}</a> }
                      @else { <span class="jc-muted" data-testid="operation-nameless">(no name)</span> }</td>
                    <td>{{ o.kind }}</td>
                    <td juiceNum>{{ o.count }}</td>
                    <td juiceNum>{{ o.requestsPerSecond.toFixed(2) }}</td>
                    <td juiceNum [class.jc-bad]="o.errorRate >= 0.05">{{ o.errorRate | percent2 }}</td>
                    <td juiceNum>{{ o.p50Ms | duration }}</td><td juiceNum>{{ o.p95Ms | duration }}</td><td juiceNum>{{ o.p99Ms | duration }}</td>
                    <td><jc-time [at]="o.lastSeen" mode="relative" /></td>
                    <td class="jc-nowrap">@if (o.name) {
                      <a [routerLink]="[]" [queryParams]="traces(o.name, { status: 'error' })">error traces</a> ·
                      <a [routerLink]="[]" [queryParams]="traces(o.name, { slow: o.p95Ms })">slow traces</a>
                    }</td>
                  </tr>
                }
              </tbody>
            </table>
            </juice-table-scroll>
                } @else { <p class="jc-muted">{{ g.all ? 'No names match the filter.' : 'None in this window.' }}</p> }
              </details>
            }
            @if (operation(); as op) {
              <h3>{{ op }}</h3>
              <jc-service-stats [query]="{ serviceId: id(), operation: op }" [runs]="selectedGroup() === 'background'" />
            }
          }
        </juice-tab>

        <juice-tab value="dependencies" label="Dependencies">
          @if (current() === 'dependencies') {
            <h3>Calls and uses</h3>
            <juice-table-scroll label="Calls and uses"><table juiceTable class="jc-table">
              <thead><tr><th>Target</th><th>Relation</th><th>Evidence</th><th juiceNum>Spans seen</th><th>Last seen</th><th><span class="jc-sr-only">Links</span></th></tr></thead>
              <tbody>
                @for (d of downstream(); track d.edge.id) {
                  <tr>
                    <td><a [routerLink]="d.link" [queryParams]="ctx.keep()">{{ d.name }}</a>&nbsp;<span class="jc-muted jc-small">{{ d.type }}</span></td>
                    <td>{{ relation(d.edge.relation) }}</td>
                    <td><jc-confidence [confidence]="d.edge.confidence" /></td>
                    <td juiceNum>{{ d.edge.spanCount }}</td>
                    <td><jc-time [at]="d.edge.lastSeen" mode="relative" /></td>
                    <td><a [routerLink]="['topology'] | jcLink" [queryParams]="ctx.keep({ edge: d.edge.id })">evidence</a> ·
                        <a [routerLink]="[]" [queryParams]="ctx.keep({ tab: 'traces', dependency: d.edge.id })">traces</a></td>
                  </tr>
                } @empty { <tr><td colspan="6" class="jc-muted">No downstream dependencies seen.</td></tr> }
              </tbody>
            </table></juice-table-scroll>
            <h3>Called by</h3>
            <juice-table-scroll label="Called by"><table juiceTable class="jc-table">
              <tbody>
                @for (d of upstream(); track d.edge.id) {
                  <tr><td><a [routerLink]="d.link" [queryParams]="ctx.keep()">{{ d.name }}</a></td><td>{{ relation(d.edge.relation) }}</td>
                      <td><jc-confidence [confidence]="d.edge.confidence" /></td><td><jc-time [at]="d.edge.lastSeen" mode="relative" /></td>
                      <td><a [routerLink]="['topology'] | jcLink" [queryParams]="ctx.keep({ edge: d.edge.id })">evidence</a></td></tr>
                } @empty { <tr><td class="jc-muted">No callers seen.</td></tr> }
              </tbody>
            </table></juice-table-scroll>
          }
        </juice-tab>

        <juice-tab value="traces" label="Traces">
          @if (current() === 'traces') {
            <div class="jc-filters">
              @for (f of traceFilters(); track f.label) { <span class="jc-chip">{{ f.label }} <a [routerLink]="[]" [queryParams]="f.clear" queryParamsHandling="merge" [attr.aria-label]="'Remove ' + f.label">×</a></span> }
            </div>
            <jc-trace-table [query]="traceQuery()" />
          }
        </juice-tab>

        <juice-tab value="logs" label="Logs">
          @if (current() === 'logs') { <jc-log-table [query]="{ serviceId: id(), instanceId: instanceFilter() }" /> }
        </juice-tab>

        <juice-tab value="metrics" label="Metrics">
          @if (current() === 'metrics') { <jc-metric-explorer [scope]="{ serviceId: id(), instanceId: instanceFilter() }" /> }
        </juice-tab>

        <juice-tab value="releases" label="Releases">
          @if (current() === 'releases') { <jc-release-list [serviceId]="id()" /> }
        </juice-tab>
      </juice-tabs>
    }
    <jc-module-slots kind="service" [subjectId]="id()" />
    <jc-evidence-sections target="service" [subjectId]="id()" />
    <!-- Last on the page (lead, 10 Dec): an admin's irreversible action, its reason beside the button. -->
    @if (service.value(); as s) {
      @if (admin()) {
        <div class="jc-small jc-forget" data-testid="service-forget-area">
          <jc-confirm #forgetConfirm label="Forget service" testid="service-forget" [confirmLabel]="'Forget ' + s.key" keepLabel="Cancel" [busy]="forgetting()"
            [danger]="true" [disabled]="!unused(s)" [describedBy]="unused(s) ? null : 'service-forget-why'"
            [question]="'Forget ' + s.key + ' with its instances, dependencies, health history and learned baselines? This can\\'t be undone.'" (confirmed)="forget()" />
          @if (!unused(s)) {
            <span id="service-forget-why" class="jc-muted jc-forget-why" data-testid="service-forget-why">Sent telemetry <jc-time [at]="s.lastSeen" mode="relative" />.
              A service can be forgotten after {{ unusedDays }} days without telemetry.</span>
          } @else {
            <span class="jc-muted jc-forget-why">Rules, alerts, incidents and the audit log stay; telemetry seen later makes it a new service.
              @if (scopedRules(); as n) {
                <a class="jc-text-link" [routerLink]="['rules'] | jcLink" [queryParams]="ctx.keep({ service: s.key })" data-testid="service-forget-rules">{{ n }} {{ n === 1 ? 'rule is' : 'rules are' }} scoped only to this service</a>.
              }</span>
          }
          <span class="jc-error" role="alert" data-testid="service-forget-error">{{ forgetError() }}</span>
        </div>
      }
    }`,
})
export class ServicePage {
  protected readonly relation = relationText;
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly links = inject(ObservabilityLinks);
  protected readonly live = inject(LiveRefresh);

  readonly id = input.required<string>();
  readonly tab = input<string>();
  readonly op = input<string>();
  readonly status = input<string>();
  readonly slow = input<string>();
  /** With `op`: only traces where that operation is the entry span (set by the Operations tab's links). */
  readonly entry = input<string>();
  readonly instance = input<string>();
  readonly dependency = input<string>();

  /** The tab on display: the URL's, or the first. */
  protected readonly current = computed(() => (TABS as readonly string[]).includes(this.tab() ?? '') ? this.tab()! : TABS[0]);
  protected readonly operation = computed(() => this.op() ?? null);
  protected readonly instanceFilter = computed(() => this.instance() ?? null);

  protected readonly service = apiResource({ params: () => this.id(), stream: ({ params }) => this.api.resource(params), live: this.live });
  // The whole environment's graph: refreshed only while the Dependencies tab shows it; the reason links use the last read.
  protected readonly topology = apiResource({ params: () => this.ctx.environment(), stream: ({ params }) => this.api.topology(params || null),
    live: this.live, liveWhile: () => this.current() === 'dependencies' });
  protected readonly operations = apiResource({
    // Read on the Operations tab only, afresh each time it opens.
    params: () => (this.current() === 'operations' ? { id: this.id(), env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() } : undefined),
    stream: ({ params }) => this.api.operations({ serviceId: params.id, environment: params.env, ...this.ctx.window(), limit: 200 }),
    live: this.live,
  });
  /** Background (polls, SQL, jobs) starts collapsed: it can hold hundreds of names. */
  protected readonly backgroundOpen = signal(false);
  protected readonly backgroundFilter = signal('');
  /** The group of the selected operation, so a background one's chart counts runs, not requests. */
  protected readonly selectedGroup = computed(() => this.operations.value()?.items.find(o => o.name === this.operation())?.group ?? null);
  /** The operations as requests, messages and background, in that order; background narrowed by its name filter. */
  protected readonly groups = computed(() => {
    const items = this.operations.value()?.items ?? [];
    const filter = this.backgroundFilter().trim().toLowerCase();
    return OPERATION_GROUPS.map(({ key, title, count }) => {
      const all = items.filter(o => o.group === key);
      const rows = key === 'background' && filter ? all.filter(o => o.name.toLowerCase().includes(filter)) : all;
      return { key, title, count, all: all.length, rows };
    });
  });

  protected readonly error = computed(() => loadErrorText(this.service.error()));

  /** The tenant's id, so a different tenant reads the alerts afresh and none of the last one's rows stay. */
  private readonly tenantId = toSignal(this.api.tenant$.pipe(map(t => t.id), catchError(() => of(null))));
  /** This service's firing alerts in the selected environment: the API filters by subject (#390), not the page. */
  private firingQuery() { return { state: 'firing', environment: this.ctx.environment(), subjectType: 'service', subjectId: this.id() }; }
  protected readonly alerts = apiResource({
    params: () => ({ ...this.firingQuery(), tenant: this.tenantId() }),
    stream: ({ params: { tenant: _, ...query } }) => this.api.allAlerts(query).pipe(map(p => p.items)),
  });
  protected readonly alertsError = computed(() => loadErrorText(this.alerts.error()));
  protected readonly firing = computed(() => [...(this.alerts.value() ?? [])]
    .sort((a, b) => Number(b.severity === 'Critical') - Number(a.severity === 'Critical') || (b.firedAt ?? '').localeCompare(a.firedAt ?? '')));
  /** Shown alerts a refresh no longer finds firing: marked Resolved in place (and announced), so their rows don't move. */
  protected readonly resolved = linkedSignal<Alert[], ReadonlySet<string>>({ source: this.firing, computation: () => new Set() });
  /** On a live page, alerts fired since: offered on the card's reserved line, so the tabs below never move. */
  protected readonly newAlerts = newOnTicks(this.live, this.firing, a => a.firedAt ?? '',
    () => this.api.allAlerts(this.firingQuery()).pipe(map(p => p.items), tap(items => this.markResolved(items))), null);
  private markResolved(firing: Alert[]): void {
    const now = new Set(firing.map(a => a.id)), was = this.resolved();
    const gone = this.firing().filter(a => !now.has(a.id));
    const fresh = gone.filter(a => !was.has(a.id));
    if (fresh.length) this.announcement.set(fresh.map(a => `Alert ${a.rule}${a.environment ? ' in ' + a.environment : ''} resolved.`).join(' '));
    if (fresh.length || gone.length !== was.size) this.resolved.set(new Set(gone.map(a => a.id)));
  }
  private readonly canAdmin = inject(OBSERVABILITY_CAN_ADMIN);
  protected readonly admin = () => this.canAdmin();
  protected readonly unusedDays = UNUSED_DAYS;
  protected readonly forgetting = signal(false);
  protected readonly forgetError = signal('');
  private readonly forgetConfirm = viewChild<InlineConfirm>('forgetConfirm');
  private readonly title = viewChild.required<ElementRef<HTMLElement>>('title');
  /** The rules scoped to this service alone (they stay when it is forgotten): read for admins only. */
  private readonly rules = apiResource({ params: () => (this.admin() && this.service.value()?.key) || undefined, stream: () => this.api.rules() });
  protected readonly scopedRules = computed(() => (this.rules.value()?.items ?? []).filter(r => r.definition['service'] === this.service.value()?.key).length);
  protected readonly health = computed(() => (this.service.value()?.health ?? []).filter(h => h.subjectType === 'service'));

  protected readonly liveError = computed(() => (this.live.failure() ? loadErrorText(this.live.failure()) : ''));
  /** A short label in a fixed slot, so the header never reflows; the full sentence for screen readers and the tooltip. */
  protected readonly liveState = computed(() => !this.live.on() ? 'paused' : this.liveError() ? 'failed' : 'live');
  protected readonly liveText = computed(() => ({ paused: 'Paused', failed: 'Retrying', live: 'Live' })[this.liveState()]);
  protected readonly liveSentence = computed(() => ({
    paused: 'Paused: a fixed time range doesn\'t refresh.',
    failed: `Live, but the last refresh failed: ${this.liveError()} Trying again in 15 seconds.`,
    live: 'Live: refreshes every 15 seconds.',
  })[this.liveState()]);
  /** Back from a fixed range to the relative one (the last hour unless the link set another). */
  protected resumeLive() {
    this.ctx.set({ from: null, to: null });
    // The button goes with the fixed range: focus stays on the page, and the change is said.
    this.title().nativeElement.focus();
    this.announcement.set('Live again: refreshes every 15 seconds.');
  }
  /** Said politely when a refresh changes the service's health; not on the first read, another service or environment. */
  protected readonly announcement = signal('');
  private seen = { id: '', states: new Map<string | null, string>() };
  constructor() {
    effect(() => {
      const id = this.id(), env = this.ctx.environment(), health = this.health();
      untracked(() => {
        const was = this.seen.id === id ? this.seen.states : new Map<string | null, string>();
        const changed = health.filter(h => (!env || h.environment === env) && was.has(h.environment) && was.get(h.environment) !== h.state);
        if (changed.length) {
          const key = this.service.value()?.key ?? 'The service';
          this.announcement.set(changed.map(h => `${key}${h.environment ? ' in ' + h.environment : ''} is now ${h.state}.`).join(' '));
        }
        this.seen = { id, states: new Map(health.map(h => [h.environment, h.state])) };
      });
    });
  }
  protected readonly instances = computed(() => {
    const env = this.ctx.environment();
    return (this.service.value()?.instances ?? []).filter(i => !env || i.environment === env);
  });

  private readonly nodes = computed(() => new Map((this.topology.value()?.nodes ?? []).map(n => [n.id, n])));
  private edgesWhere(match: 'source' | 'target') {
    const other = match === 'source' ? 'target' : 'source';
    return (this.topology.value()?.edges ?? []).filter(e => e[match] === this.id()).map(edge => {
      const node = this.nodes().get(edge[other]);
      return {
        edge, name: node?.displayName ?? edge[other], type: node?.type ?? '',
        link: this.links.to(node?.type === 'service' ? 'services' : 'resources', edge[other]),
      };
    });
  }
  protected readonly downstream = computed(() => this.edgesWhere('source'));
  protected readonly upstream = computed(() => this.edgesWhere('target'));

  /** `dependency_failed:shop/payments` links to that service when it is in the topology. */
  dependencyOf(reason: string) {
    const name = reason.match(/^(?:critical_)?dependency_(?:failed|unknown):(.+)$/)?.[1];
    if (!name) return null;
    const node = [...this.nodes().values()].find(n => n.type === 'service' && (n.displayName === name || name.endsWith(`/${n.displayName}`)));
    return node ? { id: node.id } : null;
  }

  protected readonly traceQuery = computed(() => ({
    serviceId: this.id(), operation: this.op(), entry: this.op() && this.entry() ? true : undefined, status: this.status(), minDurationMs: this.slow(),
    instanceId: this.instance(), dependencyId: this.dependency(),
  }));
  /** The trace filters in effect, each removable on its own. */
  protected readonly traceFilters = computed(() => {
    const filters: { label: string; clear: Record<string, null> }[] = [];
    if (this.op()) filters.push({ label: `operation: ${this.op()}${this.entry() ? ' (entry)' : ''}`, clear: { op: null, entry: null } });
    if (this.status()) filters.push({ label: `status: ${this.status()}`, clear: { status: null } });
    if (this.slow()) filters.push({ label: `slower than ${Math.round(Number(this.slow()))} ms`, clear: { slow: null } });
    if (this.instance()) filters.push({ label: 'one instance', clear: { instance: null } });
    if (this.dependency()) filters.push({ label: 'through one dependency', clear: { dependency: null } });
    return filters;
  });

  /** The Traces tab for one operation, narrowed further by `filter` (errors, or slower than its p95). */
  protected traces(op: string, filter: Record<string, string | number> = {}) { return this.ctx.keep({ tab: 'traces', op, entry: 1, ...filter }); }

  /** Selects an operation from its row (a click or Enter/Space); a link in the row opens its own page instead. */
  protected select(op: string, event: Event) {
    if (!op || (event.target as Element).closest('a')) return;
    event.preventDefault();
    void this.router.navigate([], { queryParams: this.ctx.keep({ tab: 'operations', op }) });
  }

  openTab(tab: string | null) {
    void this.router.navigate([], { queryParams: { tab }, queryParamsHandling: 'merge' });
  }

  /** Unused: nothing received for {@link UNUSED_DAYS} days, retired or not (the API's rule; it refuses anything else with 409). */
  protected unused(s: { lastSeen: string }) {
    return Date.now() - Date.parse(s.lastSeen) >= UNUSED_DAYS * 86_400_000;
  }

  /** Forgets an unused service (admin) once confirmed, then back to the list, which says so. */
  protected forget() {
    const key = this.service.value()?.key ?? '';
    this.forgetting.set(true);
    this.forgetError.set('');
    this.api.forgetService(this.id()).subscribe({
      next: () => { this.forgetting.set(false); void this.router.navigate(this.links.to('services'), { queryParams: this.ctx.keep({ forgot: key }) }); },
      error: e => {
        this.forgetting.set(false);
        this.forgetError.set((e as { status?: number }).status === 403 ? 'Forgetting a service needs the admin role.' : problemText(e));
        // The question has closed: the focus goes back to its button, beside the error the alert reads out.
        this.forgetConfirm()?.focusButton();
      },
    });
  }
}
