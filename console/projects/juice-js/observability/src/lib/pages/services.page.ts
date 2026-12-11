import { LinkPipe } from '../core/options';
import { JuiceCheckbox, JuiceInput, JuicePaginator, JuiceTable, JuiceTableScroll } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, ElementRef, computed, inject, input, signal } from '@angular/core';
import { apiResource } from '../shared/resource';
import { Router, RouterLink } from '@angular/router';
import { EMPTY, catchError, exhaustMap, finalize, forkJoin, map, of, skip, startWith, switchMap, tap } from 'rxjs';
import { LoadError } from '../shared/load-error';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { Health, HealthState } from '../core/models';
import { ReasonPipe, TimePipe, TimeText } from '../shared/format';
import { ContextBar, HealthBadge } from '../shared/ui';
import { loadErrorText, Loading } from '../shared/telemetry';
import { screenPages } from '../shared/paging';
import { FilterChip, FilterToolbar } from '../shared/filter-toolbar';
import { LIVE_REFRESH_MS, visibleTicks } from '../shared/live';

const SEVERITY: HealthState[] = ['Critical', 'Unhealthy', 'Degraded', 'Offline', 'Unknown', 'Healthy'];

/**
 * The service catalog (Console requirements §8): one row per service, environment-independent, with its health in
 * each environment, kept current while the tab is visible. Its own filter field in the context bar narrows it (the toolbar's search box is only 200 px wide, which doesn't fit a phone).
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceCheckbox, FilterToolbar, JuiceInput, JuiceTable, JuiceTableScroll, LinkPipe, RouterLink, JuicePaginator, ContextBar, HealthBadge, TimePipe, TimeText, LoadError, Loading],
  template: `
    <jc-context-bar><h1 tabindex="-1">Services</h1></jc-context-bar>
    @if (forgot() && !forgotDismissed()) {
      <p class="jc-notice"><span role="status" data-testid="services-forgot">Forgot {{ forgot() }}.</span>
        <button type="button" class="jc-link-button" data-testid="services-forgot-dismiss" (click)="dismissForgot()">Dismiss</button></p>
    }
    <jc-filter-toolbar label="Filter services" [chips]="chips()" (remove)="go($event.key === 'state' ? { state: null } : { retired: null })" (clear)="clearAll()">
      <input jcFilterSearch juiceInput type="search" data-testid="page-filter" aria-label="Filter services" placeholder="Filter services by name…" [value]="filter()" (input)="onFilter($event)">
      <label class="jc-check" data-testid="services-retired"
        title="Discovery retires a service after Discovery:ServiceRetireAfter without telemetry (14 days by default)">
        <input type="checkbox" juiceCheckbox [checked]="showRetired()" (change)="go({ retired: showRetired() ? null : 'true' })"> Show retired</label>
    </jc-filter-toolbar>
    @if (data.isLoading() || refreshing()) { <jc-loading [refresh]="data.hasValue()" /> }
    <p class="jc-sr-only" aria-live="polite" data-testid="services-live">{{ announcement() }}</p>
    @if (data.error()) { <jc-load-error what="services" [detail]="error()" (retry)="data.reload()" /> }
    <!-- Always present, one line reserved: a failed refresh is said without moving the table. -->
    <p class="jc-live-note jc-small" role="status" data-testid="services-live-error">@if (liveError()) { Couldn't refresh health ({{ liveError() }}). Trying again in 15 seconds. }</p>
    @if (capped()) { <p class="jc-notice">Showing the first 5,000 only. Narrow the list with the filter field or a state.</p> }
    <juice-table-scroll label="Services"><table juiceTable class="jc-table">
      <thead><tr><th>Service</th><th>Health by environment</th><th>Why</th><th>Last seen</th></tr></thead>
      <tbody>
        @for (s of pages.visible(); track s.id) {
          <tr>
            <td><a [routerLink]="['services', s.id] | jcLink" [queryParams]="ctx.keep()">{{ s.key }}</a></td>
            <td class="jc-envs">
              @if (s.retiredAt) { <span class="jc-badge jc-health-none" data-testid="service-retired" [title]="'Retired ' + (s.retiredAt | jcTime)">Retired</span> }
              @if (s.signalPacks?.includes('juice')) { <span class="jc-badge jc-health-none" data-testid="service-juice" title="Sends Juice signals: the Juice rule templates and outbox figures apply">Juice</span> }
              @for (h of s.health; track h.environment) {
                <span><span class="jc-muted jc-small">{{ h.environment ?? '—' }}</span> <jc-health [state]="h.state" [stale]="h.stale" /></span>
              } @empty { @if (!s.retiredAt) { <jc-health [state]="null" /> } }
            </td>
            <td class="jc-small">{{ s.worst?.reasons?.slice(0, 2)?.map(reason)?.join(' · ') }}</td>
            <td><jc-time [at]="s.lastSeen" mode="relative" /></td>
          </tr>
        } @empty { @if (data.hasValue()) { <tr><td colspan="4" class="jc-muted" data-testid="services-empty">
          <!-- #213: with nothing filtered and no service in any environment, the first run: say what to do next, not just "No services." -->
          @if (filter() || state()) { No services{{ filter() ? ' match "' + filter() + '"' : '' }}. }
          @else if (data.value()!.services.length) { No services seen in {{ ctx.environment() }}. }
          @else if (data.value()!.retired) { No services in use, only retired ones.
            <a [routerLink]="['services'] | jcLink" [queryParams]="ctx.keep({ retired: 'true' })">Show retired</a> }
          @else { No services yet. <a href="https://github.com/PavellisLabs/Juice.Observability#send-your-own-apps-telemetry" target="_blank" rel="noopener">Send your first telemetry</a>: a service appears here about two minutes after its first span. }
        </td></tr> } }
      </tbody>
    </table></juice-table-scroll>
    @if (pages.needed()) {
      <juice-paginator [label]="'Services pages'" [length]="rows().length" [pageSize]="pages.size()" [pageIndex]="pages.index()"
                       [pageSizeOptions]="pages.sizes" (page)="pages.change($event)" />
    }`,
})
export class ServicesPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  readonly state = input<string>();
  /** `?retired=true`: retired services too, listed after the others. */
  readonly retired = input<string>();
  /** `?forgot=<key>`: the service page just forgot this service. */
  readonly forgot = input<string>();
  protected readonly forgotDismissed = signal(false);
  protected readonly showRetired = computed(() => this.retired() === 'true');
  protected readonly filter = signal('');
  private readonly reasonPipe = new ReasonPipe();
  protected readonly reason = (r: string) => this.reasonPipe.transform(r);

  protected readonly data = apiResource({
    params: () => ({ retired: this.showRetired() }),
    stream: ({ params }) => forkJoin({
      // None in use with retired ones hidden: ask once more, so "only retired ones" isn't shown as a first run (#213).
      services: this.api.resources('service', params.retired).pipe(switchMap(page => page.items.length || params.retired ? of({ page, retired: 0 })
        : this.api.resources('service', true).pipe(map(all => ({ page, retired: all.items.length }))))),
      health: this.api.health({ subjectType: 'service' }),
    }).pipe(map(({ services: { page: services, retired }, health }) => ({
      services: services.items, retired, health: health.items, capped: services.nextCursor !== null || health.nextCursor !== null,
    }))),
  });
  /** The latest health, read again every 15 s (none while the tab is hidden); a failed read keeps the last one on screen. */
  private readonly ticks = visibleTicks(LIVE_REFRESH_MS);
  private readonly liveFailed = signal<unknown>(undefined);
  protected readonly refreshing = signal(false);
  protected readonly live = apiResource({
    // The first tick is the page's own read; until the next, nothing of its own (and not "loading", which would hold the page unstable).
    stream: () => this.ticks.pipe(skip(1), exhaustMap(() => {
      this.refreshing.set(true);
      return this.api.health({ subjectType: 'service' }).pipe(
        tap(page => { this.announce(this.health(), page.items); this.liveFailed.set(undefined); }),
        catchError(e => { this.liveFailed.set(e); return EMPTY; }),
        finalize(() => this.refreshing.set(false)));
    }), startWith(null)),
  });
  // Its own full stop goes: the note puts the reason in brackets.
  protected readonly liveError = computed(() => (this.liveFailed() ? loadErrorText(this.liveFailed()).replace(/\.$/, '') : ''));
  private readonly health = computed(() => this.live.value()?.items ?? this.data.value()?.health ?? []);
  protected readonly capped = computed(() => this.data.value()?.capped ?? false);

  /** Said politely to screen readers after a refresh: which services changed health, or how many when that's more than three. */
  protected readonly announcement = signal('');
  private announce(before: Health[], after: Health[]) {
    const env = this.ctx.environment();
    const key = (h: Health) => `${h.subjectId}|${h.environment}`;
    const was = new Map(before.map(h => [key(h), h.state]));
    const changed = after.filter(h => (!env || h.environment === env) && was.has(key(h)) && was.get(key(h)) !== h.state);
    if (!changed.length) return;
    const names = new Map(this.data.value()?.services.map(s => [s.id, s.key]));
    this.announcement.set(changed.length > 3 ? `${changed.length} services changed health.`
      : changed.map(h => `${names.get(h.subjectId) ?? 'A service'}${h.environment ? ' in ' + h.environment : ''} is now ${h.state}.`).join(' '));
  }
  protected readonly error = computed(() => loadErrorText(this.data.error()));

  protected readonly rows = computed(() => {
    const data = this.data.value();
    if (!data) return [];
    const env = this.ctx.environment();
    const byService = new Map<string, Health[]>();
    for (const h of this.health()) byService.set(h.subjectId, [...(byService.get(h.subjectId) ?? []), h]);
    const q = this.filter().toLowerCase();
    return data.services
      .map(s => {
        const health = (byService.get(s.id) ?? []).filter(h => !env || h.environment === env);
        const worst = [...health].sort((a, b) => SEVERITY.indexOf(a.state) - SEVERITY.indexOf(b.state))[0];
        return { ...s, health, worst };
      })
      // With an environment chosen, only the services seen in it.
      .filter(s => !env || s.health.length > 0)
      .filter(s => !q || s.key.toLowerCase().includes(q))
      .filter(s => !this.state() || s.health.some(h => h.state === this.state()))
      // Retired services last (they have no health), then the worst state first, then by key.
      .sort((a, b) => Number(!!a.retiredAt) - Number(!!b.retiredAt)
        || SEVERITY.indexOf(a.worst?.state ?? 'Unknown') - SEVERITY.indexOf(b.worst?.state ?? 'Unknown') || a.key.localeCompare(b.key));
  });

  /** A refresh keeps the reader's page; a filter starts again from the first. */
  protected readonly pages = screenPages(this.rows, undefined, computed(() => [this.filter(), this.state(), this.showRetired(), this.ctx.environment()].join('|')));

  protected onFilter(event: Event) { this.filter.set((event.target as HTMLInputElement).value); }

  private readonly router = inject(Router);
  /** The state comes in from the Overview's tiles; Show retired is the checkbox. */
  protected readonly chips = computed<FilterChip[]>(() => [
    ...(this.state() ? [{ key: 'state', label: `State: ${this.state()}` }] : []),
    ...(this.showRetired() ? [{ key: 'retired', label: 'Retired shown' }] : []),
  ]);
  protected go(change: Record<string, string | null>) { void this.router.navigate([], { queryParams: change, queryParamsHandling: 'merge' }); }
  protected clearAll() { this.filter.set(''); void this.router.navigate([], { queryParams: this.ctx.keep() }); }
  /** Hides the note and drops it from the address, so a reload doesn't bring it back; focus goes to the heading, as the button is gone. */
  protected dismissForgot() {
    this.forgotDismissed.set(true);
    void this.router.navigate([], { queryParams: { forgot: null }, queryParamsHandling: 'merge', replaceUrl: true });
    this.host.nativeElement.querySelector('h1')?.focus();
  }
}
