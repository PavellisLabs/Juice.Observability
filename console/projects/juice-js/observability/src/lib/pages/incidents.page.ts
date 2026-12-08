import { LinkPipe } from '../core/options';
import { JuiceCheckbox, JuiceOption, JuiceSelect, JuiceInput, JuiceField, JuiceButton, JuiceProgress, JuiceTable, JuiceCard } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, ElementRef, OnInit, computed, inject, input, linkedSignal, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { LoadError } from '../shared/load-error';
import { FieldError, FormMarks } from '../shared/form-errors';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { assigneeLabel, assigneeQuery } from '../core/incident-assignment-api';
import { IncidentSummary } from '../core/models';
import { OBSERVABILITY_OPTIONS } from '../core/options';
import { PlainTextPipe, TimePipe } from '../shared/format';
import { apiResource } from '../shared/resource';
import { ConsoleRoles, NeedsRole } from '../shared/roles';
import { SeverityBadge } from '../shared/severity';
import { loadErrorText, problemText } from '../shared/telemetry';
import { ContextBar } from '../shared/ui';
import { FilterToolbar } from '../shared/filter-toolbar';

/** Operational work grouped across alerts: what's being handled, by state, and starting a new one, usually from an alert. */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FilterToolbar, JuiceCheckbox, JuiceOption, JuiceSelect, JuiceInput, JuiceField, JuiceButton, JuiceTable, JuiceCard, LinkPipe, RouterLink, TimePipe, PlainTextPipe, FormsModule, JuiceProgress, ContextBar, FieldError, LoadError, NeedsRole, SeverityBadge],
  template: `
    <jc-context-bar><h1>Incidents</h1><span class="jc-spacer"></span>
      <button juiceButton variant="primary" type="button" data-testid="incident-new" aria-controls="incident-new-form" [attr.aria-expanded]="creating()"
        (click)="creating.set(!creating())">New incident</button>
    </jc-context-bar>
    <jc-filter-toolbar label="Filter incidents">
        <juice-select label="State" [ngModel]="state()" (ngModelChange)="state.set($event)" name="state">
          <juice-option value="">Any state</juice-option><juice-option value="open">Open</juice-option><juice-option value="investigating">Investigating</juice-option><juice-option value="mitigated">Mitigated</juice-option><juice-option value="resolved">Resolved</juice-option>
        </juice-select>
      <label class="jc-check" data-testid="incidents-mine"><input type="checkbox" juiceCheckbox [ngModel]="mine()" (ngModelChange)="mine.set($event)" name="mine"> Assigned to me</label>
    </jc-filter-toolbar>
    @if (incidents.isLoading()) { <juice-progress class="jc-loading-bar" label="Loading" /> }
    @if (incidents.error()) { <jc-load-error what="incidents" [detail]="error()" (retry)="incidents.reload()" /> }
    @if (creating()) {
    <section juiceCard class="jc-card" id="incident-new-form">
      <h2>New incident</h2>
      <form class="jc-form" data-testid="incident-form" (ngSubmit)="create()" novalidate>
        <div class="jc-field jc-field-wide"><juice-field class="jc-field-wide" label="Title"><input juiceInput name="titleField" data-field="title" data-testid="incident-title" [(ngModel)]="titleField" (ngModelChange)="marks.clear('title')" maxlength="200" required [attr.aria-invalid]="marks.bad('title')" [attr.aria-describedby]="marks.describedBy('title')"></juice-field><jc-field-error field="title" [messages]="marks.msgs('title')" /></div>
        <juice-field class="jc-field-md" label="Severity">
          <juice-select name="severity" data-testid="incident-severity" [(ngModel)]="severity"><juice-option value="">From its alerts</juice-option><juice-option value="Info">Info</juice-option><juice-option value="Warning">Warning</juice-option><juice-option value="Critical">Critical</juice-option></juice-select>
        </juice-field>
        <juice-field class="jc-field-wide" label="Note"><input juiceInput name="note" [(ngModel)]="note" maxlength="2000"></juice-field>
        @if (alert()) { <span class="jc-muted jc-small" data-testid="incident-with-alert">With the alert you came from.</span> }
        <div class="jc-form-actions">
          <button juiceButton variant="primary" type="submit" data-testid="incident-save" [disabled]="saving() || !roles.has('operator')" [attr.aria-describedby]="roles.has('operator') ? null : 'incident-save-needs-role'">Open incident</button>
          <jc-needs-role role="operator" [id]="'incident-save-needs-role'" />
          <button juiceButton variant="ghost" type="button" data-testid="incident-cancel" (click)="creating.set(false)">Cancel</button>
          @if (saveError()) { <span class="jc-error" data-testid="incident-error">{{ saveError() }}</span> }
        </div>
      </form>
    </section>
    }
    <table juiceTable class="jc-table" data-testid="incidents">
      <thead><tr><th>Incident</th><th>Severity</th><th>State</th><th>Assignee</th><th>Opened</th><th>By</th><th>Last change</th></tr></thead>
      <tbody>
        @for (i of incidents.value()?.items ?? []; track i.id) {
          <tr>
            <td><a [routerLink]="['incidents', i.id] | jcLink" [queryParams]="ctx.keep({ alert: null, title: null })"><span [attr.title]="i.title">{{ i.title | jcPlain }}</span></a></td>
            <td><jc-severity [severity]="i.severity" /></td>
            <td>{{ i.state }}</td>
            <td data-testid="incident-assignee-cell">{{ label(i) }}</td>
            <td class="jc-nowrap">{{ i.createdAt | jcTime }}</td>
            <td>{{ i.createdBy }}</td>
            <td class="jc-nowrap">{{ i.updatedAt | jcTime }}</td>
          </tr>
        } @empty { @if (incidents.hasValue()) { <tr><td colspan="7" class="jc-muted" data-testid="incidents-empty">No incidents. Open one from an alert's page (Open an incident).</td></tr> } }
      </tbody>
    </table>`,
})
export class IncidentsPage implements OnInit {
  protected readonly ctx = inject(ContextService);
  protected readonly roles = inject(ConsoleRoles);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly base = inject(OBSERVABILITY_OPTIONS).basePath;
  /** From an alert's "Open an incident". */
  readonly alert = input<string>();
  readonly title = input<string>();
  /** The New incident form: open when the page is reached from an alert ("Open an incident"), otherwise behind its button. */
  protected readonly creating = linkedSignal(() => !!this.alert() || !!this.title());
  protected readonly state = signal('');
  private readonly el = inject<ElementRef<HTMLElement>>(ElementRef);
  protected readonly marks = new FormMarks();
  protected readonly saving = signal(false);
  protected readonly saveError = signal('');
  protected titleField = '';
  protected severity = '';
  protected note = '';

