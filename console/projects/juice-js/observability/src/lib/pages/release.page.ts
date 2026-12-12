import { ChangeDetectionStrategy, Component, computed, effect, inject, input } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { JuiceCard, JuiceProgress } from '@juice-js/ui';
import { LinkPipe } from '../core/options';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { TimeText } from '../shared/format';
import { LoadError } from '../shared/load-error';
import { ComparisonWindow } from '../core/models';
import { COMPARISON_WINDOWS, ReleaseComparisonSection, stalledOut } from '../shared/release-comparison';
import { ReleaseState, rolloutText } from '../shared/releases';
import { apiResource } from '../shared/resource';
import { loadErrorText, Loading } from '../shared/telemetry';
import { ContextBar } from '../shared/ui';

/**
 * One release (phase-2a-console-design §7, the Phase 3a release read): its versions, state and rollout, with the way to the
 * service's charts and its timeline, and the before/after comparison (phase 2b). A rolling release reads again every 30 seconds.
 */
@Component({
  selector: 'jc-release-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceCard, JuiceProgress, RouterLink, LinkPipe, TimeText, LoadError, ReleaseState, ContextBar, ReleaseComparisonSection, Loading],
  template: `
    <jc-context-bar>
      <a [routerLink]="['services'] | jcLink" [queryParams]="ctx.keep()" class="jc-crumb">Services</a><span class="jc-crumb-sep">›</span>
      @if (release.value(); as r) {
        <a [routerLink]="['services', r.serviceId] | jcLink" [queryParams]="ctx.keep({ env: r.environment })" class="jc-crumb" data-testid="release-crumb">{{ serviceName() }}</a>
      }
    </jc-context-bar>
    @if (release.isLoading()) { <jc-loading [refresh]="release.hasValue()" /> }
    @if (release.error()) { <jc-load-error what="the release" [detail]="error()" (retry)="release.reload()" /> }
    @if (release.value(); as r) {
      <h1 data-testid="release-title">{{ serviceName() }} @if (r.fromVersion) { {{ r.fromVersion }} → }{{ r.toVersion }} <jc-release-state [release]="r" /></h1>
      <p class="jc-muted">{{ r.environment }} · started <jc-time [at]="r.startedAt" />@if (r.completedAt) { · done <jc-time [at]="r.completedAt" /> }</p>
      <section juiceCard class="jc-card" data-testid="release-rollout">
        <h2>Rollout</h2>
        <juice-progress [value]="r.instancesOnNew" [max]="r.instancesTotal || 1" [label]="'Rollout of ' + r.toVersion" />
        <p>{{ rollout(r) }} instances on {{ r.toVersion }}@if (r.fromVersion && r.instancesTotal > r.instancesOnNew) { · {{ r.instancesTotal - r.instancesOnNew }} on {{ r.fromVersion }} }</p>
      </section>
      <jc-release-comparison [release]="r" [window]="comparisonWindow()" (windowChange)="setWindow($event)" />
      <p class="jc-actions">
        <a [routerLink]="['services', r.serviceId] | jcLink" [queryParams]="ctx.keep({ env: r.environment })" data-testid="release-service">The service's charts</a>
        <a [routerLink]="['timeline'] | jcLink" [queryParams]="ctx.keep({ service: r.serviceId, env: r.environment })" data-testid="release-timeline">Changes and alerts since</a>
      </p>
    }
  `,
})
export class ReleasePage {
  readonly id = input.required<string>();
  /** The comparison's window, a query parameter so a link keeps it. */
  readonly window = input<string>();
  protected readonly comparisonWindow = computed(() => (COMPARISON_WINDOWS as string[]).includes(this.window() ?? '') ? this.window() as ComparisonWindow : '30m');
  private readonly router = inject(Router);
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  protected readonly release = apiResource({ params: () => this.id(), stream: ({ params }) => this.api.release(params) });
  /** The released service, for the breadcrumb and the title (2.2 UX M3). */
  private readonly service = apiResource({ params: () => this.release.value()?.serviceId, stream: ({ params }) => this.api.resource(params) });
  protected readonly serviceName = computed(() => this.service.value()?.displayName ?? 'Service');
  protected readonly rollout = rolloutText;

  constructor() {
    effect(onCleanup => {
      const r = this.release.value();
      if (!r || (r.state !== 'rolling' && r.state !== 'stalled') || stalledOut(r.state, r.startedAt)) return;
      const timer = setTimeout(() => this.release.reload(), 30_000);
      onCleanup(() => clearTimeout(timer));
    });
  }

  protected setWindow(window: ComparisonWindow) { void this.router.navigate([], { queryParams: { window }, queryParamsHandling: 'merge', replaceUrl: true }); }
  protected error() { return loadErrorText(this.release.error()); }
}
