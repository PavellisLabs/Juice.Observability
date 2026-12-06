import { LinkPipe } from '../core/options';
import { JuiceProgress, JuiceTable } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { LoadError } from '../shared/load-error';
import { TimeText, humanise } from '../shared/format';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { isIncidentEntry } from '../core/incident-assignment-api';
import { apiResource } from '../shared/resource';
import { ServiceStatsCharts, loadErrorText } from '../shared/telemetry';
import { ContextBar, markerGlyph } from '../shared/ui';

/**
 * Changes, health, alerts and incidents in one order, with a service's telemetry above them over the same window. Things sharing a timeline
 * aren't said to be related; an alert's page ranks what may be, with its reasons.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceTable, LinkPipe, RouterLink, TimeText, JuiceProgress, ContextBar, ServiceStatsCharts, LoadError],
  template: `
    <jc-context-bar>
      @if (service()) { <a [routerLink]="['services', service()] | jcLink" [queryParams]="ctx.keep()" class="jc-crumb">Service</a><span class="jc-crumb-sep">›</span> }
      <h1>Timeline</h1>
    </jc-context-bar>
    @if (timeline.isLoading()) { <juice-progress class="jc-loading-bar" label="Loading" /> }
    @if (timeline.error()) { <jc-load-error what="the timeline" [detail]="error()" (retry)="timeline.reload()" /> }
    @if (service(); as id) { <jc-service-stats [query]="{ serviceId: id }" /> }
    @if (timeline.value(); as t) {
      @if (t.truncated) { <p class="jc-muted">Showing the newest entries only. Choose a shorter window.</p> }
      <table juiceTable class="jc-table" data-testid="timeline">
        <thead><tr><th>Time</th><th>What</th><th>Event</th><th>Details</th><th>Environment</th></tr></thead>
        <tbody>
          @for (e of t.entries; track e.at + e.type + e.title) {
            <tr [class.jc-timeline-change]="e.type === 'change'">
              <td class="jc-nowrap"><jc-time [at]="e.at" precision="second" /></td>
              <td>@if (e.type === 'change') { <span aria-hidden="true">{{ glyph(e.state ?? '') }}</span> {{ kind(e.state) }} } @else { {{ label(e.type) }} }</td>
              <td>
                @if (e.type === 'alert' && e.id) { <a [routerLink]="['alerts', e.id] | jcLink" [queryParams]="ctx.keep()">{{ e.title }}</a> }
                @else if (incident(e) && e.id) { <a [routerLink]="['incidents', e.id] | jcLink" [queryParams]="ctx.keep()" data-testid="timeline-incident">{{ e.title }}</a> }
                @else { <span [class.jc-bad]="bad(e.state)">{{ e.title }}</span> }
              </td>
              <td class="jc-muted">{{ e.detail }}</td>
              <td>{{ e.environment ?? 'all' }}</td>
            </tr>
          } @empty { <tr><td colspan="5" class="jc-muted">Nothing in this window.</td></tr> }
        </tbody>
      </table>
    }`,
})
export class TimelinePage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  /** Narrows the timeline to one service. */
  readonly service = input<string>();

  protected readonly timeline = apiResource({
    params: () => ({ service: this.service(), env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() }),
    stream: ({ params }) => this.api.timeline({ serviceId: params.service ?? null, environment: params.env, ...this.ctx.window(7 * 24 * 3_600_000) }),
  });
  protected readonly error = computed(() => loadErrorText(this.timeline.error()));

  protected incident(e: { type: string }): boolean { return isIncidentEntry(e); }
  protected label(type: string): string { return ({ change: 'Change', health: 'Health', alert: 'Alert', incident: 'Incident' } as Record<string, string>)[type] ?? type; }
  protected readonly glyph = markerGlyph;
  /** A change's kind in words (Deployment, Configuration, …); "Change" when the API gives none. */
  protected kind(kind: string | null): string { return kind ? humanise(kind) : 'Change'; }
  protected bad(state: string | null): boolean { return !!state && ['Unhealthy', 'Critical', 'Offline', 'Firing'].includes(state); }
}
