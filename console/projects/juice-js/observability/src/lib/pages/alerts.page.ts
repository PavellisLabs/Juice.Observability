import { LinkPipe } from '../core/options';
import { JuiceButton, JuiceTable } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { LoadError } from '../shared/load-error';
import { ApiService } from '../core/api.service';
import { Alert } from '../core/models';
import { ContextService } from '../core/context.service';
import { SubjectPipe, TimeText, formatValue, templateUnit, PluralPipe, subjectLabel } from '../shared/format';
import { apiResource } from '../shared/resource';
import { SeverityBadge } from '../shared/severity';
import { ContextBar } from '../shared/ui';
import { cursorList } from '../shared/paging';
import { loadErrorText, problemText, Loading } from '../shared/telemetry';

/** Alerts, newest first (Console requirements §14), filtered by state and, from a service page, to that service; 100 at a time, with the next on request. */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PluralPipe, JuiceButton, JuiceTable, LinkPipe, RouterLink, ContextBar, TimeText, LoadError, SeverityBadge, SubjectPipe, Loading],
  template: `
    <jc-context-bar><h1>Alerts</h1></jc-context-bar>
    <nav class="jc-ft" aria-label="Alerts by state">
      @for (s of states; track s) {
        <a class="jc-chip" [class.jc-selected]="s === (state() ?? 'firing')" [attr.aria-current]="s === (state() ?? 'firing') ? 'page' : null"
          [routerLink]="['alerts'] | jcLink" [queryParams]="ctx.keep({ state: s, service: service() })">{{ s }}</a>
      }
      @if (service()) {
        <a class="jc-chip jc-selected" data-testid="alerts-service-filter" [routerLink]="['alerts'] | jcLink" [queryParams]="ctx.keep({ state: state() })"
          [attr.aria-label]="'Only ' + serviceName() + ': show all services'">Only {{ serviceName() }} <span aria-hidden="true">✕</span></a>
      }
    </nav>
    @if (alerts.first.isLoading()) { <jc-loading [refresh]="alerts.first.hasValue()" /> }
    @if (alerts.first.error()) { <jc-load-error what="alerts" [detail]="error()" (retry)="alerts.first.reload()" /> }
    <table juiceTable class="jc-table">
      <thead><tr><th>Severity</th><th>Rule</th><th>Subject</th><th>State</th><th>Value</th><th>Fired</th><th>Acknowledged</th></tr></thead>
      <tbody>
        @for (a of alerts.items(); track a.id) {
          <tr>
            <td><jc-severity [severity]="a.severity" /></td>
            <td><a [routerLink]="['alerts', a.id] | jcLink" [queryParams]="ctx.keep()">{{ a.rule }}</a></td>
            <td [attr.title]="a.subjectKey">{{ a.subjectKey | jcSubject }}</td>
            <td>{{ a.state }}@if (a.heldUntil) { <span class="jc-badge jc-health-none" [attr.data-testid]="'alert-held-' + a.id">Silenced until <jc-time [at]="a.heldUntil" /></span> }@if (a.noData) { <span class="jc-muted" title="The last evaluation had too few samples; the state is kept"> · no data</span> }</td>
            <td>{{ value(a) }}</td>
            <td><jc-time [at]="a.firedAt" mode="relative" /></td>
            <td>{{ a.acknowledgedBy ?? '—' }}</td>
          </tr>
        } @empty { @if (alerts.first.hasValue()) { <tr><td colspan="7" class="jc-muted">No {{ state() ?? 'firing' }} alerts.</td></tr> } }
      </tbody>
    </table>
    @if (alerts.items().length > 0) {
      <div class="jc-more">
        <span class="jc-muted">{{ alerts.items().length }} {{ state() ?? 'firing' }} {{ alerts.items().length | jcPlural: 'alert' }}{{ alerts.hasMore() ? ', newest first' : '' }}</span>
        @if (alerts.hasMore()) {
          <button juiceButton variant="ghost" (click)="alerts.more()" [disabled]="alerts.loadingMore()">{{ alerts.loadingMore() ? 'Loading…' : 'Load more' }}</button>
        }
        @if (alerts.moreError()) { <span class="jc-error">{{ moreError() }}</span> }
      </div>
    }`,
})
export class AlertsPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  protected readonly states = ['firing', 'pending', 'resolved'];
  readonly state = input<string>();
  /** A service's id: only its alerts. */
  readonly service = input<string>();
  protected readonly alerts = cursorList(
    () => ({ state: this.state() ?? 'firing', environment: this.ctx.environment(), ...(this.service() ? { subjectType: 'service', subjectId: this.service() } : {}) }),
    params => params, q => this.api.alerts(q));
  /** The filtered service, named from its alerts ("this service" while there are none). */
  protected readonly serviceName = computed(() => {
    const key = this.alerts.items()[0]?.subjectKey;
    return key ? subjectLabel(key.replace(/@[^@]*$/, '')) : 'this service';
  });
  /** The rules, to know each alert's template and so the unit of its value; without them a value is still rounded to 3 significant digits. */
  private readonly rules = apiResource({ stream: () => this.api.rules() });
  private readonly templates = computed(() => {
    const map = new Map<string, string>();
    for (const rule of this.rules.value()?.items ?? []) { map.set(rule.key, rule.template); map.set(rule.name, rule.template); }
    return map;
  });
  protected value(a: Alert): string { return formatValue(a.lastValue, templateUnit(this.templates().get(a.rule) ?? '')); }
  protected readonly error = computed(() => loadErrorText(this.alerts.first.error()));
  protected readonly moreError = computed(() => problemText(this.alerts.moreError()));
}
