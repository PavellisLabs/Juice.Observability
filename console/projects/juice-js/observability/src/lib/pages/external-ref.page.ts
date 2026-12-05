import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { JuiceCard } from '@juice-js/ui';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatProgressBarModule } from '@angular/material/progress-bar';
import { RouterLink } from '@angular/router';
import { map } from 'rxjs';
import { ApiService } from '../core/api.service';
import { DeclarableSubject, ExternalRefDto, ExternalRefMappingDto, IntegrationsApi } from '../core/integrations-api';
import { LinkPipe, OBSERVABILITY_CAN_ADMIN } from '../core/options';
import { TimeText } from '../shared/format';
import { LoadError } from '../shared/load-error';
import { apiResource } from '../shared/resource';
import { loadErrorText, problemText } from '../shared/telemetry';
import { ContextBar, KeyValueTable } from '../shared/ui';

/**
 * How a mapping's basis reads. An Inferred mapping never shows without its confidence and the plugin's evidence, so a guess never looks
 * like a fact; the other bases are the basis itself. Plugin text (the evidence) is only ever interpolated by the caller.
 */
export function mappingBasisText(m: Pick<ExternalRefMappingDto, 'basis' | 'confidence' | 'evidence'>): string {
  if (m.basis !== 'inferred') return m.basis;
  const confidence = Number.isFinite(m.confidence) ? Math.round(m.confidence * 100) : 0;
  return `inferred, confidence ${confidence} %${m.evidence ? `: ${m.evidence}` : ''}`;
}

/** The route of a mapping's subject, or null when the type isn't one the Console has a page for. */
export function subjectRoute(m: Pick<ExternalRefMappingDto, 'subjectType' | 'subjectId'>): string[] | null {
  const type = m.subjectType.toLowerCase();
  return type === 'service' ? ['services', m.subjectId] : type === 'resource' ? ['resources', m.subjectId] : null;
}

const MAX_ATTRIBUTE_VALUE = 200;

/** Attribute values cut to 200 characters, with an ellipsis. */
export function capValues(values: Record<string, string>): Record<string, string> {
  return Object.fromEntries(Object.entries(values).map(([k, v]) => [k, typeof v === 'string' && v.length > MAX_ATTRIBUTE_VALUE ? `${v.slice(0, MAX_ATTRIBUTE_VALUE)}…` : v]));
}

/**
 * A 400 from the declare call, as a line: the tenant message only for the "subject isn't there" answer (a `subjectId` error that says so), otherwise
 * the server's own field errors ("note: too long"), falling back to its title.
 */
export function badRequestText(error: unknown): string {
  const errors = (error as { error?: { errors?: Record<string, unknown> } } | undefined)?.error?.errors;
  const fields = errors && typeof errors === 'object' ? Object.entries(errors) : [];
  const lines = fields.flatMap(([field, messages]) => (Array.isArray(messages) ? messages : [messages]).filter(m => typeof m === 'string').map(m => `${field}: ${m}`));
  const notFound = fields.some(([field, messages]) => field === 'subjectId' && Array.isArray(messages) && messages.some(m => typeof m === 'string' && m.includes('of this tenant')));
  if (notFound) return 'That subject isn’t in this tenant.';
  return lines.length ? lines.join('; ') : problemText(error);
}

const sameType =(a: string, b: DeclarableSubject) => a.toLowerCase() === b;
const SUBJECT_TYPES: { type: DeclarableSubject; label: string }[] = [{ type: 'service', label: 'Service' }, { type: 'resource', label: 'Resource' }];

/**
 * The references an instance reported (integration core I2), newest first, a page at a time. Everything in a row (kind, name) is the plugin's
 * text and is interpolated only.
 */
