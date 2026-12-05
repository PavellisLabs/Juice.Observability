import { LinkPipe } from '../core/options';
import { JuiceTable, JuiceCard } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, Injector, computed, inject, input, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { MatSelectModule } from '@angular/material/select';
import { RouterLink } from '@angular/router';
import { Observable } from 'rxjs';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { AssignedIncidentDetail, ASSIGN_TO_ME, UNASSIGNED, IncidentAssignmentApi, assignBody, assigneeChoices } from '../core/incident-assignment-api';
import { IncidentDetail, IncidentEvent } from '../core/models';
import { InlineConfirm, afterReload } from '../shared/confirm';
import { PlainTextPipe, SubjectPipe, TimePipe } from '../shared/format';
import { LoadError } from '../shared/load-error';
import { apiResource } from '../shared/resource';
import { ConsoleRoles, NeedsRole } from '../shared/roles';
import { SeverityBadge } from '../shared/severity';
import { loadErrorText, problemText } from '../shared/telemetry';
import { ContextBar } from '../shared/ui';
import { ModuleSlots } from '../modules/module-slots';

/** What each move is called, and the step that follows each state (Open to Investigating to Mitigated to Resolved, and back from Resolved). */
const MOVE_LABEL: Record<string, string> = { Investigating: 'Start investigating', Mitigated: 'Mark mitigated', Resolved: 'Mark resolved' };
const NEXT: Record<string, string> = { Open: 'Investigating', Investigating: 'Mitigated', Mitigated: 'Resolved', Resolved: 'Investigating' };
const MOVES: Record<string, string[]> = {
  Open: ['Investigating', 'Mitigated', 'Resolved'],
  Investigating: ['Mitigated', 'Resolved'],
  Mitigated: ['Investigating', 'Resolved'],
  Resolved: ['Investigating'],
};

