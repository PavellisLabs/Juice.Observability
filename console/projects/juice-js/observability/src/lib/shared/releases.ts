import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { JuiceBadge, type JuiceBadgeTone, JuiceProgress, JuiceTable, JuiceTableScroll, JuiceTooltip } from '@juice-js/ui';
import { LinkPipe } from '../core/options';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { Release } from '../core/models';
import { TimeText } from './format';
import { LoadError } from './load-error';
import { apiResource } from './resource';
import { Loading } from './telemetry';
import { loadErrorText } from './telemetry';

/** A release's state as a badge: words, with a tone that only repeats them (phase-2a-console-design §7). */
export const RELEASE_STATES: Record<Release['state'], { text: string; tone: JuiceBadgeTone; note?: string }> = {
  rolling: { text: 'Rolling', tone: 'accent' },
  complete: { text: 'Complete', tone: 'ok' },
  'rolled-back': { text: 'Rolled back', tone: 'warn' },
  stalled: { text: 'Stalled', tone: 'warn', note: 'Started over 30 min ago, and not every instance runs the new version' },
};

/** "3 of 10" (and the instances on the old version), for a rollout bar's text. */
export const rolloutText = (r: Release) => `${r.instancesOnNew} of ${r.instancesTotal}`;

@Component({
  selector: 'jc-release-state',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceBadge, JuiceTooltip, Loading],
  template: `<juice-badge [tone]="state().tone" [juiceTooltip]="state().note ?? ''" [attr.data-state]="release().state">{{ state().text }}</juice-badge>`,
})
export class ReleaseState {
  readonly release = input.required<Release>();
  protected state() { return RELEASE_STATES[this.release().state]; }
}

/** A service's releases in the context window (the newest 200 of at most 30 days), newest first. */
@Component({
  selector: 'jc-release-list',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceTable, JuiceTableScroll, JuiceProgress, RouterLink, LinkPipe, TimeText, LoadError, ReleaseState, Loading],
  template: `
    @if (releases.isLoading()) { <jc-loading [refresh]="releases.hasValue()" /> }
    @if (releases.error()) { <jc-load-error what="the releases" [detail]="error()" (retry)="releases.reload()" /> }
    @if (releases.value(); as r) {
      @if (r.truncated) { <p class="jc-muted" data-testid="releases-truncated">Showing the newest 200 releases. Choose a shorter window.</p> }
      <juice-table-scroll label="Releases">
        <table juiceTable class="jc-table" data-testid="releases">
          <thead><tr><th>Version</th><th>Environment</th><th>Started</th><th>State</th><th>Rollout</th><th>Took</th></tr></thead>
          <tbody>
            @for (x of r.items; track x.id) {
              <tr>
                <td><a [routerLink]="['releases', x.id] | jcLink" [queryParams]="ctx.keep()" [attr.data-testid]="'release-' + x.id">
                  @if (x.fromVersion) { {{ x.fromVersion }} → } <strong>{{ x.toVersion }}</strong></a></td>
                <td>{{ x.environment }}</td>
                <td class="jc-nowrap"><jc-time [at]="x.startedAt" /></td>
                <td><jc-release-state [release]="x" /></td>
                <td class="jc-nowrap"><juice-progress [value]="x.instancesOnNew" [max]="x.instancesTotal || 1" [label]="'Rollout of ' + x.toVersion" /> {{ rollout(x) }}</td>
                <td>{{ took(x) }}</td>
              </tr>
            } @empty { <tr><td colspan="6" class="jc-muted">No releases in this window.</td></tr> }
          </tbody>
        </table>
      </juice-table-scroll>
    }
  `,
})
export class ReleaseList {
  readonly serviceId = input.required<string>();
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  protected readonly releases = apiResource({
    params: () => ({ serviceId: this.serviceId(), env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() }),
    stream: ({ params }) => this.api.releases({ serviceId: params.serviceId, environment: params.env, ...this.ctx.window() }),
  });
  protected readonly rollout = rolloutText;
  protected error() { return loadErrorText(this.releases.error()); }
  /** How long a finished rollout took; a superseded one has no completion time. */
  protected took(r: Release): string {
    if (!r.completedAt) return '—';
    const minutes = Math.round((Date.parse(r.completedAt) - Date.parse(r.startedAt)) / 60_000);
    return minutes < 60 ? `${minutes} min` : `${Math.round(minutes / 6) / 10} h`;
  }
}