@Component({
  selector: 'jc-instance-references',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceCard, LinkPipe, RouterLink, FormsModule, MatButtonModule, MatProgressBarModule, TimeText, LoadError],
  template: `
    <section juiceCard class="jc-card" data-testid="instance-refs">
      <h2>References</h2>
      <p class="jc-small jc-muted">What this integration reported about things outside the platform. Names come from the plugin; they are not verified.</p>
      <div class="jc-row">
        <input type="search" placeholder="Search references" aria-label="Search references" data-testid="refs-search"
          [ngModel]="q()" (ngModelChange)="search($event)" />
        <label class="jc-small"><input type="checkbox" data-testid="refs-stale" [ngModel]="staleOnly()" (ngModelChange)="staleOnly.set($event)" /> stale only</label>
      </div>
      @if (first.isLoading()) { <mat-progress-bar class="jc-loading-bar" mode="indeterminate" /> }
      @if (first.error()) { <jc-load-error what="references" [detail]="error()" (retry)="first.reload()" /> }
      @for (r of rows(); track r.id) {
        <div class="jc-list-row jc-wrap" data-testid="ref-row">
          <span class="jc-mono jc-muted" data-testid="ref-kind">{{ r.kind }}</span>
          <a data-testid="ref-link" [routerLink]="['integrations', instanceId(), 'refs', r.id] | jcLink">{{ r.displayName }}</a>
          @if (r.stale) { <span class="jc-badge jc-health-degraded" data-testid="ref-stale">stale</span> }
          <span class="jc-muted jc-small"><jc-time [at]="r.lastSeen" mode="relative" /></span>
        </div>
      } @empty {
        @if (first.hasValue()) { <p class="jc-muted" data-testid="refs-empty">No references reported yet.</p> }
      }
      @if (cursor()) { <button mat-button data-testid="refs-more" [disabled]="loadingMore()" (click)="more()">Show more</button> }
    </section>`,
})
export class InstanceReferences {
  private readonly api = inject(IntegrationsApi);
  readonly instanceId = input.required<string>();
  protected readonly q = signal('');
  protected readonly staleOnly = signal(false);
  private readonly extra = signal<ExternalRefDto[]>([]);
  private readonly next = signal<string | null | undefined>(undefined);
  protected readonly loadingMore = signal(false);

  protected readonly first = apiResource({
    params: () => ({ id: this.instanceId(), q: this.q(), stale: this.staleOnly() }),
    stream: ({ params }) => this.api.externalRefs({ instance: params.id, q: params.q, stale: params.stale || undefined, limit: 50 }),
  });
  protected readonly error = computed(() => loadErrorText(this.first.error()));
  protected readonly rows = computed(() => [...(this.first.value()?.items ?? []), ...this.extra()]);
  protected readonly cursor = computed(() => (this.next() !== undefined ? this.next() : this.first.value()?.nextCursor) ?? null);

  constructor() {
    // A new first page (another instance, search or filter) drops what "show more" appended.
    effect(() => { this.first.value(); untracked(() => { this.extra.set([]); this.next.set(undefined); }); });
  }

  protected search(value: string) { this.q.set(value.trim()); }

  protected more() {
    const cursor = this.cursor();
    if (!cursor) return;
    this.loadingMore.set(true);
    this.api.externalRefs({ instance: this.instanceId(), q: this.q(), stale: this.staleOnly() || undefined, limit: 50, cursor }).subscribe({
      next: p => { this.extra.update(x => [...x, ...p.items]); this.next.set(p.nextCursor); this.loadingMore.set(false); },
      error: () => this.loadingMore.set(false),
    });
  }
}

