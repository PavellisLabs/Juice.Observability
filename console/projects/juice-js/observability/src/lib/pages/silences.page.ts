import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, computed, effect, inject, input, linkedSignal, signal, untracked } from '@angular/core';
import { JuiceRadio, JuiceRadioGroup, JuiceCheckbox, JuiceOption, JuiceSelect, JuiceInput, JuiceField, JuiceFieldError, JuiceButton, JuiceTable, JuiceCard } from '@juice-js/ui';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { Observable, isObservable } from 'rxjs';
import { InlineConfirm, afterReload } from '../shared/confirm';
import { TimePipe } from '../shared/format';
import { LoadError } from '../shared/load-error';
import { ConsoleRoles, NeedsRole } from '../shared/roles';
import { ApiService } from '../core/api.service';
import { ObservabilityLinks } from '../core/options';
import { Silence } from '../core/models';
import { parseSubjectKeys, subjectKeysOf } from '../core/silence-subjects';
import { FieldError, FormMarks, SILENCE_FIELDS, ruleFieldErrors } from '../shared/form-errors';
import { apiResource } from '../shared/resource';
import { loadErrorText, problemText, Loading } from '../shared/telemetry';
import { ContextBar } from '../shared/ui';
import { FilterToolbar } from '../shared/filter-toolbar';

