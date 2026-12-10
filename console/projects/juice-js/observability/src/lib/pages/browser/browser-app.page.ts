import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { Router, RouterLink } from '@angular/router';
import { JuiceTab, JuiceTable, JuiceTabs } from '@juice-js/ui';
import { ContextService, MAX_SEARCH_MS } from '../../core/context.service';
import { LinkPipe } from '../../core/options';
import { TimeText, formatDuration, formatPercent } from '../../shared/format';
import { LoadError } from '../../shared/load-error';
import { apiResource } from '../../shared/resource';
import { loadErrorText, Loading } from '../../shared/telemetry';
import { Chart, ChartSeries, ContextBar } from '../../shared/ui';
import { BrowserApi } from './browser-api';
import { VitalValue, formatVital } from './vitals';

const TABS = ['pages', 'vitals', 'errors', 'api'] as const;

/**
 * One browser application (RUM-4): its pages, Core Web Vitals, JavaScript errors and API requests, in the context's environment and range. A slow page
 * opens its API requests (`?route=`); a host opens its URL templates (`?host=`). Those drills and the error list read raw telemetry, so they cover at
 * most the last 24 hours of the range and say "narrow the range" when even that holds too much.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [Chart, ContextBar, JuiceTab, JuiceTable, JuiceTabs, LinkPipe, LoadError, Loading, NgTemplateOutlet, RouterLink, TimeText, VitalValue],
  template: `
    <jc-context-bar>
      <a [routerLink]="['browser'] | jcLink" [queryParams]="ctx.keep()" class="jc-small">Browser</a>
      <h1 data-testid="browser-app-title">{{ app() }}</h1>
    </jc-context-bar>
    <juice-tabs label="Browser application" [selected]="current()" (selectedChange)="go({ tab: $event, route: null, host: null, group: null })">
      <juice-tab value="pages" label="Pages">
        @if (current() === 'pages') {
          @if (route(); as r) {
            <p><a [routerLink]="[]" [queryParams]="ctx.keep({ tab: 'pages' })">All pages</a> › <strong class="jc-mono" data-testid="browser-route">{{ r }}</strong></p>
            <ng-container *ngTemplateOutlet="requests; context: { $implicit: pageApi, what: 'this page\\'s API requests' }" />
          } @else {
            @if (pages.isLoading()) { <jc-loading [refresh]="pages.hasValue()" /> }
            @if (pages.error()) { <jc-load-error what="pages" [detail]="errorText(pages.error())" (retry)="pages.reload()" /> }
            <table juiceTable class="jc-table" data-testid="browser-pages">
              <thead><tr><th>Page</th><th>Views</th><th>Load p75</th><th>LCP</th><th>INP</th><th>CLS</th><th>JS errors</th></tr></thead>
              <tbody>
                @for (p of pages.value()?.items ?? []; track p.route) {
                  <tr data-testid="browser-page">
                    <td>@if (p.overflow) { <span class="jc-mono">{{ p.route }}</span>
                        <span class="jc-badge jc-health-none" title="Routes past the source's limit are counted together: no single page to open">other routes</span> }
                      @else { <a class="jc-mono" [routerLink]="[]" [queryParams]="ctx.keep({ tab: 'pages', route: p.route })">{{ p.route }}</a> }</td>
                    <td>{{ p.views }}</td><td>{{ ms(p.load) }}</td>
                    <td><jc-vital vital="lcp" [value]="p.lcp" /></td><td><jc-vital vital="inp" [value]="p.inp" /></td><td><jc-vital vital="cls" [value]="p.cls" /></td>
                    <td>{{ p.errors }}</td>
                  </tr>
                } @empty { @if (pages.hasValue()) { <tr><td colspan="7" class="jc-muted">No page views in this window.</td></tr> } }
              </tbody>
            </table>
          }
        }
      </juice-tab>
      <juice-tab value="vitals" label="Core Web Vitals">
        @if (current() === 'vitals') {
          @if (vitals.error()) { <jc-load-error what="Core Web Vitals" [detail]="errorText(vitals.error())" (retry)="vitals.reload()" /> }
          <div class="jc-browser-charts">
            <jc-chart title="LCP p75" [series]="series('lcp')" [format]="ms" [loading]="!vitals.hasValue()" />
            <jc-chart title="INP p75" [series]="series('inp')" [format]="ms" [loading]="!vitals.hasValue()" />
            <jc-chart title="CLS p75" [series]="series('cls')" [format]="score" [loading]="!vitals.hasValue()" />
          </div>
          <table juiceTable class="jc-table" data-testid="browser-vitals-split">
            <thead><tr><th>Vital</th><th>Good</th><th>Needs improvement</th><th>Poor</th></tr></thead>
            <tbody>
              @for (s of vitals.value()?.split ?? []; track s.vital) {
                <tr><td>{{ s.vital.toUpperCase() }}</td><td>{{ share(s.good, s) }}</td><td>{{ share(s.needsImprovement, s) }}</td><td>{{ share(s.poor, s) }}</td></tr>
              } @empty { @if (vitals.hasValue()) { <tr><td colspan="4" class="jc-muted">No vitals in this window.</td></tr> } }
            </tbody>
          </table>
          <table juiceTable class="jc-table" data-testid="browser-vitals-breakdown">
            <thead><tr><th>By</th><th>Value</th><th>Page views</th><th>LCP</th><th>INP</th><th>CLS</th></tr></thead>
            <tbody>
              @for (b of vitals.value()?.breakdown ?? []; track b.dimension + b.value) {
                <tr><td>{{ b.dimension }}</td><td>{{ b.value || '—' }}</td><td>{{ b.count }}</td>
                  <td><jc-vital vital="lcp" [value]="b.lcp" /></td><td><jc-vital vital="inp" [value]="b.inp" /></td><td><jc-vital vital="cls" [value]="b.cls" /></td></tr>
              }
            </tbody>
          </table>
        }
      </juice-tab>
      <juice-tab value="errors" label="JavaScript errors">
        @if (current() === 'errors') {
          @if (group()) {
            <p><a [routerLink]="[]" [queryParams]="ctx.keep({ tab: 'errors' })">All errors</a></p>
            @if (sample.isLoading()) { <jc-loading [refresh]="sample.hasValue()" /> }
            @if (sample.error()) { <jc-load-error what="this error" [detail]="errorText(sample.error())" (retry)="sample.reload()" /> }
            @if (sample.value()?.narrow) { <p class="jc-notice" data-testid="browser-narrow">{{ narrowText }}</p> }
            @if (sample.value()?.item; as e) {
              <dl class="jc-facts" data-testid="browser-error">
                <dt>Error</dt><dd><strong>{{ e.type || e.kind }}</strong> {{ e.message }}</dd>
                <dt>Page</dt><dd class="jc-mono">{{ e.route }}</dd>
                <dt>Browser</dt><dd>{{ e.browser || '—' }} · {{ e.device || '—' }}</dd>
                <dt>Last seen</dt><dd><jc-time [at]="e.at" mode="relative" /></dd>
              </dl>
              <pre class="jc-log-body" data-testid="browser-error-stack">{{ e.stack || 'No stack trace was sent.' }}</pre>
            }
          } @else {
            @if (errors.isLoading()) { <jc-loading [refresh]="errors.hasValue()" /> }
            @if (errors.error()) { <jc-load-error what="JavaScript errors" [detail]="errorText(errors.error())" (retry)="errors.reload()" /> }
            @if (errors.value()?.narrow) { <p class="jc-notice" data-testid="browser-narrow">{{ narrowText }}</p> }
            @else {
              <p class="jc-muted jc-small">{{ rawNote }}</p>
              <table juiceTable class="jc-table" data-testid="browser-errors">
                <thead><tr><th>Error</th><th>Kind</th><th>Count</th><th>Pages</th><th>Last seen</th></tr></thead>
                <tbody>
                  @for (e of errors.value()?.items ?? []; track e.group) {
                    <tr data-testid="browser-error-group">
                      <td><a [routerLink]="[]" [queryParams]="ctx.keep({ tab: 'errors', group: e.group })"><strong>{{ e.type || e.kind }}</strong></a> {{ e.message }}</td>
                      <td>{{ e.kind }}</td><td>{{ e.count }}</td><td class="jc-mono jc-small">{{ e.routes.join(', ') }}</td>
                      <td class="jc-nowrap"><jc-time [at]="e.lastSeen" mode="relative" /></td>
                    </tr>
                  } @empty { @if (errors.hasValue()) { <tr><td colspan="5" class="jc-muted">No JavaScript errors in this window.</td></tr> } }
                </tbody>
              </table>
            }
          }
        }
      </juice-tab>
      <juice-tab value="api" label="Browser API">
        @if (current() === 'api') {
          @if (host(); as h) {
            <p><a [routerLink]="[]" [queryParams]="ctx.keep({ tab: 'api' })">All hosts</a> › <strong class="jc-mono" data-testid="browser-host">{{ h }}</strong></p>
            <ng-container *ngTemplateOutlet="requests; context: { $implicit: templates, what: 'URL templates' }" />
          } @else {
            @if (hosts.isLoading()) { <jc-loading [refresh]="hosts.hasValue()" /> }
            @if (hosts.error()) { <jc-load-error what="API hosts" [detail]="errorText(hosts.error())" (retry)="hosts.reload()" /> }
            <table juiceTable class="jc-table" data-testid="browser-api-hosts">
              <thead><tr><th>Host</th><th>Requests</th><th>Errors</th><th>p50</th><th>p95</th></tr></thead>
              <tbody>
                @for (h of hosts.value()?.items ?? []; track h.host) {
                  <tr data-testid="browser-api-host">
                    <td><a class="jc-mono" [routerLink]="[]" [queryParams]="ctx.keep({ tab: 'api', host: h.host })">{{ h.host || '—' }}</a></td>
                    <td>{{ h.count }}</td><td>{{ h.errors }}</td><td>{{ ms(h.p50) }}</td><td>{{ ms(h.p95) }}</td>
                  </tr>
                } @empty { @if (hosts.hasValue()) { <tr><td colspan="5" class="jc-muted">No API requests in this window.</td></tr> } }
              </tbody>
            </table>
          }
        }
      </juice-tab>
    </juice-tabs>

    <ng-template #requests let-data let-what="what">
      @if (data.isLoading()) { <jc-loading [refresh]="data.hasValue()" /> }
      @if (data.error()) { <jc-load-error [what]="what" [detail]="errorText(data.error())" (retry)="data.reload()" /> }
      @if (data.value()?.narrow) { <p class="jc-notice" data-testid="browser-narrow">{{ narrowText }}</p> }
      @else {
        <p class="jc-muted jc-small">{{ rawNote }}</p>
        <table juiceTable class="jc-table" data-testid="browser-requests">
          <thead><tr><th>Request</th><th>Host</th><th>Requests</th><th>Errors</th><th>p50</th><th>p95</th></tr></thead>
          <tbody>
            @for (t of data.value()?.items ?? []; track t.host + t.method + t.template) {
              <tr data-testid="browser-request">
                <td class="jc-mono">{{ t.method }} {{ t.template || '—' }}</td><td class="jc-mono">{{ t.host }}</td>
                <td>{{ t.count }}</td><td>{{ t.errors }}</td><td>{{ ms(t.p50) }}</td><td>{{ ms(t.p95) }}</td>
              </tr>
            } @empty { @if (data.hasValue()) { <tr><td colspan="6" class="jc-muted">No API requests in this window.</td></tr> } }
          </tbody>
        </table>
      }
    </ng-template>`,
  styles: `.jc-browser-charts { display: grid; grid-template-columns: repeat(auto-fit, minmax(18.75rem, 1fr)); gap: var(--juice-space-4, 1rem); margin-block-end: var(--juice-space-4, 1rem); }`,
})
export class BrowserAppPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(BrowserApi);
  private readonly router = inject(Router);
  /** The app's key, `namespace/service` or the service alone. */
  readonly app = input.required<string>();
  readonly tab = input<string>();
  readonly route = input<string>();
  readonly host = input<string>();
  readonly group = input<string>();

  protected readonly current = computed(() => (TABS as readonly string[]).includes(this.tab() ?? '') ? this.tab()! : TABS[0]);
  protected readonly ms = formatDuration;
  protected readonly score = (v: number) => formatVital('cls', v);
  protected readonly errorText = loadErrorText;
  protected readonly narrowText = 'This range holds too much browser telemetry to read at once. Narrow the range and try again.';
  protected readonly rawNote = 'Read from raw telemetry: at most the last 24 hours of the range.';

  private readonly context = () => ({ app: this.app(), env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() });
  /** The read's window: a raw read (maxMs) takes the last maxMs of the range, a custom range too (ContextService.window shortens only relative ones). */
  private query(maxMs?: number) {
    const { from, to } = this.ctx.window(maxMs);
    const start = maxMs ? Math.max(Date.parse(from), Date.parse(to) - maxMs) : Date.parse(from);
    return { app: this.app(), environment: this.ctx.environment(), from: new Date(start).toISOString(), to };
  }
  /** A read for one tab, keyed on the context and its own drill value; none while another tab (or another drill) is open. */
  private when<T>(tab: string, extra: () => T | undefined): () => { extra: T } | undefined {
    return () => {
      const value = extra();
      return this.current() === tab && value !== undefined ? { ...this.context(), extra: value } : undefined;
    };
  }

  protected readonly pages = apiResource({ params: this.when('pages', () => (this.route() ? undefined : true)), stream: () => this.api.pages(this.query()) });
  protected readonly pageApi = apiResource({ params: this.when('pages', () => this.route()), stream: () => this.api.pageApi({ ...this.query(MAX_SEARCH_MS), route: this.route()! }) });
  protected readonly vitals = apiResource({ params: this.when('vitals', () => true), stream: () => this.api.vitals(this.query()) });
  protected readonly errors = apiResource({ params: this.when('errors', () => (this.group() ? undefined : true)), stream: () => this.api.errors(this.query(MAX_SEARCH_MS)) });
  protected readonly sample = apiResource({ params: this.when('errors', () => this.group()), stream: () => this.api.error(this.group()!, this.query(MAX_SEARCH_MS)) });
  protected readonly hosts = apiResource({ params: this.when('api', () => (this.host() ? undefined : true)), stream: () => this.api.api(this.query()) });
  protected readonly templates = apiResource({ params: this.when('api', () => this.host()), stream: () => this.api.templates({ ...this.query(MAX_SEARCH_MS), host: this.host()! }) });

  protected series(vital: 'lcp' | 'inp' | 'cls'): ChartSeries[] {
    return [{ name: vital.toUpperCase(), points: (this.vitals.value()?.series ?? []).map(p => ({ at: p.at, value: p[vital] })) }];
  }

  protected share(n: number, s: { good: number; needsImprovement: number; poor: number }) {
    const total = s.good + s.needsImprovement + s.poor;
    return total ? formatPercent(n / total) : '—';
  }

  protected go(change: Record<string, string | null>) { void this.router.navigate([], { queryParams: change, queryParamsHandling: 'merge' }); }
}