  /** Only the incidents assigned to the signed-in person (`assignee=me`). */
  protected readonly mine = signal(false);

  protected readonly incidents = apiResource({
    params: () => ({ state: this.state(), mine: this.mine() }),
    stream: ({ params }) => this.api.incidents({ state: params.state, ...assigneeQuery(params.mine) }),
  });
  protected label(i: IncidentSummary): string { return assigneeLabel(i); }
  protected readonly error = computed(() => loadErrorText(this.incidents.error()));

  ngOnInit() { this.titleField = this.title() ?? ''; }

  protected create() {
    if (this.saving() || !this.roles.has('operator')) return;
    if (!this.titleField.trim()) { this.marks.mark({ title: ['Title: say what happened.'] }, '', ['title'], this.el.nativeElement); return; }
    this.marks.reset();
    this.saving.set(true);
    this.saveError.set('');
    const alert = this.alert();
    this.api.createIncident({ title: this.titleField, severity: this.severity || undefined, note: this.note, alertIds: alert ? [alert] : [] }).subscribe({
      next: incident => {
        this.saving.set(false);
        const base = (this.base ?? '/').replace(/\/$/, '');
        void this.router.navigate([`${base}/incidents/${incident.id}`], { queryParams: this.ctx.keep({ alert: null, title: null }) });
      },
      error: e => { this.saving.set(false); this.saveError.set((e as { status?: number }).status === 403 ? 'Opening an incident needs the operator or admin role.' : problemText(e)); },
    });
  }
}
