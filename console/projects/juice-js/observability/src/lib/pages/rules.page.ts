import { LinkPipe } from '../core/options';
import { JuiceBadge, JuiceButton, JuiceTable, JuiceTableScroll } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { apiResource } from '../shared/resource';
import { RouterLink } from '@angular/router';
import { Subscription, distinctUntilChanged, forkJoin, map, skip } from 'rxjs';
import { InlineConfirm, afterReload } from '../shared/confirm';
import { LoadError } from '../shared/load-error';
import { SeverityBadge } from '../shared/severity';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { MetricInfo, Rule } from '../core/models';
import { SubjectPipe, TimeText, formatSpan, formatValue, templateLabel, templateUnit } from '../shared/format';
import { ConsoleRoles, NeedsRole } from '../shared/roles';
import { ContextBar } from '../shared/ui';
import { loadErrorText, problemText, Loading } from '../shared/telemetry';
import { RuleEditor, TEMPLATES } from './rule-editor';

/** Templates no one makes in the editor: the rules file's, and the platform's own. */
const NOT_MADE_HERE = ['SloBurn', 'IntegrationHealth', 'ServiceDown', 'ScrapeTargetDown', 'HealthStalled'];
/** What the threshold and the recovery threshold of these templates mean (their numbers are always 0, so showing them says nothing; a threshold other than the shipped one would not be reflected). */
const CONDITION_WORDS: Record<string, { threshold: string; recoveryThreshold: string }> = {
  ServiceDown: { threshold: 'Offline', recoveryThreshold: 'Telemetry returns' },
  ScrapeTargetDown: { threshold: 'up = 0', recoveryThreshold: 'A scrape succeeds' },
};