/**
 * One external reference: what the plugin reported (kind, name, attributes), and the mappings that link it to core entities, each with its
 * basis. An Inferred mapping always shows its confidence, a superseded one is greyed, and a stale reference says so. An admin can declare,
 * change or remove a Declared mapping (If-Match: the page says to reload when someone else changed the reference first). All plugin text is
 * interpolated, never rendered as markup.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceCard, LinkPipe, RouterLink, FormsModule, MatButtonModule, MatProgressBarModule, ContextBar, KeyValueTable, TimeText, LoadError],
  template: `
    <jc-context-bar>
      <a [routerLink]="['integrations'] | jcLink" class="jc-crumb">Integrations</a>
      <span class="jc-crumb-sep">›</span>
      <a [routerLink]="['integrations', id()] | jcLink" class="jc-crumb">{{ item()?.instanceName ?? 'Integration' }}</a>
      <span class="jc-crumb-sep">›</span>
      <h1 data-testid="ref-name">{{ item()?.displayName ?? 'Reference' }}</h1>
    </jc-context-bar>
    @if (data.isLoading()) { <mat-progress-bar class="jc-loading-bar" mode="indeterminate" /> }
    @if (data.error()) { <jc-load-error what="the reference" [detail]="error()" (retry)="data.reload()" /> }

    @if (item(); as r) {
      <section juiceCard class="jc-card jc-wrap" data-testid="ref-detail">
        <p>
          <span class="jc-mono" data-testid="ref-kind">{{ r.kind }}</span>
          <span class="jc-mono jc-muted" data-testid="ref-external-id"> {{ r.externalId }}</span>
          @if (r.stale) { <span class="jc-badge jc-health-degraded" data-testid="ref-stale"> stale since <jc-time [at]="r.staleAt" /></span> }
        </p>
        <p class="jc-small jc-muted">First seen <jc-time [at]="r.firstSeen" /> · last seen <jc-time [at]="r.lastSeen" mode="relative" />.
          Reported by the integration; external text, not verified.</p>
        <h2>Attributes</h2>
        <div data-testid="ref-attributes"><jc-kv [values]="attributes()" empty="No attributes." /></div>
      </section>

      <section juiceCard class="jc-card" data-testid="ref-mappings">
        <h2>Mappings</h2>
        @for (m of r.mappings; track m.id) {
          <div class="jc-list-row jc-wrap" data-testid="mapping-row" [class.jc-superseded]="!!m.supersededAt" [attr.data-superseded]="m.supersededAt ? 'true' : null">
            <span class="jc-mono">{{ m.subjectType }}</span>
            @if (route(m); as to) { <a data-testid="mapping-subject" [routerLink]="to | jcLink">{{ m.subjectName ?? m.subjectId }}</a> }
            @else { <span data-testid="mapping-subject">{{ m.subjectName ?? m.subjectId }}</span> }
            <span data-testid="mapping-basis">{{ basis(m) }}</span>
            @if (m.basis !== 'inferred' && m.evidence) { <span class="jc-small jc-muted" data-testid="mapping-evidence">{{ m.evidence }}</span> }
            @if (r.stale) { <span class="jc-badge jc-health-degraded">stale</span> }
            @if (m.supersededAt) { <span class="jc-small" data-testid="mapping-superseded">superseded <jc-time [at]="m.supersededAt" /></span> }
            <span class="jc-small jc-muted">by {{ m.createdBy }} · <jc-time [at]="m.lastSeen" mode="relative" /></span>
          </div>
        } @empty { <p class="jc-muted" data-testid="mappings-empty">Not mapped to anything yet.</p> }
      </section>

      @if (stale()) {
        <div class="jc-notice" role="alert" data-testid="stale-reload">
          <p>This reference was changed by someone else since you opened it. Reload to see the current version.</p>
          <button mat-flat-button data-testid="stale-reload-button" (click)="reload()">Reload</button>
        </div>
      }
      @if (actionError()) { <p class="jc-error" role="alert" data-testid="mapping-action-error">{{ actionError() }}</p> }

      @if (admin()) {
        <section juiceCard class="jc-card" data-testid="mapping-admin">
          <h2>Declared mapping</h2>
          @for (t of types; track t.type) {
            <div class="jc-list-row" [attr.data-testid]="'declared-' + t.type">
              <strong>{{ t.label }}</strong>
              @if (declared(r, t.type); as d) {
                <span data-testid="declared-subject">{{ d.subjectName ?? d.subjectId }}</span>
                <button mat-button data-testid="declared-change" [disabled]="busy()" (click)="pick(t.type)">Change</button>
                <button mat-button data-testid="declared-remove" [disabled]="busy()" (click)="remove(r, t.type)">Remove</button>
              } @else {
                <span class="jc-muted">none</span>
                <button mat-button data-testid="declared-add" [disabled]="busy()" (click)="pick(t.type)">Declare</button>
              }
            </div>
          }
          @if (picking(); as type) {
            <div data-testid="subject-picker">
              <h3>Map to a {{ type }}</h3>
              <input type="search" aria-label="Find a subject" placeholder="Find by name or key" data-testid="subject-search"
                [ngModel]="filter()" (ngModelChange)="filter.set($event)" />
              @if (subjects.isLoading()) { <mat-progress-bar class="jc-loading-bar" mode="indeterminate" /> }
              @if (subjects.error()) { <jc-load-error what="subjects" [detail]="subjectsError()" (retry)="subjects.reload()" /> }
              @for (s of candidates(); track s.id) {
                <div class="jc-list-row" data-testid="subject-option">
                  <span>{{ s.displayName }}</span><span class="jc-mono jc-muted jc-small">{{ s.key }}</span>
                  <button mat-button data-testid="subject-choose" [disabled]="busy()" (click)="chosen.set(s)">{{ chosen()?.id === s.id ? 'Chosen' : 'Choose' }}</button>
                </div>
              } @empty { @if (subjects.hasValue()) { <p class="jc-muted" data-testid="subject-none">Nothing matches.</p> } }
              <label class="jc-small">Note (optional) <input type="text" maxlength="256" data-testid="declare-note" [ngModel]="note()" (ngModelChange)="note.set($event)" /></label>
              <div class="jc-row">
                <button mat-flat-button data-testid="declare-save" [disabled]="busy() || !chosen()" (click)="declare(r, type)">Save</button>
                <button mat-button (click)="picking.set(null)">Cancel</button>
              </div>
            </div>
          }
        </section>
      } @else {
        <p class="jc-muted jc-small" data-testid="mapping-readonly">Read-only: declaring a mapping needs the admin role in this deployment’s tenant.</p>
      }
    }`,
})
export class ExternalRefPage {
  private readonly api = inject(IntegrationsApi);
  private readonly core = inject(ApiService);
  private readonly canAdmin = inject(OBSERVABILITY_CAN_ADMIN);
  /** The instance in the route; the reference's own `instanceId` is what the data says. */
  readonly id = input.required<string>();
  readonly ref = input.required<string>();
  protected readonly admin = () => this.canAdmin();
  protected readonly types = SUBJECT_TYPES;
  protected readonly busy = signal(false);
  protected readonly stale = signal(false);
  protected readonly actionError = signal('');
  protected readonly picking = signal<DeclarableSubject | null>(null);
  protected readonly filter = signal('');
  protected readonly note = signal('');
  protected readonly chosen = signal<{ id: string; displayName: string; key: string } | null>(null);

  protected readonly data = apiResource({ params: () => this.ref(), stream: ({ params }) => this.api.externalRef(params) });
  protected readonly error = computed(() => loadErrorText(this.data.error()));
  protected readonly item = computed(() => this.data.value() ?? null);
  /** The plugin's attributes with long values cut, so one can't take over the page. */
  protected readonly attributes = computed(() => capValues(this.item()?.attributes ?? {}));

  constructor() {
    // The role went (the session changed): close the picker, so nothing of an admin's half-made change stays on screen.
    effect(() => { if (!this.canAdmin()) { this.picking.set(null); this.chosen.set(null); } });
  }

  /** Services and resources to pick from, read only once an admin opens the picker. */
  protected readonly subjects = apiResource({
    params: () => this.picking() ?? undefined,
    stream: ({ params }) => this.core.resources(params === 'service' ? 'service' : undefined)
      .pipe(map(p => p.items.filter(i => !i.retiredAt && (params === 'service' ? i.type === 'service' : i.type !== 'service')))),
  });
  protected readonly subjectsError = computed(() => loadErrorText(this.subjects.error()));
  protected readonly candidates = computed(() => {
    const needle = this.filter().trim().toLowerCase();
    return (this.subjects.value() ?? []).filter(s => !needle || s.displayName.toLowerCase().includes(needle) || s.key.toLowerCase().includes(needle)).slice(0, 20);
  });

  protected basis(m: ExternalRefMappingDto) { return mappingBasisText(m); }
  protected route(m: ExternalRefMappingDto) { return subjectRoute(m); }
  protected declared(r: ExternalRefDto, type: DeclarableSubject) {
    return r.mappings.find(m => m.basis === 'declared' && !m.supersededAt && sameType(m.subjectType, type)) ?? null;
  }

  protected pick(type: DeclarableSubject) {
    this.picking.set(type);
    this.chosen.set(null);
    this.filter.set('');
    this.note.set('');
    this.actionError.set('');
  }

  protected reload() {
    this.stale.set(false);
    this.actionError.set('');
    this.picking.set(null);
    this.data.reload();
  }

  private fail(e: unknown) {
    this.busy.set(false);
    const status = (e as { status?: number }).status;
    if (status === 412) { this.stale.set(true); return; }
    this.actionError.set(status === 403 ? 'Declaring a mapping needs the admin role in this deployment’s tenant.'
      : status === 428 ? 'Reload the reference before changing it.'
      : status === 400 ? badRequestText(e) : problemText(e));
  }

  private done() {
    this.busy.set(false);
    this.picking.set(null);
    this.data.reload();
  }

  protected declare(r: ExternalRefDto, type: DeclarableSubject) {
    const subject = this.chosen();
    if (!subject || !this.canAdmin()) return;
    this.busy.set(true);
    this.actionError.set('');
    this.stale.set(false);
    this.api.declareMapping(r.id, type, subject.id, this.note().trim() || null, r.etag).subscribe({ next: () => this.done(), error: e => this.fail(e) });
  }

  protected remove(r: ExternalRefDto, type: DeclarableSubject) {
    if (!this.canAdmin()) return;
    this.busy.set(true);
    this.actionError.set('');
    this.stale.set(false);
    this.api.removeMapping(r.id, type).subscribe({ next: () => this.done(), error: e => this.fail(e) });
  }
}
