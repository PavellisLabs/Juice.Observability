import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { JuiceTable, JuiceCard } from '@juice-js/ui';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatCheckboxModule } from '@angular/material/checkbox';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { MatRadioModule } from '@angular/material/radio';
import { MatSelectModule } from '@angular/material/select';
import { Router } from '@angular/router';
import { Observable, isObservable } from 'rxjs';
import { InlineConfirm, afterReload } from '../shared/confirm';
import { TimePipe } from '../shared/format';
import { LoadError } from '../shared/load-error';
import { ConsoleRoles, NeedsRole } from '../shared/roles';
import { ApiService } from '../core/api.service';
import { Silence } from '../core/models';
import { parseSubjectKeys, subjectKeysOf } from '../core/silence-subjects';
import { FieldError, FormMarks, SILENCE_FIELDS, ruleFieldErrors } from '../shared/form-errors';
import { apiResource } from '../shared/resource';
import { loadErrorText, problemText } from '../shared/telemetry';
import { ContextBar } from '../shared/ui';

/**
 * Silences and maintenance windows. Alerts go on firing and resolving under one: only what is sent changes, and what was held is sent when it ends if it still matters. Every
 * silence has an end and a reason, and shows how much it's holding, so a forgotten one can't quietly hide an outage.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceTable, JuiceCard, TimePipe, FormsModule, MatButtonModule, MatCheckboxModule, MatFormFieldModule, MatInputModule, MatProgressBarModule, MatRadioModule, MatSelectModule, ContextBar, FieldError, LoadError,
    InlineConfirm, NeedsRole],
  template: `
    <jc-context-bar>
      <h1>Silences</h1>
      <span class="jc-spacer"></span>
      <mat-checkbox [ngModel]="showAll()" (ngModelChange)="showAll.set($event)" data-testid="silences-all">Include ended</mat-checkbox>
    </jc-context-bar>
    @if (silences.isLoading()) { <mat-progress-bar class="jc-loading-bar" mode="indeterminate" /> }
    @if (silences.error()) { <jc-load-error what="silences" [detail]="error()" (retry)="silences.reload()" /> }

    @if (!roles.has('operator')) {
      <p class="jc-muted" data-testid="silence-viewer-note">Creating a silence needs the operator or admin role. Existing silences are listed below.</p>
    } @else {
    <section juiceCard class="jc-card">
      <h2>New</h2>
      <form class="jc-form jc-form-grid" data-testid="silence-form" (ngSubmit)="create()" novalidate>
        <div class="jc-field"><mat-form-field subscriptSizing="dynamic"><mat-label>Kind</mat-label>
          <mat-select name="kind" data-testid="silence-kind" data-field="kind" [(ngModel)]="kind" [attr.aria-describedby]="marks.describedBy('kind')"><mat-option value="Silence">Silence, from now</mat-option><mat-option value="Maintenance">Maintenance window</mat-option></mat-select>
        </mat-form-field><jc-field-error field="kind" [messages]="marks.msgs('kind')" /></div>
        <div class="jc-field jc-field-wide"><mat-form-field subscriptSizing="dynamic" class="jc-field-wide"><mat-label>Why</mat-label><input matInput name="comment" data-field="comment" data-testid="silence-comment" [(ngModel)]="comment" (ngModelChange)="marks.clear('comment')" maxlength="500" required [attr.aria-invalid]="marks.bad('comment')" [attr.aria-describedby]="marks.describedBy('comment')"></mat-form-field><jc-field-error field="comment" [messages]="marks.msgs('comment')" /></div>
        @if (kind === 'Maintenance') {
          <div class="jc-field"><mat-form-field subscriptSizing="dynamic"><mat-label>Starts</mat-label><input matInput type="datetime-local" name="starts" data-field="starts" [(ngModel)]="starts" (ngModelChange)="marks.clear('starts')" [attr.aria-invalid]="marks.bad('starts')" [attr.aria-describedby]="marks.describedBy('starts')"></mat-form-field><jc-field-error field="starts" [messages]="marks.msgs('starts')" /></div>
          <div class="jc-field"><mat-checkbox name="weekly" data-field="weekly" [(ngModel)]="weekly" (ngModelChange)="marks.clear('weekly')" [attr.aria-describedby]="marks.describedBy('weekly')">Every week</mat-checkbox><jc-field-error field="weekly" [messages]="marks.msgs('weekly')" /></div>
        }
        <div class="jc-field"><mat-form-field subscriptSizing="dynamic"><mat-label>For (hours)</mat-label><input matInput type="number" min="0.1" step="0.5" name="hours" data-field="hours" data-testid="silence-hours" [(ngModel)]="hours" (ngModelChange)="marks.clear('hours')" required [attr.aria-invalid]="marks.bad('hours')" [attr.aria-describedby]="marks.describedBy('hours')"></mat-form-field><jc-field-error field="hours" [messages]="marks.msgs('hours')" /></div>
        <p class="jc-muted jc-small jc-form-actions">What to hold. Everything filled in must match.</p>
        @if (scoped()) {
          <fieldset class="jc-field jc-field-wide jc-form-actions" data-testid="silence-scope">
            <legend class="jc-small">What to hold</legend>
            <mat-radio-group name="scope" aria-label="What to hold" [(ngModel)]="scopeChoice" (ngModelChange)="pickScope($event)">
              <mat-radio-button value="rule" data-testid="silence-scope-rule">Only {{ prefillRule() }} on {{ scopeSubject() }}</mat-radio-button>
              <mat-radio-button value="service" data-testid="silence-scope-service">Every alert on {{ scopeSubject() }}</mat-radio-button>
            </mat-radio-group>
          </fieldset>
        }
        <div class="jc-field"><mat-form-field subscriptSizing="dynamic"><mat-label>Service</mat-label><input matInput name="service" data-field="service" data-testid="silence-service" [(ngModel)]="serviceField" (ngModelChange)="marks.clear('service')" [disabled]="all" [attr.aria-invalid]="marks.bad('service')" [attr.aria-describedby]="marks.describedBy('service')"></mat-form-field><jc-field-error field="service" [messages]="marks.msgs('service')" /></div>
        <div class="jc-field"><mat-form-field subscriptSizing="dynamic"><mat-label>Environment</mat-label><input matInput name="environment" data-field="environment" [(ngModel)]="environmentField" (ngModelChange)="marks.clear('environment')" [disabled]="all" [attr.aria-invalid]="marks.bad('environment')" [attr.aria-describedby]="marks.describedBy('environment')"></mat-form-field><jc-field-error field="environment" [messages]="marks.msgs('environment')" /></div>
        <div class="jc-field"><mat-form-field subscriptSizing="dynamic"><mat-label>Host</mat-label><input matInput name="host" data-field="host" [(ngModel)]="hostField" (ngModelChange)="marks.clear('host')" [disabled]="all" [attr.aria-invalid]="marks.bad('host')" [attr.aria-describedby]="marks.describedBy('host')"></mat-form-field><jc-field-error field="host" [messages]="marks.msgs('host')" /></div>
        <div class="jc-field"><mat-form-field subscriptSizing="dynamic"><mat-label>Rules, comma separated</mat-label><input matInput name="rules" data-field="rules" [(ngModel)]="rules" (ngModelChange)="marks.clear('rules')" [disabled]="all" [attr.aria-invalid]="marks.bad('rules')" [attr.aria-describedby]="marks.describedBy('rules')"></mat-form-field><jc-field-error field="rules" [messages]="marks.msgs('rules')" /></div>
        <div class="jc-field jc-field-wide"><mat-form-field subscriptSizing="dynamic" class="jc-field-wide"><mat-label>Subjects (service:…, host:…, integration:…)</mat-label><input matInput name="subjects" data-field="subjects" data-testid="silence-subjects" [(ngModel)]="subjects" (ngModelChange)="marks.clear('subjects')" [disabled]="all" [attr.aria-invalid]="marks.bad('subjects')" [attr.aria-describedby]="marks.describedBy('subjects')"></mat-form-field><jc-field-error field="subjects" [messages]="marks.msgs('subjects')" /></div>
        <div class="jc-field"><mat-form-field subscriptSizing="dynamic"><mat-label>Severity up to</mat-label>
          <mat-select name="maximum" data-field="maximum" [(ngModel)]="maximum" (ngModelChange)="marks.clear('maximum')" [disabled]="all" [attr.aria-describedby]="marks.describedBy('maximum')"><mat-option value="">Any</mat-option><mat-option value="Info">Info</mat-option><mat-option value="Warning">Warning</mat-option></mat-select>
        </mat-form-field><jc-field-error field="maximum" [messages]="marks.msgs('maximum')" /></div>
        <div class="jc-field"><mat-checkbox name="all" [(ngModel)]="all">Everything</mat-checkbox></div>
        @if (marks.summary()) { <p class="jc-error jc-small jc-form-actions" role="alert" data-testid="silence-error">{{ marks.summary() }}</p> }
        <div class="jc-form-actions">
          <button mat-flat-button type="submit" data-testid="silence-save" [disabled]="saving() || !roles.has('operator')" [attr.aria-describedby]="roles.has('operator') ? null : 'silence-save-needs-role'">{{ kind === 'Silence' ? 'Silence' : 'Schedule' }}</button>
          <jc-needs-role role="operator" [id]="'silence-save-needs-role'" />
          @if (cancelError()) { <span class="jc-error" data-testid="silence-cancel-error">{{ cancelError() }}</span> }
        </div>
      </form>
    </section>
    }

    <table juiceTable class="jc-table" data-testid="silences">
      <thead><tr><th>Why</th><th>Holds</th><th>When</th><th>Holding</th><th>By</th><th><span class="jc-sr-only">Actions</span></th></tr></thead>
      <tbody>
        @for (s of silences.value()?.items ?? []; track s.id) {
          <tr [class.jc-muted]="s.cancelledAt">
            <td><strong>{{ s.comment }}</strong><div class="jc-small">@if (s.active) { <span class="jc-badge jc-health-degraded">Active</span> } @else if (s.cancelledAt) { Cancelled by {{ s.cancelledBy }} } @else { {{ s.kind === 'Maintenance' ? 'Maintenance' : 'Silence' }} }</div></td>
            <td class="jc-small">{{ scope(s) }}</td>
            <td class="jc-nowrap jc-small">{{ s.startsAt | jcTime }} to {{ s.endsAt | jcTime }}@if (s.repeatWeekly) { <div>every week</div> }</td>
            <td>{{ s.held }}</td>
            <td>{{ s.createdBy }}</td>
            <td class="jc-row-actions">
              @if (!s.cancelledAt && !over(s)) {
                <jc-confirm label="End now" question="End this silence now?" [testid]="'silence-cancel-' + s.id" [busy]="ending().includes(s.id)"
                  [disabled]="!roles.has('operator')" [describedBy]="roles.has('operator') ? null : 'silence-cancel-needs-role-' + s.id" (confirmed)="cancel(s)" />
                <jc-needs-role role="operator" [id]="'silence-cancel-needs-role-' + s.id" />
              }
            </td>
          </tr>
        } @empty { @if (silences.hasValue()) { <tr><td colspan="6" class="jc-muted">No silences: every matching alert notifies.</td></tr> } }
      </tbody>
    </table>`,
})
export class SilencesPage {
  private readonly api = inject(ApiService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);
  private readonly router = inject(Router);
  protected readonly roles = inject(ConsoleRoles);
  /** Filled in from an alert's "Silence this". */
  readonly service = input<string>();
  readonly environment = input<string>();
  readonly host = input<string>();
  /** From an integration instance's "Silence this instance": the rule key and the one subject key. */
  readonly rule = input<string>();
  readonly subject = input<string>();

  protected readonly showAll = signal(false);
  protected readonly saving = signal(false);
  private readonly el = inject<ElementRef<HTMLElement>>(ElementRef);
  protected readonly marks = new FormMarks();
  protected readonly cancelError = signal('');
  protected kind = 'Silence';
  protected comment = '';
  protected hours = 1;
  protected starts = '';
  protected weekly = false;
  protected serviceField = '';
  protected environmentField = '';
  protected hostField = '';
  protected rules = '';
  protected subjects = '';
  protected maximum = '';
  protected all = false;
  /** The rule an alert's "Silence this" brought, kept apart from the typed field, and the choice between it and the whole service. */
  protected readonly prefillRule = signal('');
  protected readonly scopeSubject = signal('');
  protected readonly scoped = computed(() => !!this.prefillRule() && !!this.scopeSubject());
  protected scopeChoice: 'rule' | 'service' = 'rule';
  /** The silences whose end is in flight: one row's confirm doesn't block another's. */
  protected readonly ending = signal<readonly string[]>([]);

  protected readonly silences = apiResource({ params: () => ({ all: this.showAll() }), stream: ({ params }) => this.api.silences({ all: params.all || null }) });
  protected readonly error = computed(() => loadErrorText(this.silences.error()));

  constructor() {
    // The form follows the query parameters it was given: a navigation to this same page with others (the next alert's "Silence this") fills it again.
    effect(() => {
      const given = { service: this.service(), environment: this.environment(), host: this.host(), rule: this.rule(), subject: this.subject() };
      untracked(() => this.prefill(given));
    });
    this.watchTenant();
  }

  private prefill(given: { service?: string; environment?: string; host?: string; rule?: string; subject?: string }) {
    this.serviceField = given.service ?? '';
    this.environmentField = given.environment ?? '';
    this.hostField = given.host ?? '';
    this.rules = given.rule ?? '';
    this.subjects = given.subject ?? '';
    // From an alert: its rule and its service or host. The default holds only that rule there.
    const subject = (given.service ?? '').trim() || (given.host ?? '').trim();
    const rule = (given.rule ?? '').trim();
    this.prefillRule.set(rule && subject ? rule : '');
    this.scopeSubject.set(rule && subject ? subject : '');
    this.scopeChoice = 'rule';
    this.marks.reset();
  }

  /**
   * The rule key belongs to the tenant it came from: when the tenant changes, nothing pre-filled stays, in the form or in the address (a reload would fill the old rule again).
   * Core has no tenant-switch event of its own: `ApiService.tenant$` reads the tenant once. This reacts when a host's service emits a second one.
   */
  private watchTenant() {
    const tenant$ = (this.api as { tenant$?: unknown }).tenant$;
    if (!isObservable(tenant$)) return;
    let first: string | undefined;
    const sub = (tenant$ as Observable<{ id: string }>).subscribe({
      next: t => {
        if (first === undefined) { first = t.id; return; }
        if (t.id !== first) { first = t.id; this.clearPrefill(); }
      },
      // No tenant for this user (403): the page's own reads say so; this watcher has nothing to add.
      error: () => { /* shown by the reads */ },
    });
    this.destroyRef.onDestroy(() => sub.unsubscribe());
  }

  private clearPrefill() {
    this.prefill({});
    void this.router.navigate([], { queryParams: { rule: null, service: null, host: null, environment: null, subject: null }, queryParamsHandling: 'merge', replaceUrl: true });
  }

  /** "Only the rule" fills the rule field, "Every alert" empties it: what is posted is what the form shows. */
  protected pickScope(choice: 'rule' | 'service') { this.rules = choice === 'rule' ? this.prefillRule() : ''; }

  protected scope(s: Silence): string {
    if (s.allAlerts) return 'Everything';
    return [s.service, s.environment, s.host, s.ruleKeys.join(', '), s.maximumSeverity ? `up to ${s.maximumSeverity}` : '', ...subjectKeysOf(s)].filter(Boolean).join(' · ');
  }

  protected over(s: Silence): boolean { return !s.repeatWeekly && new Date(s.endsAt).getTime() <= Date.now(); }

  /** The fields the open form shows, in the order it shows them. */
  private order(): string[] {
    return ['kind', 'comment', ...(this.kind === 'Maintenance' ? ['starts', 'weekly'] : []), 'hours', ...(this.all ? [] : ['service', 'environment', 'host', 'rules', 'subjects', 'maximum'])];
  }

  /** Every required field at once, so the person fixes them in one go. */
  private invalid(): Record<string, string[]> {
    const out: Record<string, string[]> = {};
    if (!this.comment.trim()) out['comment'] = ['Why: say why, for whoever wonders where the alerts went.'];
    if (!(Number(this.hours) > 0)) out['hours'] = ['For (hours): enter a number above 0.'];
    return out;
  }

  protected create() {
    if (this.saving() || !this.roles.has('operator')) return;
    const local = this.invalid();
    if (Object.keys(local).length) { this.marks.mark(local, '', this.order(), this.el.nativeElement); return; }
    const start = this.kind === 'Maintenance' && this.starts ? new Date(this.starts) : new Date();
    const end = new Date(start.getTime() + (this.hours || 0) * 3_600_000);
    this.saving.set(true);
    this.marks.reset();
    this.cancelError.set('');
    this.api.createSilence({
      kind: this.kind, comment: this.comment, startsAt: this.kind === 'Maintenance' ? start.toISOString() : undefined, endsAt: end.toISOString(), repeatWeekly: this.kind === 'Maintenance' && this.weekly,
      allAlerts: this.all, service: this.all ? undefined : this.serviceField, environment: this.all ? undefined : this.environmentField, host: this.all ? undefined : this.hostField,
      ruleKeys: this.all ? [] : this.rules.split(',').map(r => r.trim()).filter(Boolean), maximumSeverity: this.all ? undefined : this.maximum || undefined,
      subjectKeys: this.all ? [] : parseSubjectKeys(this.subjects),
    }).subscribe({
      next: () => { this.saving.set(false); this.comment = ''; this.silences.reload(); },
      error: e => {
        this.saving.set(false);
        // A 403, a 412 or a failed connection says one thing about the whole form; a 400 or 422 is placed by its paths.
        const r = ruleFieldErrors(e, SILENCE_FIELDS);
        const forbidden = (e as { status?: number }).status === 403;
        this.marks.mark(r.fields, forbidden ? 'Silencing needs the operator or admin role.' : r.rest, this.order(), this.el.nativeElement);
      },
    });
  }

  /** Ends one silence. A second call for the same row while it is in flight is ignored, until the list has reloaded. A failure (another tab ended it first: 404 or 409) shows the error and reloads the list. */
  protected cancel(s: Silence) {
    if (this.ending().includes(s.id) || !this.roles.has('operator')) return;
    this.ending.update(e => [...e, s.id]);
    this.cancelError.set('');
    const done = () => this.ending.update(e => e.filter(x => x !== s.id));
    this.api.cancelSilence(s.id).subscribe({
      next: () => afterReload(this.silences, this.injector, done),
      error: e => {
        this.cancelError.set((e as { status?: number }).status === 403 ? 'Ending a silence needs the operator or admin role.' : problemText(e));
        afterReload(this.silences, this.injector, done);
      },
    });
  }
}