/**
 * Rules and their current state (Console requirements §14); admins change them, everyone else views. They stay typed templates (D5): this page never
 * takes a query. A rule in the deployment's file, or the platform's own for an SLO, is shown but changed elsewhere. The form is {@link RuleEditor}.
 * An admin can also stop evaluating a rule (Disable, after a question: its open alerts close) and resume it (Enable) from its row.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceBadge, JuiceButton, JuiceTable, JuiceTableScroll, LinkPipe, RouterLink, ContextBar, TimeText, NeedsRole, RuleEditor, LoadError, SeverityBadge, InlineConfirm, SubjectPipe, Loading],
  template: `
    <jc-context-bar>
      <h1 tabindex="-1">Rules</h1>
      <span class="jc-spacer"></span>
      <button juiceButton variant="primary" type="button" data-testid="rule-new" [disabled]="!admin()" [attr.aria-describedby]="admin() ? null : 'rule-new-needs'" (click)="startNew()">New rule</button>
      <jc-needs-role role="admin" id="rule-new-needs" />
      <jc-needs-role role="operator" id="rule-silence-needs" />
    </jc-context-bar>
    @if (data.isLoading()) { <jc-loading [refresh]="data.hasValue()" /> }
    @if (data.error()) { <jc-load-error what="rules" [detail]="error()" (retry)="data.reload()" /> }
    @if (actionError()) { <p class="jc-error" role="alert" data-testid="rule-action-error">{{ actionError() }}</p> }
    @if (service(); as s) {
      <p class="jc-small" data-testid="rules-service">Rules scoped only to {{ s }}. <a class="jc-text-link jc-target" [routerLink]="[]" [queryParams]="{ service: null }" queryParamsHandling="merge">Show all rules</a></p>
    }
    @if (open(); as o) {
      @for (e of [o]; track e.id) {
        <jc-rule-editor [rule]="o.rule" [templates]="templates()" [packs]="data.value()?.packs ?? []" (saved)="saved()" (closed)="close()" />
      }
    }
    <juice-table-scroll label="Rules"><table juiceTable class="jc-table" data-testid="rules">
      <thead><tr><th>Rule</th><th>Template</th><th>Severity</th><th>Threshold</th><th>Recovery</th><th>Wait</th><th>Open alerts</th><th>Last evaluation</th><th><span class="jc-sr-only">Actions</span></th></tr></thead>
      <tbody>
        @for (r of rows(); track r.key) {
          <tr [class.jc-muted]="!r.enabled">
            <td><strong>{{ r.name }}</strong><div class="jc-muted jc-small">{{ r.key }}@if (!r.enabled) { · disabled }@if (r.managedBy === 'config') { · from the rules file }@if (r.managedBy === 'platform') { · the platform's, for SLOs }</div>
              @if (r.condition) { <div class="jc-muted jc-small" [attr.data-testid]="'rule-condition-' + r.key">{{ r.condition.why }}</div> }
              @if (r.quiet) { <div class="jc-error jc-small" [attr.data-testid]="'rule-quiet-' + r.key">Never observes: {{ r.quiet }}.</div> }
              @if (r.baseline; as b) {
                <div class="jc-muted jc-small" [attr.data-testid]="'rule-baseline-' + r.key">
                  @if (!b.computedAt) { Not computed yet }
                  @else if (b.stale) { <juice-badge tone="warn">Stale</juice-badge> Normal last computed <jc-time [at]="b.computedAt" mode="relative" /> }
                  @else if (b.ready === 0) { Learning · {{ b.learnedDays }} of {{ b.minimumDays }} days }
                  @else { Ready on {{ b.ready }} of {{ b.subjects }} {{ b.subjects === 1 ? 'subject' : 'subjects' }} }
                  · fired {{ b.firedLast7Days }} {{ b.firedLast7Days === 1 ? 'time' : 'times' }} in 7 days
                  @if (b.falsePositiveShare !== null) { · {{ percent(b.falsePositiveShare) }} resolved within 15 min unacknowledged }
                </div>
              }</td>
            <td [attr.title]="r.template">{{ label(r.template) }}</td>
            <td><jc-severity [severity]="r.severity" /></td>
            @if (r.baseline) { <td [attr.data-testid]="'rule-threshold-' + r.key">Baseline · k {{ deviations(r) }}</td><td>—</td> }
            @else { <td>{{ number(r, 'threshold') }}</td><td>{{ number(r, 'recoveryThreshold') }}</td> }
            <td>{{ span(r.definition['forDuration']) }}</td>
            <td>
              @for (a of r.open; track a.id) {
                <div><a class="jc-text-link jc-target" [routerLink]="['alerts', a.id] | jcLink" [queryParams]="ctx.keep()" [attr.data-testid]="'rule-alert-' + a.id">{{ a.state }}</a>&ngsp;<span [attr.title]="a.subjectKey">{{ a.subjectKey | jcSubject }}</span> = {{ a.lastValue === null || a.lastValue === undefined ? 'no data' : number(r, null, a.lastValue) }}</div>
              } @empty { <span class="jc-muted">none</span> }
            </td>
            <td><jc-time [at]="r.lastEvaluatedAt" mode="relative" /></td>
            <td class="jc-row-actions">
              @if (r.managedBy === 'api' && admin()) { <button juiceButton variant="ghost" type="button" [attr.data-testid]="'rule-edit-' + r.key" [disabled]="data.isLoading()" (click)="edit(r)">Change</button> }
              @else { <button juiceButton variant="ghost" type="button" [attr.data-testid]="'rule-view-' + r.key" [disabled]="data.isLoading()" (click)="edit(r)">View</button> }
              <!-- The silence form, filled in with this rule (#163): no key to remember. -->
              @if (operate()) { <a juiceButton variant="ghost" [routerLink]="['silences'] | jcLink" [queryParams]="ctx.keep({ rule: r.key })" [attr.data-testid]="'rule-silence-' + r.key">Silence…</a> }
              @else { <button juiceButton variant="ghost" type="button" disabled [attr.data-testid]="'rule-silence-' + r.key" aria-describedby="rule-silence-needs">Silence…</button> }
              @if (r.managedBy === 'api') {
                @if (r.enabled) {
                  <jc-confirm label="Disable" [question]="'Stop evaluating ' + r.name + '?'" [testid]="'rule-disable-' + r.key" [busy]="toggling().includes(r.key)"
                    [disabled]="!admin() || data.isLoading()" [describedBy]="admin() ? null : 'rule-new-needs'" (confirmed)="setEnabled(r, false)" />
                } @else {
                  <button juiceButton type="button" [attr.data-testid]="'rule-enable-' + r.key" [disabled]="!admin() || data.isLoading() || toggling().includes(r.key) || !!packOff(r)"
                    [attr.aria-describedby]="!admin() ? 'rule-new-needs' : packOff(r) ? 'rule-pack-off-' + r.key : null" (click)="setEnabled(r, true)">Enable</button>
                  @if (packOff(r); as pack) { <div class="jc-muted jc-small" [id]="'rule-pack-off-' + r.key" [attr.data-testid]="'rule-pack-off-' + r.key">The {{ pack }} signal pack is off.</div> }
                }
              }
            </td>
          </tr>
        } @empty {
          @if (data.hasValue()) {
            @if (service(); as s) {
              <tr><td colspan="9" class="jc-muted" data-testid="rules-empty">No rules are scoped only to {{ s }}.</td></tr>
            } @else {
              <tr><td colspan="9" class="jc-muted" data-testid="rules-empty">No rules yet. {{ admin() ? 'New rule starts from a template.' : 'An admin creates rules.' }}</td></tr>
            }
          }
        }
      </tbody>
    </table></juice-table-scroll>`,
})
export class RulesPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly roles = inject(ConsoleRoles);
  private readonly injector = inject(Injector);
  private readonly destroyRef = inject(DestroyRef);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  protected readonly admin = () => this.roles.has('admin');
  protected readonly operate = () => this.roles.has('operator');
  /** The rules whose enable or disable is in flight: one row's doesn't block another's. */
  protected readonly toggling = signal<readonly string[]>([]);
  protected readonly actionError = signal('');
  /**
   * Counts tenant switches. It is the list's parameter, so a switch cancels the read in flight (even the first one, which `reload()` would not) and starts
   * a new one with no rows; an answer to a request made under an earlier tenant is not applied to this one.
   */
  private readonly epoch = signal(0);
  private get generation() { return this.epoch(); }
  /** The control the form was opened from, so closing it puts focus back there. */
  private openedFrom = 'rule-new';
  /** A rule key in the address (an alert's link): that rule opens once its list is in. */
  readonly rule = input<string>();
  /** A service key in the address (from its page): only the rules scoped to it. */
  readonly service = input<string>();
  private linked = '';
  /** The form that is open, if any: a new rule or one of the list's. `id` is new for each opening, so the form starts from scratch every time. */
  protected readonly open = signal<{ id: number; rule: Rule | null } | null>(null);
  private opened = 0;
  protected readonly data = apiResource({
    params: () => this.epoch(),
    stream: () => forkJoin({
      rules: this.api.rules().pipe(map(p => p.items)),
      firing: this.api.allAlerts({ state: 'firing' }).pipe(map(p => p.items)),
      pending: this.api.allAlerts({ state: 'pending' }).pipe(map(p => p.items)),
      packs: this.api.signalPacks(),
    }),
  });
  /** The metric catalog, only for the unit of a MetricThreshold rule. It doesn't hold the table back, and one that can't be read leaves those numbers without a unit. */
  private readonly catalog = signal<MetricInfo[]>([]);
  private catalogRead?: Subscription;
  protected readonly error = computed(() => loadErrorText(this.data.error()));
  /**
   * What a rule can be made from: SloBurn is described, but its rules are the platform's own, made for SLOs. A template of a signal pack that is
   * off is left out, except the one the rule being changed has, which it can still be saved with while disabled.
   */
  protected readonly templates = computed(() => {
    const off = new Set((this.data.value()?.packs ?? []).filter(p => !p.enabled).flatMap(p => p.ruleTemplates));
    const current = this.open()?.rule?.template;
    // The rules file's and the platform's templates are listed only for the rule being viewed.
    return Object.keys(TEMPLATES).filter(t => (t === current || !NOT_MADE_HERE.includes(t)) && (!off.has(t) || t === current));
  });
  protected readonly rows = computed(() => {
    const d = this.data.value();
    if (!d) return [];
    const open = [...d.firing, ...d.pending];
    const service = this.service();
    return d.rules.filter(r => !service || r.definition['service'] === service).map(r => {
      const mine = open.filter(a => a.rule === r.key);
      const last = mine.map(a => a.lastEvaluatedAt).sort().at(-1) ?? null;
      return { ...r, open: mine, lastEvaluatedAt: last };
    });
  });

  constructor() {
    // Scoped to a service on arrival (the service page's Forget link), or back to all rules (the link that goes with the filter): focus goes to the heading.
    let scope: string | undefined;
    effect(() => {
      const now = this.service();
      if (now !== scope && (now || scope) && !untracked(this.rule))
        afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>('h1')?.focus(), { injector: this.injector });
      scope = now;
    });
    effect(() => {
      const key = this.rule();
      const rule = this.data.value()?.rules.find(r => r.key === key);
      if (rule && key !== this.linked) untracked(() => { this.linked = key!; this.edit(rule); });
    });
    this.readCatalog();
    this.destroyRef.onDestroy(() => this.catalogRead?.unsubscribe());
    // A different tenant starts afresh: nothing drafted, previewed or refused for the last one stays on screen, and none of its rows until the new list is in.
    this.api.tenant$.pipe(map(t => t.id), distinctUntilChanged(), skip(1), takeUntilDestroyed()).subscribe({
      next: () => {
        this.epoch.update(n => n + 1);
        this.toggling.set([]);
        this.actionError.set('');
        this.close(false);
        this.catalog.set([]);
        this.readCatalog();
      },
      error: e => { if ((e as { status?: number })?.status !== 403) throw e; /* no role (403): the page's own read shows the refusal */ },
    });
  }

  /** A threshold (or, given `value`, a value of the rule) in its template's unit: 0.05 of an ErrorRate is "5 %", not "0.05". */
  protected number(r: Rule, field: string | null, value?: number | null): string {
    const words = CONDITION_WORDS[r.template]?.[field as 'threshold' | 'recoveryThreshold'];
    if (words) return words;
    const metric = (r.definition['metric'] ?? {}) as { name?: unknown };
    const unit = r.template === 'MetricThreshold' ? this.catalog().find(m => m.name === metric.name)?.unit : null;
    const v = field === null ? value : r.definition[field];
    return formatValue(typeof v === 'number' ? v : null, templateUnit(r.template, unit));
  }
  protected span(value: unknown): string { return formatSpan(value); }
  /** A baseline rule's k (its settings), 3 when not given. */
  protected deviations(r: Rule): number {
    return Number((r.definition['thresholdSource'] as { settings?: { deviations?: number } } | undefined)?.settings?.deviations ?? 3);
  }
  protected percent(share: number): string { return `${Math.round(share * 100)} %`; }
  protected label(template: string): string { return templateLabel(template); }
  /** The signal pack a rule's template reads that this deployment has switched off, if any: such a rule can only be disabled, so Enable is not offered. */
  protected packOff(r: Rule): string | null { return this.data.value()?.packs.find(p => !p.enabled && p.ruleTemplates.includes(r.template))?.name ?? null; }

  private readCatalog() {
    this.catalogRead?.unsubscribe();
    this.catalogRead = this.api.metrics({ from: new Date(Date.now() - 86_400_000).toISOString(), to: new Date().toISOString() })
      .subscribe({ next: page => this.catalog.set(page.items ?? []), error: () => this.catalog.set([]) });
  }

  /**
   * Stops or resumes evaluating an API-managed rule: the rule's own definition with only `enabled` changed, sent with the etag it was read with (the API answers
   * 412 if the rule changed since). Only an admin (the API decides too). A second call for the same row is ignored until the list has reloaded, and an answer
   * to a request made before a tenant switch is dropped.
   */
  protected setEnabled(r: Rule, enabled: boolean) {
    // A list still being read has no current etag to send: Disable and Enable wait for it, as Change does.
    if (!this.admin() || this.data.isLoading() || r.managedBy !== 'api' || this.toggling().includes(r.key)) return;
    const generation = this.generation;
    this.toggling.update(t => [...t, r.key]);
    this.actionError.set('');
    const done = () => this.toggling.update(t => t.filter(k => k !== r.key));
    const settled = () => { if (generation === this.generation) afterReload(this.data, this.injector, done); };
    this.api.updateRule(r.key, { ...r.definition, enabled }, r.etag).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: settled,
      error: e => {
        if (generation !== this.generation) return;
        const status = (e as { status?: number }).status;
        this.actionError.set(status === 412 ? `${r.name}: changed since you loaded it. The list is reloaded; check it and try again.`
          : status === 403 ? 'Changing a rule needs the admin role.' : problemText(e));
        settled();
      },
    });
  }

  protected startNew() { if (this.admin()) this.show(null, 'rule-new'); }
  protected edit(rule: Rule) { this.show(rule, rule.managedBy === 'api' && this.admin() ? `rule-edit-${rule.key}` : `rule-view-${rule.key}`); }
  private show(rule: Rule | null, from: string) { this.openedFrom = from; this.open.set({ id: ++this.opened, rule }); }
  /** Closes the form and puts focus back on the control that opened it (not after a tenant switch: that control may not be there). */
  protected close(refocus = true) {
    const wasOpen = this.open() !== null;
    this.open.set(null);
    if (refocus && wasOpen) this.focusOpener();
  }
  private focusOpener() {
    afterNextRender(() => {
      const root = this.host.nativeElement;
      (root.querySelector<HTMLElement>(`[data-testid="${this.openedFrom}"]`) ?? root.querySelector<HTMLElement>('[data-testid="rule-new"]'))?.focus();
    }, { injector: this.injector });
  }
  /** Saved: the form closes, the list reloads (its buttons are disabled meanwhile, so focus returns when it is in). */
  protected saved() { this.open.set(null); afterReload(this.data, this.injector, () => this.focusOpener()); }
}