/**
 * Silences and maintenance windows. Alerts go on firing and resolving under one: only what is sent changes, and what was held is sent when it ends if it still matters. Every
 * silence has an end and a reason, and shows how much it's holding, so a forgotten one can't quietly hide an outage.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterLink, FilterToolbar, JuiceCheckbox, JuiceOption, JuiceSelect, JuiceInput, JuiceField, JuiceFieldError, JuiceButton, JuiceTable, JuiceCard, TimePipe, FormsModule, JuiceRadio, JuiceRadioGroup, ContextBar, FieldError, LoadError, InlineConfirm, NeedsRole, Loading],
  template: `
    <jc-context-bar><h1>Silences</h1><span class="jc-spacer"></span>
      @if (roles.has('operator')) {
        <button juiceButton variant="primary" type="button" data-testid="silence-new" aria-controls="silence-new-form" [attr.aria-expanded]="creating()"
          (click)="creating.set(!creating())">New silence</button>
      }
    </jc-context-bar>
    <jc-filter-toolbar label="Filter silences">
      <label class="jc-check" data-testid="silences-all"><input type="checkbox" juiceCheckbox [ngModel]="showAll()" (ngModelChange)="showAll.set($event)"> Include ended</label>
    </jc-filter-toolbar>
    <p class="jc-muted" data-testid="silences-scope">Stops an alert’s notifications for a time window. To stop one person or route from receiving, use
      @if (mutes?.href) { <a class="jc-text-link" [href]="mutes!.href">Mutes</a> } @else if (mutes) { <a class="jc-text-link" [routerLink]="mutes.route">Mutes</a> } @else { Mutes }
      under Alert notifications.</p>
    @if (silences.isLoading()) { <jc-loading [refresh]="silences.hasValue()" /> }
    @if (silences.error()) { <jc-load-error what="silences" [detail]="error()" (retry)="silences.reload()" /> }

    @if (!roles.has('operator')) {
      <p class="jc-muted" data-testid="silence-viewer-note">Creating a silence needs the operator or admin role. Existing silences are listed below.</p>
    } @else if (creating()) {
    <section juiceCard class="jc-card" id="silence-new-form">
      <h2>New silence</h2>
      <form class="jc-form jc-form-grid" data-testid="silence-form" (ngSubmit)="create()" novalidate>
        <div class="jc-field"><juice-field label="Kind">
          <juice-select name="kind" data-testid="silence-kind" data-field="kind" [(ngModel)]="kind"><juice-option value="Silence">Silence, from now</juice-option><juice-option value="Maintenance">Maintenance window</juice-option></juice-select>
        @if (marks.msgs('kind').length) { <juice-field-error><jc-field-error field="kind" [messages]="marks.msgs('kind')" /></juice-field-error> }</juice-field></div>
        <div class="jc-field jc-field-wide"><juice-field class="jc-field-wide" label="Why"><input juiceInput name="comment" data-field="comment" data-testid="silence-comment" [(ngModel)]="comment" (ngModelChange)="marks.clear('comment')" maxlength="500" required [attr.aria-invalid]="marks.bad('comment')" [attr.aria-describedby]="marks.describedBy('comment')"></juice-field><jc-field-error field="comment" [messages]="marks.msgs('comment')" /></div>
        @if (kind === 'Maintenance') {
          <div class="jc-field"><juice-field label="Starts"><input juiceInput type="datetime-local" name="starts" data-field="starts" [(ngModel)]="starts" (ngModelChange)="marks.clear('starts')" [attr.aria-invalid]="marks.bad('starts')" [attr.aria-describedby]="marks.describedBy('starts')"></juice-field><jc-field-error field="starts" [messages]="marks.msgs('starts')" /></div>
          <div class="jc-field"><label class="jc-check"><input type="checkbox" juiceCheckbox name="weekly" data-field="weekly" [(ngModel)]="weekly" (ngModelChange)="marks.clear('weekly')" [attr.aria-describedby]="marks.describedBy('weekly')"> Every week</label><jc-field-error field="weekly" [messages]="marks.msgs('weekly')" /></div>
        }
        <div class="jc-field"><juice-field label="For (hours)"><input juiceInput type="number" min="0.1" step="0.5" name="hours" data-field="hours" data-testid="silence-hours" [(ngModel)]="hours" (ngModelChange)="marks.clear('hours')" required [attr.aria-invalid]="marks.bad('hours')" [attr.aria-describedby]="marks.describedBy('hours')"></juice-field><jc-field-error field="hours" [messages]="marks.msgs('hours')" /></div>
        <p class="jc-muted jc-small jc-form-actions">What to hold. Everything filled in must match.</p>
        @if (scoped()) {
          <fieldset class="jc-field jc-field-wide jc-form-actions" data-testid="silence-scope">
            <legend class="jc-small">What to hold</legend>
            <juice-radio-group name="scope" aria-label="What to hold" [(ngModel)]="scopeChoice" (ngModelChange)="pickScope($event)">
              <label data-testid="silence-scope-rule"><input type="radio" juiceRadio value="rule"> Only {{ prefillRule() }} on {{ scopeSubject() }}</label>
              <label data-testid="silence-scope-service"><input type="radio" juiceRadio value="service"> Every alert on {{ scopeSubject() }}</label>
            </juice-radio-group>
          </fieldset>
        }
        <div class="jc-field"><juice-field label="Service"><input juiceInput name="service" data-field="service" data-testid="silence-service" [(ngModel)]="serviceField" (ngModelChange)="marks.clear('service')" [disabled]="all" [attr.aria-invalid]="marks.bad('service')" [attr.aria-describedby]="marks.describedBy('service')"></juice-field><jc-field-error field="service" [messages]="marks.msgs('service')" /></div>
        <div class="jc-field"><juice-field label="Environment"><input juiceInput name="environment" data-field="environment" [(ngModel)]="environmentField" (ngModelChange)="marks.clear('environment')" [disabled]="all" [attr.aria-invalid]="marks.bad('environment')" [attr.aria-describedby]="marks.describedBy('environment')"></juice-field><jc-field-error field="environment" [messages]="marks.msgs('environment')" /></div>
        <div class="jc-field"><juice-field label="Host"><input juiceInput name="host" data-field="host" [(ngModel)]="hostField" (ngModelChange)="marks.clear('host')" [disabled]="all" [attr.aria-invalid]="marks.bad('host')" [attr.aria-describedby]="marks.describedBy('host')"></juice-field><jc-field-error field="host" [messages]="marks.msgs('host')" /></div>
        <div class="jc-field"><juice-field label="Rules, comma separated"><input juiceInput name="rules" data-field="rules" [(ngModel)]="rules" (ngModelChange)="marks.clear('rules')" [disabled]="all" [attr.aria-invalid]="marks.bad('rules')" [attr.aria-describedby]="marks.describedBy('rules')"></juice-field><jc-field-error field="rules" [messages]="marks.msgs('rules')" /></div>
        <div class="jc-field jc-field-wide"><juice-field class="jc-field-wide" label="Subjects (service:…, host:…, integration:…)"><input juiceInput name="subjects" data-field="subjects" data-testid="silence-subjects" [(ngModel)]="subjects" (ngModelChange)="marks.clear('subjects')" [disabled]="all" [attr.aria-invalid]="marks.bad('subjects')" [attr.aria-describedby]="marks.describedBy('subjects')"></juice-field><jc-field-error field="subjects" [messages]="marks.msgs('subjects')" /></div>
        <div class="jc-field"><juice-field label="Severity up to">
          <juice-select name="maximum" data-field="maximum" [(ngModel)]="maximum" (ngModelChange)="marks.clear('maximum')" [disabled]="all"><juice-option value="">Any</juice-option><juice-option value="Info">Info</juice-option><juice-option value="Warning">Warning</juice-option></juice-select>
        @if (marks.msgs('maximum').length) { <juice-field-error><jc-field-error field="maximum" [messages]="marks.msgs('maximum')" /></juice-field-error> }</juice-field></div>
        <div class="jc-field"><label class="jc-check"><input type="checkbox" juiceCheckbox name="all" [(ngModel)]="all"> Everything</label></div>
        @if (marks.summary()) { <p class="jc-error jc-small jc-form-actions" role="alert" data-testid="silence-error">{{ marks.summary() }}</p> }
        <div class="jc-form-actions">
          <button juiceButton variant="primary" type="submit" data-testid="silence-save" [disabled]="saving() || !roles.has('operator')" [attr.aria-describedby]="roles.has('operator') ? null : 'silence-save-needs-role'">{{ kind === 'Silence' ? 'Silence' : 'Schedule' }}</button>
          <jc-needs-role role="operator" [id]="'silence-save-needs-role'" />
          <button juiceButton variant="ghost" type="button" data-testid="silence-cancel" (click)="creating.set(false)">Cancel</button>
        </div>
      </form>
    </section>
    }
    <!-- Ending a silence happens in the list, so its error shows above the list whether or not the New silence form is open. -->
    @if (cancelError()) { <p class="jc-error" role="alert" data-testid="silence-cancel-error">{{ cancelError() }}</p> }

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
  /** The Mutes page, when the host mounted the notification pages. */
  protected readonly mutes = (l => l && { href: 'href' in l ? l.href : null, route: 'route' in l ? l.route : [] })(inject(ObservabilityLinks).admin('mutes'));
  /** Filled in from an alert's "Silence this". */
  readonly service = input<string>();
  readonly environment = input<string>();
  readonly host = input<string>();
  /** From an integration instance's "Silence this instance": the rule key and the one subject key. */
  readonly rule = input<string>();
  readonly subject = input<string>();

  /** The New silence form: open when the page is reached with a scope to silence ("Silence this"), otherwise behind its button. */
  protected readonly creating = linkedSignal(() => !!(this.service() || this.environment() || this.host() || this.rule() || this.subject()));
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
      next: () => { this.saving.set(false); this.comment = ''; this.creating.set(false); this.silences.reload(); },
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
