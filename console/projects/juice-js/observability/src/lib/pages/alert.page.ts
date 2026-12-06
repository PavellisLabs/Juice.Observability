import { LinkPipe, ObservabilityLinks } from '../core/options';
import { JuiceGrid } from '@juice-js/layout';
import { JuiceInput, JuiceField, JuiceButton, JuiceProgress, JuiceTable, JuiceCard } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { apiResource } from '../shared/resource';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { PlainTextPipe, ReasonPipe, ReasonTextPipe, SubjectPipe, TimePipe, TimeText, subjectLabel, formatValue, templateUnit } from '../shared/format';
import { EvidenceRow, evidenceRows } from '../shared/evidence';
import { SeverityBadge } from '../shared/severity';
import { ConsoleRoles, NeedsRole } from '../shared/roles';
import { LoadError } from '../shared/load-error';
import { ContextBar, HealthBadge } from '../shared/ui';
import { loadErrorText, problemText } from '../shared/telemetry';
import { ModuleSlots } from '../modules/module-slots';
import { AlertBaseline } from '../shared/alert-baseline';
import { EvidenceSections } from '../shared/evidence-sections';

/**
 * One alert (Console requirements §14): evidence, lifecycle history, the subject's health and reasons, the way into
 * the investigation, and acknowledgement for operators.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AlertBaseline, JuiceInput, JuiceField, JuiceButton, JuiceTable, JuiceGrid, JuiceCard, LinkPipe, RouterLink, SubjectPipe, PlainTextPipe, ReasonTextPipe, FormsModule, JuiceProgress, ContextBar, HealthBadge, SeverityBadge, TimePipe, TimeText, ReasonPipe, ModuleSlots, EvidenceSections, LoadError, NeedsRole],
  template: `
    <jc-context-bar>
      <a [routerLink]="['alerts'] | jcLink" [queryParams]="ctx.keep()" class="jc-crumb">Alerts</a><span class="jc-crumb-sep">›</span>
      <h1 data-testid="alert-title">{{ rule()?.name ?? detail.value()?.alert?.rule ?? '…' }}</h1>
    </jc-context-bar>
    @if (detail.isLoading()) { <juice-progress class="jc-loading-bar" label="Loading" /> }
    @if (detail.error()) { <jc-load-error what="the alert" [detail]="error()" (retry)="detail.reload()" /> }
    @if (detail.value(); as d) {
      <div class="jc-summary">
        <jc-severity [severity]="d.alert.severity" />
        <strong>{{ d.alert.state }}</strong>
        <span [attr.title]="d.alert.subjectKey">{{ d.alert.subjectKey | jcSubject }}</span>
        @if (rule(); as r) { <span class="jc-muted">Rule: <a class="jc-text-link" data-testid="alert-rule" [routerLink]="['rules'] | jcLink" [queryParams]="ctx.keep({ rule: r.key })">{{ r.name }}</a></span> }
        @if (d.explanation; as e) {
          <p data-testid="alert-why">{{ e.why | jcReasonText }}</p>
          <p class="jc-muted" data-testid="alert-resolves">{{ e.resolves | jcReasonText }}</p>
        } @else if (d.alert.noData) { <span class="jc-muted">no data at the last evaluation: state kept</span> }
        <div class="jc-summary-actions" data-testid="alert-actions">
        @if (d.alert.subjectType === 'service' && d.alert.subjectId) {
          <a juiceButton variant="primary" [routerLink]="['services', d.alert.subjectId] | jcLink" [queryParams]="investigate(d.alert.environment)">Investigate</a>
          <!-- A failed scrape is the Collector not scraping the target, not the service erring: its error traces say nothing about it (#215). -->
          @if (!scrape()) {
            <a juiceButton [routerLink]="['services', d.alert.subjectId] | jcLink" [queryParams]="investigate(d.alert.environment, { tab: 'traces', status: 'error' })">Error traces</a>
          }
        }
        @if (integrationId(d.alert.subjectType, d.alert.subjectKey); as integration) {
          <a juiceButton variant="primary" data-testid="alert-open-integration" [routerLink]="['integrations', integration] | jcLink" [queryParams]="ctx.keep()">Open the integration</a>
        }
        @for (l of d.links; track l.url) { <a juiceButton variant="ghost" [href]="l.url" target="_blank" rel="noopener">{{ l.title }} ↗</a> }
        @if (d.alert.state !== 'Resolved') {
          @if (roles.has('operator')) {
            <a juiceButton data-testid="alert-open-incident" [routerLink]="['incidents'] | jcLink" [queryParams]="incidentLink(d.alert.id, d.alert.rule, d.alert.subjectKey)">Open an incident</a>
            @if (d.alert.subjectType !== 'integration') {
              <a juiceButton data-testid="alert-silence" [routerLink]="['silences'] | jcLink" [queryParams]="silenceLink(d.alert.subjectKey, d.alert.environment, d.alert.subjectType, d.alert.rule)">Silence this</a>
            }
          } @else {
            <button juiceButton type="button" disabled data-testid="alert-open-incident" aria-describedby="alert-needs-role">Open an incident</button>
            @if (d.alert.subjectType !== 'integration') {
              <button juiceButton type="button" disabled data-testid="alert-silence" aria-describedby="alert-needs-role">Silence this</button>
            }
            <jc-needs-role role="operator" [id]="'alert-needs-role'" />
          }
        }
        </div>
      </div>
      @if (notifications.value(); as n) {
        @for (s of n.silences; track s.id) {
          <p class="jc-notice" data-testid="alert-silenced">Notifications are held until {{ s.endsAt | jcTime }}: “{{ s.comment }}” ({{ s.createdBy }}). The alert itself still fires and resolves.</p>
        }
        @for (i of n.incidents; track i.id) {
          <p>In incident <a class="jc-text-link" [routerLink]="['incidents', i.id] | jcLink" [queryParams]="ctx.keep()">{{ i.title }}</a> ({{ i.state }})</p>
        }
      }
      <juice-grid min="22.5rem">
        <section juiceCard class="jc-card" data-testid="alert-evidence"><h2>Evidence</h2>
          @if (evidence(d.evidence); as rows) {
            @if (rows.length) { <table class="jc-kv"><tbody>@for (e of rows; track e.key) { <tr [attr.title]="e.key"><th>{{ e.label }}</th><td>{{ e.value }}</td></tr> }</tbody></table> }
            @else { <p class="jc-muted">None</p> }
          }
        </section>
        <section juiceCard class="jc-card">
          <h2>Subject health</h2>
          @if (scrape()) {
            <p class="jc-muted jc-small" data-testid="alert-health-scope">Health is read from the service's own telemetry. This alert is about its Prometheus scrape target, which the Collector can't scrape, so the service can be healthy while it fires.</p>
          }
          @for (h of d.subjectHealth; track h.subjectId + h.environment) {
            <p><jc-health [state]="h.state" [stale]="h.stale" /> {{ h.environment }}</p>
            <ul class="jc-reasons">@for (r of h.reasons; track r) { <li>{{ r | reason }}</li> }</ul>
          } @empty { <p class="jc-muted">No health for this subject.</p> }
        </section>
      </juice-grid>
      <jc-alert-baseline [alert]="d.alert" [evidence]="d.evidence" />
      <section juiceCard class="jc-card" data-testid="alert-related">
        <h2>Around this alert</h2>
        @if (related.value(); as r) {
          <p class="jc-notice" data-testid="alert-related-note">{{ r.note }}</p>
          <table juiceTable class="jc-table">
            <thead><tr><th>When</th><th>What</th><th>Why it's related</th></tr></thead>
            <tbody>
            @for (i of r.items; track i.type + i.id) {
              <tr>
                <td class="jc-nowrap">{{ i.at | jcTime: 'second' }}</td>
                <td><strong>{{ i.title | jcPlain }}</strong>@if (i.detail) { <div class="jc-muted jc-small">{{ i.detail | jcPlain }}</div> }</td>
                <td class="jc-small"><ul class="jc-reasons">@for (x of i.reasons; track x.code) { <li>{{ x.text | jcReasonText }} <span class="jc-muted">(weight {{ x.points }})</span></li> }</ul></td>
              </tr>
            } @empty { <tr><td colspan="3" class="jc-muted">No changes or dependency health changes in the 2 hours before this alert.</td></tr> }
          </tbody></table>
          @if (d.alert.subjectId && d.alert.subjectType === 'service') {
            <a juiceButton [routerLink]="['timeline'] | jcLink" [queryParams]="timelineLink(d.alert.subjectId, d.alert.environment, r.breachStartedAt)">Open the timeline</a>
          }
        }
        @if (related.error()) { <jc-load-error what="what happened around this alert" [detail]="relatedError()" (retry)="related.reload()" /> }
      </section>
      <jc-module-slots kind="alert" placement="related" [subjectId]="id()" />
      <section juiceCard class="jc-card" data-testid="alert-notifications">
        <h2>Notifications</h2>
        @if (notifications.value(); as n) {
          @if (correlation(n.correlationKey); as link) {
            @if (link.href) { <p><a data-testid="alert-deliveries-link" [href]="link.href">Deliveries and escalation</a></p> }
            @else { <p><a data-testid="alert-deliveries-link" [routerLink]="link.route">Deliveries and escalation</a></p> }
          } @else { <p class="jc-muted jc-small">Deliveries and escalation are on the Notifications pages, which this host has not mounted.</p> }
        }
        @if (notifications.error()) { <jc-load-error what="the alert's notifications" [detail]="notificationsError()" (retry)="notifications.reload()" /> }
      </section>
      <section juiceCard class="jc-card">
        <h2>History</h2>
        <table juiceTable class="jc-table" data-testid="alert-history">
          <thead><tr><th>When</th><th>Change</th><th>Reason</th><th>Value</th></tr></thead>
          <tbody>
          @for (t of d.history; track t.at + t.to) {
            <tr><td>{{ t.at | jcTime: 'second' }}</td><td>{{ t.from ?? '—' }} → <strong>{{ t.to }}</strong></td><td>{{ t.reason | reason }}</td><td>{{ historyValue(d.evidence, t.value) }}</td></tr>
          }
        </tbody></table>
      </section>
      <section juiceCard class="jc-card">
        <h2>Acknowledgement</h2>
        @if (d.alert.acknowledgedAt) {
          <p>By <strong>{{ d.alert.acknowledgedBy }}</strong> <jc-time [at]="d.alert.acknowledgedAt" mode="relative" />@if (d.acknowledgeComment) {: “{{ d.acknowledgeComment }}”}</p>
        } @else if (d.alert.state !== 'Resolved') {
          <form (ngSubmit)="acknowledge()" class="jc-filter-form">
            <juice-field class="jc-field-wide" label="Comment"><input juiceInput name="comment" [(ngModel)]="comment" maxlength="1000" [disabled]="!roles.has('operator')"></juice-field>
            <button juiceButton variant="primary" type="submit" data-testid="alert-acknowledge" [disabled]="sending() || !roles.has('operator')" [attr.aria-describedby]="roles.has('operator') ? null : 'alert-ack-needs-role'">Acknowledge</button>
            <jc-needs-role role="operator" [id]="'alert-ack-needs-role'" />
          </form>
          @if (ackError()) { <p class="jc-error">{{ ackError() }}</p> }
        } @else { <p class="jc-muted">Resolved without acknowledgement.</p> }
      </section>
    }
    <jc-module-slots kind="alert" [subjectId]="id()" />
    <jc-evidence-sections target="alert" [subjectId]="id()" [skipCore]="true" />`,
})
export class AlertPage {
  protected readonly ctx = inject(ContextService);
  protected readonly roles = inject(ConsoleRoles);
  private readonly api = inject(ApiService);
  readonly id = input.required<string>();
  protected comment = '';
  protected readonly sending = signal(false);
  protected readonly ackError = signal('');

  protected readonly detail = apiResource({ params: () => this.id(), stream: ({ params }) => this.api.alert(params) });
  /** A scrape-target alert: its service's health and error traces aren't what it is about (#215). */
  protected readonly scrape = computed(() => this.detail.value()?.evidence['template'] === 'ScrapeTargetDown');
  protected readonly error = computed(() => loadErrorText(this.detail.error()));
  /** The alert's rule, for its name; without the rules (a deleted rule, a failed read) the key stands in and there is no link. */
  private readonly rules = apiResource({ params: () => this.id(), stream: () => this.api.rules() });
  protected readonly rule = computed(() => this.rules.value()?.items.find(r => r.key === this.detail.value()?.alert.rule) ?? null);
  protected readonly related = apiResource({ params: () => this.id(), stream: ({ params }) => this.api.relatedToAlert(params) });
  protected readonly relatedError = computed(() => loadErrorText(this.related.error()));
  protected readonly notifications = apiResource({ params: () => this.id(), stream: ({ params }) => this.api.alertNotifications(params) });
  protected readonly notificationsError = computed(() => loadErrorText(this.notifications.error()));
  private readonly links = inject(ObservabilityLinks);
  /** The admin page of the alert's correlation: an external link or a route, as the host mounted the pages. */
  protected correlation(key: string) { const l = this.links.correlation(key); return l ? { href: 'href' in l ? l.href : null, route: 'route' in l ? l.route : [] } : null; }
  /**
   * The evidence as rows a person reads (the rule's template by name, numbers with their unit, times with their zone); the API's key is each row's title. A MetricThreshold alert takes its unit from the evidence's own `unit`
   * (the evaluator's detail, when the metric has one); the alert payload carries no other, and the metric catalog is not fetched for this page, so without it the number has no unit. */
  protected evidence(evidence: Record<string, string>): EvidenceRow[] { return evidenceRows(evidence, evidence['unit']); }
  /** A history value in the rule's unit; no value is a dash, not zero. */
  protected historyValue(evidence: Record<string, string>, value: number | null): string {
    return formatValue(value, templateUnit(evidence['template'] ?? '', evidence['unit']));
  }
  incidentLink(alert: string, rule: string, subject: string) { return this.ctx.keep({ alert, title: `${rule} on ${subjectLabel(subject)}` }); }

  /** The instance an integration alert is about: its subject key is <c>integration:&lt;id&gt;</c> (32 hex digits), anything else gives no link. */
  integrationId(type: string, subject: string): string | null {
    return type === 'integration' ? /^integration:([0-9a-f]{32})$/.exec(subject)?.[1] ?? null : null;
  }

  /** The new-silence form, filled in for this alert's subject and rule. A deleted rule (`''`) leaves `rule` out: the service scope only. */
  silenceLink(subject: string, environment: string | null, type: string, rule: string | null = null) {
    // An environment's alert (`environment:<env>`) has the service subject type but no service: the form is scoped to the environment.
    const name = type === 'service' && subject.startsWith('service:') ? subject.replace(/^service:/, '').replace(/@[^@]*$/, '') : null;
    const host = type === 'host' ? subject.replace(/^host:/, '') : null;
    return this.ctx.keep({ service: name, environment, host, rule: rule?.trim() ? rule : null });
  }

  /** The service page over the alert's environment, from shortly before the breach. */
  /** The service's timeline from 2 hours before the breach to 1 hour after. */
  timelineLink(service: string, environment: string | null, breach: string) {
    const at = new Date(breach).getTime();
    return this.ctx.keep({ service, env: environment, range: null, from: new Date(at - 2 * 3_600_000).toISOString(), to: new Date(at + 3_600_000).toISOString() });
  }

  investigate(environment: string | null, extra: Record<string, string> = {}) {
    const alert = this.detail.value()?.alert;
    const start = alert?.breachStartedAt ? new Date(alert.breachStartedAt).getTime() - 15 * 60_000 : null;
    const end = alert?.resolvedAt ? new Date(alert.resolvedAt).getTime() + 5 * 60_000 : Date.now();
    const window = start && end - start <= 24 * 3_600_000
      ? { from: new Date(start).toISOString(), to: new Date(end).toISOString(), range: null } : {};
    return this.ctx.keep({ env: environment, ...window, ...extra });
  }

  acknowledge() {
    if (this.sending() || !this.roles.has('operator')) return;
    this.sending.set(true);
    this.ackError.set('');
    this.api.acknowledge(this.id(), this.comment).subscribe({
      next: () => { this.sending.set(false); this.detail.reload(); this.notifications.reload(); },
      error: e => {
        this.sending.set(false);
        this.ackError.set((e as { status?: number }).status === 403 ? 'Acknowledging needs the operator or admin role.' : problemText(e));
      },
    });
  }
}
