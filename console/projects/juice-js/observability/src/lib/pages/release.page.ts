import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { JuiceCard, JuiceProgress } from '@juice-js/ui';
import { LinkPipe } from '../core/options';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { TimeText } from '../shared/format';
import { LoadError } from '../shared/load-error';
import { ReleaseState, rolloutText } from '../shared/releases';
import { apiResource } from '../shared/resource';
import { loadErrorText } from '../shared/telemetry';
import { ContextBar } from '../shared/ui';

/**
 * One release (phase-2a-console-design §7, the Phase 3a release read): its versions, state and rollout, with the way to the
 * service's charts and its timeline. The before/after comparison waits for its change-intelligence read.
 */
@Component({
  selector: 'jc-release-page',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceCard, JuiceProgress, RouterLink, LinkPipe, TimeText, LoadError, ReleaseState, ContextBar],
  template: `
    <jc-context-bar>
      <a [routerLink]="['services'] | jcLink" [queryParams]="ctx.keep()" class="jc-crumb">Services</a><span class="jc-crumb-sep">›</span>
    </jc-context-bar>
    @if (release.isLoading()) { <juice-progress class="jc-loading-bar" label="Loading" /> }
    @if (release.error()) { <jc-load-error what="the release" [detail]="error()" (retry)="release.reload()" /> }
    @if (release.value(); as r) {
      <h1 data-testid="release-title">@if (r.fromVersion) { {{ r.fromVersion }} → }{{ r.toVersion }} <jc-release-state [release]="r" /></h1>
      <p class="jc-muted">{{ r.environment }} · started <jc-time [at]="r.startedAt" />@if (r.completedAt) { · done <jc-time [at]="r.completedAt" /> }</p>
      <section juiceCard class="jc-card" data-testid="release-rollout">
        <h2>Rollout</h2>
        <juice-progress [value]="r.instancesOnNew" [max]="r.instancesTotal || 1" [label]="'Rollout of ' + r.toVersion" />
        <p>{{ rollout(r) }} instances on {{ r.toVersion }}@if (r.fromVersion && r.instancesTotal > r.instancesOnNew) { · {{ r.instancesTotal - r.instancesOnNew }} on {{ r.fromVersion }} }</p>
      </section>
      <p class="jc-actions">
        <a [routerLink]="['services', r.serviceId] | jcLink" [queryParams]="ctx.keep({ env: r.environment })" data-testid="release-service">The service's charts</a>
        <a [routerLink]="['timeline'] | jcLink" [queryParams]="ctx.keep({ service: r.serviceId, env: r.environment })" data-testid="release-timeline">Changes and alerts since</a>
      </p>
    }
  `,
})
export class ReleasePage {
  readonly id = input.required<string>();
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  protected readonly release = apiResource({ params: () => this.id(), stream: ({ params }) => this.api.release(params) });
  protected readonly rollout = rolloutText;
  protected error() { return loadErrorText(this.release.error()); }
}