/** One incident: its state and the moves from it, its alerts, and who did what. Resolving it changes no alert, and says so if some are still open. */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceTable, JuiceCard, LinkPipe, RouterLink, TimePipe, SubjectPipe, PlainTextPipe, FormsModule, MatButtonModule, MatFormFieldModule, MatInputModule, MatProgressBarModule, MatSelectModule, ContextBar, ModuleSlots,
    LoadError, InlineConfirm, NeedsRole, SeverityBadge],
  template: `
    <jc-context-bar>
      <a [routerLink]="['incidents'] | jcLink" [queryParams]="ctx.keep()" class="jc-crumb">Incidents</a><span class="jc-crumb-sep">›</span>
      <h1 [attr.title]="detail.value()?.incident?.title ?? null">{{ (detail.value()?.incident?.title | jcPlain) || '…' }}</h1>
    </jc-context-bar>
    @if (detail.isLoading()) { <mat-progress-bar class="jc-loading-bar" mode="indeterminate" /> }
    @if (detail.error()) { <jc-load-error what="the incident" [detail]="error()" (retry)="detail.reload()" /> }
    @if (detail.value(); as d) {
      <div class="jc-summary">
        <jc-severity [severity]="d.incident.severity" />
        <strong data-testid="incident-state">{{ d.incident.state }}</strong>
        <span class="jc-muted">Opened by {{ d.incident.createdBy }} {{ d.incident.createdAt | jcTime }}</span>
      </div>
      @if (d.incident.state !== 'Resolved' && d.openAlerts > 0) {
        <p class="jc-notice" data-testid="incident-open-alerts">{{ d.openAlerts }} of its alerts {{ d.openAlerts === 1 ? 'is' : 'are' }} still open. Resolving the incident won't change them.</p>
      }
      <section juiceCard class="jc-card" data-testid="incident-assignee">
        <h2>Assignee</h2>
        <p data-testid="incident-assignee-name"><strong>{{ assigned(d).incident?.assignee?.name ?? 'Unassigned' }}</strong>
          @if (assigned(d).incident?.assignedAt; as at) { <span class="jc-muted"> since {{ at | jcTime }}</span> }</p>
        @if (d.incident.state !== 'Resolved') {
          <form class="jc-form" (ngSubmit)="assign(selected())">
            <mat-form-field subscriptSizing="dynamic" class="jc-field-wide"><mat-label>Assign to</mat-label>
              <mat-select name="assignee" data-testid="incident-assignee-select" [ngModel]="selected()" (ngModelChange)="picked.set($event)" [disabled]="!roles.has('operator')">
                @for (c of choices(); track c.value) { <mat-option [value]="c.value">{{ c.label }}</mat-option> }
              </mat-select>
            </mat-form-field>
            <button mat-stroked-button type="submit" data-testid="incident-assign" [disabled]="assigning() || !roles.has('operator')" [attr.aria-describedby]="describedBy()">Assign</button>
            <button mat-stroked-button type="button" data-testid="incident-assign-me" [disabled]="assigning() || !roles.has('operator')" [attr.aria-describedby]="describedBy()" (click)="assign(me)">Assign to me</button>
            <jc-needs-role role="operator" [id]="'incident-assign-needs-role'" />
            @if (assignError()) { <span class="jc-error" data-testid="incident-assign-error">{{ assignError() }}</span> }
          </form>
        }
      </section>
      <section juiceCard class="jc-card">
        <h2>Move or note</h2>
        <form class="jc-form" (ngSubmit)="note()">
          <mat-form-field subscriptSizing="dynamic" class="jc-field-wide"><mat-label>Comment or note</mat-label><input matInput name="text" data-testid="incident-text" [(ngModel)]="text" maxlength="2000"></mat-form-field>
          <button mat-stroked-button type="submit" data-testid="incident-note" [disabled]="sending() || !roles.has('operator')" [attr.aria-describedby]="describedBy('incident-action-needs-role')">Add note</button>
          @for (m of moves(d.incident.state); track m) {
            @if (m === 'Resolved') {
              <jc-confirm [label]="moveLabel(d.incident.state, m)" question="Resolve this incident?" [primary]="isNext(d.incident.state, m)" testid="incident-move-Resolved" [busy]="sending()" [disabled]="!roles.has('operator')"
                [describedBy]="describedBy('incident-action-needs-role')" (confirmed)="move(m)" />
            } @else if (isNext(d.incident.state, m)) {
              <button mat-flat-button type="button" class="jc-primary-action" [attr.data-testid]="'incident-move-' + m" [disabled]="sending() || !roles.has('operator')" [attr.aria-describedby]="describedBy('incident-action-needs-role')" (click)="move(m)">{{ moveLabel(d.incident.state, m) }}</button>
            } @else {
              <button mat-stroked-button type="button" [attr.data-testid]="'incident-move-' + m" [disabled]="sending() || !roles.has('operator')" [attr.aria-describedby]="describedBy('incident-action-needs-role')" (click)="move(m)">{{ moveLabel(d.incident.state, m) }}</button>
            }
          }
          <jc-needs-role role="operator" [id]="'incident-action-needs-role'" />
          @if (actionError()) { <span class="jc-error" data-testid="incident-action-error">{{ actionError() }}</span> }
        </form>
      </section>
      <section juiceCard class="jc-card" data-testid="incident-alerts">
        <h2>Alerts</h2>
        <table juiceTable class="jc-table"><tbody>
          @for (a of d.alerts; track a.id) {
            <tr>
              <td><a [routerLink]="['alerts', a.id] | jcLink" [queryParams]="ctx.keep()">{{ a.rule }}</a></td>
              <td [attr.title]="a.subjectKey">{{ a.subjectKey | jcSubject }}</td><td><jc-severity [severity]="a.severity" /></td><td>{{ a.state }}</td>
              <td class="jc-row-actions">
                <jc-confirm label="Remove" question="Remove this alert from the incident?" [testid]="'incident-remove-' + a.id" [busy]="removing().includes(a.id)"
                  [disabled]="!roles.has('operator')" [describedBy]="describedBy('incident-action-needs-role')" (confirmed)="removeAlert(a.id)" />
              </td>
            </tr>
          } @empty { <tr><td class="jc-muted">None. Open an alert and use “Open an incident”, or add one through the API.</td></tr> }
        </tbody></table>
      </section>
      <jc-module-slots kind="incident" [subjectId]="id()" />
      <section juiceCard class="jc-card" data-testid="incident-events">
        <h2>What happened</h2>
        <table juiceTable class="jc-table"><tbody>
          @for (e of d.events; track $index) {
            <tr>
              <td class="jc-nowrap">{{ e.at | jcTime: 'second' }}</td>
              <td>{{ e.actor }}</td>
              <td><strong>{{ describe(e) }}</strong>@if (e.text && e.type !== 'assigned') { <div>{{ e.text }}</div> }</td>
            </tr>
          }
        </tbody></table>
      </section>
    }`,
})
export class IncidentPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly assignApi = inject(IncidentAssignmentApi);
  private readonly injector = inject(Injector);
  protected readonly roles = inject(ConsoleRoles);
  readonly id = input.required<string>();
  protected text = '';
  protected readonly me = ASSIGN_TO_ME;
  protected readonly sending = signal(false);
  protected readonly assigning = signal(false);
  protected readonly actionError = signal('');
  protected readonly assignError = signal('');
  /** The alerts whose removal is in flight: one row's confirm doesn't block another's. */
  protected readonly removing = signal<readonly string[]>([]);
  /** What the picker shows while the person hasn't chosen: the current assignee. */
  protected readonly picked = signal<string | null>(null);

  protected readonly detail = apiResource({ params: () => this.id(), stream: ({ params }) => this.api.incident(params) });
  /** The people to choose from (operators and admins; a viewer's request would be refused, so it isn't made). Their names are text. */
  private readonly people = apiResource({ params: () => (this.roles.has('operator') ? this.id() : undefined), stream: () => this.assignApi.assignees() });
  /** The picker's empty choice reads "No one": "Unassigned" is the state, said once, on the assignee line. */
  protected readonly choices = computed(() => assigneeChoices(this.people.value() ?? [], this.assigned(this.detail.value()).incident?.assignee)
    .map(c => (c.value === UNASSIGNED ? { ...c, label: 'No one' } : c)));
  protected readonly selected = computed(() => this.picked() ?? this.assigned(this.detail.value()).incident?.assignee?.subject ?? '');
  protected readonly error = computed(() => loadErrorText(this.detail.error()));

  /** The id of the note beside a disabled control, for `aria-describedby`; null when the user may act. */
  protected describedBy(id = 'incident-assign-needs-role'): string | null { return this.roles.has('operator') ? null : id; }
  /** The detail with the assignee the API adds (the model stays as it is: an intersection type of its own). */
  protected assigned(d: IncidentDetail | undefined): Partial<AssignedIncidentDetail> { return (d ?? {}) as Partial<AssignedIncidentDetail>; }

  /** `choice` is a person's subject, `me`, or empty for nobody. Apart from the note's form: a comment being typed is kept. */
  protected assign(choice: string) {
    if (this.assigning() || !this.roles.has('operator')) return;
    this.assigning.set(true);
    this.assignError.set('');
    this.assignApi.assign(this.id(), assignBody(choice).subject).subscribe({
      next: () => { this.assigning.set(false); this.picked.set(null); this.detail.reload(); },
      error: e => {
        this.assigning.set(false);
        this.assignError.set((e as { status?: number }).status === 403 ? 'This needs the operator or admin role.' : problemText(e));
      },
    });
  }

  protected moves(state: string): string[] { return MOVES[state] ?? []; }
  /** The move named as an action: from Resolved, Investigating is a reopening. */
  protected moveLabel(state: string, to: string): string { return state === 'Resolved' && to === 'Investigating' ? 'Reopen' : MOVE_LABEL[to] ?? to; }
  /** The one next step from a state, emphasised; the other moves are there but quieter. */
  protected isNext(state: string, to: string): boolean { return NEXT[state] === to; }

  protected describe(e: IncidentEvent): string {
    switch (e.type) {
      case 'created': return 'Opened';
      case 'state': return `${e.from} → ${e.to}`;
      case 'note': return 'Note';
      case 'alert_added': return 'Alert added';
      case 'alert_removed': return 'Alert removed';
      case 'assigned': return e.text ? `Assigned to ${e.text}` : 'Assignee removed';
      default: return e.type;
    }
  }

  /** Runs one change. While it is in flight a second one is ignored, and a failure (the other tab got there first: 404 or 409) reloads the page, so what it shows is current. The flag stays up until that reload is done. */
  private run<T>(request: () => Observable<T>, done: () => void = () => this.sending.set(false)) {
    if (this.sending() || !this.roles.has('operator')) return;
    this.sending.set(true);
    this.actionError.set('');
    request().subscribe({
      next: () => { this.text = ''; afterReload(this.detail, this.injector, done); },
      error: e => { this.actionError.set((e as { status?: number }).status === 403 ? 'This needs the operator or admin role.' : problemText(e)); afterReload(this.detail, this.injector, done); },
    });
  }

  protected move(to: string) { this.run(() => this.api.moveIncident(this.id(), to, this.text)); }
  protected note() { this.run(() => this.api.addIncidentNote(this.id(), this.text)); }

  protected removeAlert(alertId: string) {
    if (this.removing().includes(alertId) || !this.roles.has('operator')) return;
    this.removing.update(r => [...r, alertId]);
    this.actionError.set('');
    const done = () => this.removing.update(r => r.filter(x => x !== alertId));
    this.api.removeIncidentAlert(this.id(), alertId).subscribe({
      next: () => afterReload(this.detail, this.injector, done),
      error: e => { this.actionError.set((e as { status?: number }).status === 403 ? 'This needs the operator or admin role.' : problemText(e)); afterReload(this.detail, this.injector, done); },
    });
  }
}
