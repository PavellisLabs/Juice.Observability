import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { JuiceButton, JuiceProgress, JuiceTable, JuiceCard } from '@juice-js/ui';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { Observable, distinctUntilChanged, forkJoin, map, skip } from 'rxjs';
import { Router, RouterLink } from '@angular/router';
import { ApiService } from '../core/api.service';
import { DestinationDto, IntegrationInstanceDto, IntegrationsApi, ValidationCheckDto } from '../core/integrations-api';
import { silenceInstanceQuery } from '../core/silence-subjects';
import { LinkPipe, OBSERVABILITY_CAN_ADMIN, ObservabilityLinks } from '../core/options';
import { InlineConfirm } from '../shared/confirm';
import { TimeText } from '../shared/format';
import { IntegrationForm } from '../shared/integration-form';
import { LoadError } from '../shared/load-error';
import { apiResource } from '../shared/resource';
import { loadErrorText, problemText } from '../shared/telemetry';
import { ContextBar } from '../shared/ui';
import { InstanceReferences } from './external-ref.page';
import { integrationHealthText, integrationStateClass } from './integrations.page';

const VALIDATABLE = ['Configured', 'Validated', 'Disabled', 'Failed'];
const DELETABLE = ['Configured', 'Validated', 'Disabled'];

/** A row of the destinations editor: the text as typed. */
export interface DestinationDraft { host: string; port: string; internal: boolean; allowHttp: boolean; }

export const MAX_DESTINATIONS = 20;

/** The editor's rows as the API's body: an empty port is 443. A port that isn't a whole number goes as it is (NaN is never sent), so the server names the row. */
export function destinationBody(rows: DestinationDraft[]): DestinationDto[] {
  return rows.map(r => ({ host: r.host.trim(), port: r.port.trim() === '' ? 443 : /^\d+$/.test(r.port.trim()) ? Number(r.port.trim()) : 0, internal: r.internal, allowHttp: r.internal && r.allowHttp }));
}

/** The API's 400 (`errors["destinations[1].host"]`) in words, one line per message. */
export function destinationErrors(error: unknown): string[] {
  const errors = (error as { error?: { errors?: Record<string, unknown> } } | undefined)?.error?.errors;
  const fields = errors && typeof errors === 'object' ? Object.entries(errors) : [];
  const lines = fields.flatMap(([field, messages]) => (Array.isArray(messages) ? messages : [messages]).filter(m => typeof m === 'string').map(m => `${field}: ${m}`));
  return lines.length ? lines : [problemText(error)];
}

/**
 * The hosts and ports an instance's plugin may call, and nothing else (W-27). Everyone who can read the instance sees them; an admin edits the whole list,
 * which is saved with the instance's etag: when someone changed the instance since it was read, the page says to reload instead of saving. Host text comes
 * from an admin and is only ever interpolated.
 */
@Component({
  selector: 'jc-instance-destinations',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceButton, JuiceTable, JuiceCard, LoadError],
  template: `
    <section juiceCard class="jc-card" data-testid="destinations">
      <h2>Destinations</h2>
      <p class="jc-small jc-muted">The only hosts this integration’s plugin may call. Calls to anything else are refused, so an empty list refuses every call. Loopback and
        link-local addresses are never allowed; an <em>internal</em> destination may be a private address, and only an internal one may use plain http.</p>
      @if (data.error()) { <jc-load-error what="destinations" [detail]="error()" (retry)="data.reload()" /> }
      @if (stale()) {
        <div class="jc-notice" role="alert" data-testid="destinations-stale">
          <p>This instance was changed by someone else since you opened it. Reload to see the current list.</p>
          <button juiceButton variant="primary" data-testid="destinations-reload" (click)="reload()">Reload</button>
        </div>
      }
      @if (saveError().length) {
        <ul class="jc-error" role="alert" data-testid="destinations-save-error">@for (m of saveError(); track $index) { <li>{{ m }}</li> }</ul>
      }
      @if (list(); as rows) {
        @if (draft(); as edit) {
          @for (r of edit; track $index) {
            <div class="jc-row" data-testid="destination-edit-row">
              <input data-testid="destination-host-input" aria-label="Host" placeholder="api.example.com" [value]="r.host" (input)="text($index, 'host', $event)" />
              <input data-testid="destination-port-input" aria-label="Port" placeholder="443" size="5" [value]="r.port" (input)="text($index, 'port', $event)" />
              <label><input type="checkbox" data-testid="destination-internal-input" [checked]="r.internal" (change)="flag($index, 'internal', $event)" /> internal</label>
              <label><input type="checkbox" data-testid="destination-http-input" [checked]="r.allowHttp" [disabled]="!r.internal" (change)="flag($index, 'allowHttp', $event)" /> plain http</label>
              <button juiceButton variant="ghost" data-testid="destination-remove" [disabled]="busy()" (click)="removeRow($index)">Remove</button>
            </div>
          }
          <div class="jc-row">
            <button juiceButton variant="ghost" data-testid="destination-add" [disabled]="busy() || edit.length >= max" (click)="addRow()">Add destination</button>
            <button juiceButton variant="primary" data-testid="destinations-save" [disabled]="busy()" (click)="save()">Save</button>
            <button juiceButton variant="ghost" data-testid="destinations-cancel" [disabled]="busy()" (click)="cancel()">Cancel</button>
          </div>
        } @else {
          @if (rows.length === 0) {
            <p class="jc-muted" data-testid="destinations-empty">No destinations: every outbound call is refused.</p>
          } @else {
            <table juiceTable class="jc-table">
              <thead><tr><th>Host</th><th>Port</th><th>Kind</th></tr></thead>
              <tbody>
                @for (d of rows; track $index) {
                  <tr data-testid="destination-row">
                    <td class="jc-mono" data-testid="destination-host">{{ d.host }}</td>
                    <td class="jc-mono">{{ d.port }}</td>
                    <td>{{ d.internal ? 'internal' : 'public' }}{{ d.allowHttp ? ', plain http' : '' }}</td>
                  </tr>
                }
              </tbody>
            </table>
          }
          @if (admin()) { <button juiceButton variant="ghost" data-testid="destinations-edit" [disabled]="busy()" (click)="edit(rows)">Edit</button> }
          @else { <p class="jc-muted jc-small" data-testid="destinations-readonly">Read-only: the admin role changes the list.</p> }
        }
      }
    </section>`,
})
export class InstanceDestinations {
  private readonly api = inject(IntegrationsApi);
  private readonly canAdmin = inject(OBSERVABILITY_CAN_ADMIN);
  readonly instanceId = input.required<string>();
  /** The instance's etag as the page read it: a change (the page reloaded the instance) reads the list again. */
  readonly tag = input<string>('');
  readonly changed = output<void>();
  protected readonly max = MAX_DESTINATIONS;
  protected readonly admin = () => this.canAdmin();
  protected readonly draft = signal<DestinationDraft[] | null>(null);
  protected readonly busy = signal(false);
  protected readonly stale = signal(false);
  protected readonly saveError = signal<string[]>([]);

  protected readonly data = apiResource({
    params: () => ({ id: this.instanceId(), tag: this.tag() }),
    stream: ({ params }) => this.api.destinations(params.id),
  });
  protected readonly error = computed(() => loadErrorText(this.data.error()));
  protected readonly list = computed(() => this.data.value()?.destinations ?? null);

  protected edit(rows: DestinationDto[]) {
    this.saveError.set([]);
    this.draft.set(rows.map(d => ({ host: d.host, port: String(d.port), internal: d.internal, allowHttp: d.allowHttp })));
  }

  protected cancel() { this.draft.set(null); this.saveError.set([]); }

  protected reload() {
    this.stale.set(false);
    this.draft.set(null);
    this.saveError.set([]);
    this.changed.emit();
    this.data.reload();
  }

  protected addRow() { this.draft.update(d => [...(d ?? []), { host: '', port: '443', internal: false, allowHttp: false }]); }
  protected removeRow(i: number) { this.draft.update(d => (d ?? []).filter((_, n) => n !== i)); }
  protected text(i: number, field: 'host' | 'port', e: Event) {
    const value = (e.target as HTMLInputElement).value;
    this.draft.update(d => (d ?? []).map((r, n) => (n === i ? { ...r, [field]: value } : r)));
  }
  protected flag(i: number, field: 'internal' | 'allowHttp', e: Event) {
    const value = (e.target as HTMLInputElement).checked;
    this.draft.update(d => (d ?? []).map((r, n) => (n === i ? { ...r, [field]: value, ...(field === 'internal' && !value ? { allowHttp: false } : {}) } : r)));
  }

  protected save() {
    const rows = this.draft();
    const etag = this.data.value()?.etag;
    if (!rows || !etag || !this.canAdmin()) return;
    this.busy.set(true);
    this.saveError.set([]);
    this.api.putDestinations(this.instanceId(), destinationBody(rows), etag).subscribe({
      next: () => { this.busy.set(false); this.draft.set(null); this.changed.emit(); this.data.reload(); },
      error: e => {
        this.busy.set(false);
        const status = (e as { status?: number }).status;
        if (status === 412) { this.stale.set(true); return; }
        this.saveError.set(status === 403 ? ['Changing destinations needs the admin role in this deployment’s tenant.']
          : status === 428 ? ['Reload the instance before changing it.'] : status === 400 ? destinationErrors(e) : [problemText(e)]);
      },
    });
  }
}

/**
 * One integration instance: state, health and the last validation for everyone; for an admin also its configuration and secret references
 * (never a secret value) and the controls to edit, validate, enable, disable and delete it. Every change carries the instance's etag, so a
 * change made by someone else since it was read is refused and the page says to reload. Plugin text (failure detail, check detail) is untrusted
 * and only ever interpolated.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceButton, JuiceTable, JuiceCard, LinkPipe, RouterLink, JuiceProgress, ContextBar, TimeText, IntegrationForm, InstanceReferences, InstanceDestinations, InlineConfirm, LoadError],
  template: `
    <jc-context-bar>
      <h1>{{ item()?.name ?? 'Integration' }}</h1>
      <span class="jc-spacer"></span>
      @if (item(); as i) {
        <a juiceButton variant="ghost" data-testid="integration-silence" [routerLink]="['silences'] | jcLink" [queryParams]="silenceQuery(i.id)">Silence this instance</a>
      }
      <a juiceButton variant="ghost" [routerLink]="['integrations'] | jcLink">All integrations</a>
    </jc-context-bar>
    @if (data.isLoading()) { <juice-progress class="jc-loading-bar" label="Loading" /> }
    @if (data.error()) { <jc-load-error what="the integration" [detail]="error()" (retry)="data.reload()" /> }

    @if (item(); as i) {
      <section juiceCard class="jc-card">
        <p>
          <span class="jc-badge" data-testid="integration-state" [class]="'jc-badge ' + stateClass(i.state)">{{ i.state }}</span>
          @if (i.stateReason) { <span data-testid="integration-reason"> {{ i.stateReason }}</span> }
        </p>
        <p class="jc-small">
          Plugin
          @if (i.pluginName) { <strong>{{ i.pluginName }}</strong> <span class="jc-mono jc-muted">{{ i.pluginKey }}</span> }
          @else { <span class="jc-mono">{{ i.pluginKey }}</span> <span class="jc-badge jc-health-unhealthy" data-testid="plugin-missing">not installed</span>
            <span class="jc-muted"> The host no longer includes this plugin, so the instance cannot run or be changed until it does.</span> }
          · every {{ i.intervalSeconds }} s · config version {{ i.configVersion }}
        </p>
        <p class="jc-small jc-muted">Created by {{ i.createdBy }} on <jc-time [at]="i.createdAt" /> · changed by {{ i.updatedBy }} <jc-time [at]="i.updatedAt" mode="relative" /></p>
      </section>

      @if (admin()) {
        <div class="jc-row" data-testid="integration-actions">
          <button juiceButton variant="ghost" data-testid="integration-edit" [disabled]="busy() || !i.pluginName" (click)="editing.set(!editing())">Edit</button>
          @if (canValidate(i)) { <button juiceButton variant="ghost" data-testid="integration-validate" [disabled]="busy()" (click)="validate(i)">Validate</button> }
          @if (canEnable(i)) { <button juiceButton variant="primary" data-testid="integration-enable" [disabled]="busy() || !i.pluginName" (click)="run(enable(i))">Enable</button> }
          @if (i.state !== 'Disabled') { <button juiceButton variant="ghost" data-testid="integration-disable" [disabled]="busy()" (click)="run(disable(i))">Disable</button> }
          @if (canDelete(i)) {
            <jc-confirm label="Delete" [question]="'Delete ' + i.name + ' and its checkpoints?'" testid="integration-delete" [busy]="busy()" (confirmed)="remove(i)" />
          }
        </div>
      }
      @if (stale()) {
        <div class="jc-notice" role="alert" data-testid="stale-reload">
          <p>This instance was changed by someone else since you opened it. Reload to see the current version.</p>
          <button juiceButton variant="primary" data-testid="stale-reload-button" (click)="reload()">Reload</button>
        </div>
      }
      @if (actionError()) { <p class="jc-error" role="alert" data-testid="integration-action-error">{{ actionError() }}</p> }

      @if (admin() && editing() && plugin(); as p) {
        <jc-integration-form [plugin]="p" [instance]="i" (saved)="saved()" (cancelled)="editing.set(false)" (reload)="reload()" />
      }

      <section juiceCard class="jc-card" data-testid="integration-health">
        <h2>Health</h2>
        <table juiceTable class="jc-table">
          <tbody>
            <tr><th>Runs</th><td>{{ i.health.runtime }}</td></tr>
            <tr><th>Connectivity</th><td>{{ i.health.connectivity }}</td></tr>
            <tr><th>Authentication</th><td>{{ i.health.authentication }}</td></tr>
            <tr><th>Collection</th><td>{{ i.health.collection }}</td></tr>
            <tr><th>Data</th><td>{{ i.health.freshness === 'ok' ? 'fresh' : i.health.freshness }}@if (i.health.freshnessSeconds !== null) { ({{ i.health.freshnessSeconds }} s old) }</td></tr>
            <tr><th>Last success</th><td><jc-time [at]="i.lastSuccessAt" mode="relative" /></td></tr>
            <tr><th>Last run</th><td><jc-time [at]="i.lastRunAt" mode="relative" /></td></tr>
            <tr><th>Next run</th><td><jc-time [at]="i.nextRunAt" mode="relative" /></td></tr>
            <tr><th>Failures in a row</th><td>{{ i.health.consecutiveFailures }}</td></tr>
            @if (i.health.lastFailure) {
              <tr><th>Last failure</th><td data-testid="integration-failure">{{ i.health.lastFailure }}@if (i.health.lastFailureDetail) { : <span data-testid="integration-failure-detail">{{ i.health.lastFailureDetail }}</span> }</td></tr>
            }
          </tbody>
        </table>
        <p class="jc-small jc-muted">{{ summary(i) }}. Failure text comes from the plugin and is shown as written.</p>
      </section>

      @if (checks(); as c) {
        <section juiceCard class="jc-card" data-testid="integration-report">
          <h2>Validation {{ c.passed ? 'passed' : 'failed' }}@if (c.at) { <span class="jc-muted jc-small"> · <jc-time [at]="c.at" mode="relative" /></span> }</h2>
          <ul>
            @for (k of c.checks; track $index) {
              <li data-testid="integration-check"><span class="jc-badge" [class]="'jc-badge ' + (k.passed ? 'jc-health-healthy' : 'jc-health-unhealthy')">{{ k.passed ? 'pass' : 'fail' }}</span>
                <strong> {{ k.name }}</strong>@if (k.detail) { <span>: {{ k.detail }}</span> }</li>
            }
          </ul>
        </section>
      }

      <jc-instance-destinations [instanceId]="i.id" [tag]="i.etag" (changed)="data.reload()" />

      <jc-instance-references [instanceId]="i.id" />

      @if (admin() && i.config) {
        <section juiceCard class="jc-card" data-testid="integration-config">
          <h2>Configuration</h2>
          <pre class="jc-mono jc-small">{{ json(i.config) }}</pre>
          @if (i.scope && hasKeys(i.scope)) { <h3>Scope</h3><pre class="jc-mono jc-small">{{ json(i.scope) }}</pre> }
          @if (i.secretRefs && hasKeys(i.secretRefs)) {
            <h3>Secret references</h3>
            <ul>@for (r of refs(i); track r[0]) { <li><span class="jc-mono">{{ r[0] }}</span>: <span class="jc-mono">{{ r[1] }}</span></li> }</ul>
          }
        </section>
      } @else if (!admin()) {
        <p class="jc-muted jc-small" data-testid="integration-readonly">Read-only: configuration and secret references are shown to admins only.</p>
      }
    }`,
})
export class IntegrationPage {
  private readonly api = inject(IntegrationsApi);
  private readonly tenants = inject(ApiService).tenant$;
  private readonly router = inject(Router);
  private readonly links = inject(ObservabilityLinks);
  private readonly canAdmin = inject(OBSERVABILITY_CAN_ADMIN);
  readonly id = input.required<string>();
  protected readonly admin = () => this.canAdmin();
  protected readonly stateClass = integrationStateClass;
  protected readonly editing = signal(false);
  protected readonly busy = signal(false);
  protected readonly stale = signal(false);
  protected readonly actionError = signal('');
  /** The report of the validation just run; before one, the instance's last. */
  private readonly fresh = signal<{ passed: boolean; checks: ValidationCheckDto[]; at: string } | null>(null);

  protected readonly data = apiResource({
    params: () => this.id(),
    stream: ({ params }) => forkJoin({ instance: this.api.instance(params), plugins: this.api.plugins() }),
  });
  protected readonly error = computed(() => loadErrorText(this.data.error()));
  protected readonly item = computed(() => this.data.value()?.instance ?? null);
  protected readonly plugin = computed(() => this.data.value()?.plugins.find(p => p.key === this.item()?.pluginKey) ?? null);
  protected readonly checks = computed(() => this.fresh() ?? this.item()?.lastValidation ?? null);

  constructor() {
    // A different tenant starts afresh: no open form or draft, refusal, stale notice, report or delete confirmation from the last one.
    this.tenants.pipe(map(t => t.id), distinctUntilChanged(), skip(1), takeUntilDestroyed()).subscribe(() => {
      this.busy.set(false);
      this.reload();
    });
  }

  protected readonly silenceQuery = silenceInstanceQuery;
  protected summary(i: IntegrationInstanceDto) { return integrationHealthText(i); }
  protected canValidate(i: IntegrationInstanceDto) { return VALIDATABLE.includes(i.state) && !!i.pluginName; }
  protected canEnable(i: IntegrationInstanceDto) { return i.state === 'Validated' || i.state === 'Disabled'; }
  protected canDelete(i: IntegrationInstanceDto) { return DELETABLE.includes(i.state); }
  protected json(o: unknown) { return JSON.stringify(o, null, 2); }
  protected hasKeys(o: object) { return Object.keys(o).length > 0; }
  protected refs(i: IntegrationInstanceDto) { return Object.entries(i.secretRefs ?? {}); }
  protected enable(i: IntegrationInstanceDto) { return this.api.enable(i.id); }
  protected disable(i: IntegrationInstanceDto) { return this.api.disable(i.id); }

  protected reload() {
    this.stale.set(false);
    this.editing.set(false);
    this.actionError.set('');
    this.fresh.set(null);
    this.data.reload();
  }

  protected saved() {
    this.editing.set(false);
    this.fresh.set(null);
    this.data.reload();
  }

  private fail(e: unknown) {
    this.busy.set(false);
    const status = (e as { status?: number }).status;
    if (status === 412) { this.stale.set(true); return; }
    this.actionError.set(status === 403 ? 'Changing integrations needs the admin role in this deployment’s tenant.'
      : status === 428 ? 'Reload the instance before changing it.' : problemText(e));
  }

  protected run(call: Observable<unknown>) {
    this.busy.set(true);
    this.actionError.set('');
    this.stale.set(false);
    call.subscribe({ next: () => { this.busy.set(false); this.fresh.set(null); this.data.reload(); }, error: e => this.fail(e) });
  }

  protected validate(i: IntegrationInstanceDto) {
    this.busy.set(true);
    this.actionError.set('');
    this.stale.set(false);
    this.api.validate(i.id).subscribe({
      next: r => { this.busy.set(false); this.fresh.set({ passed: r.report.passed, checks: r.report.checks, at: r.report.at }); this.data.reload(); },
      error: e => this.fail(e),
    });
  }

  protected remove(i: IntegrationInstanceDto) {
    if (this.busy()) return;
    this.busy.set(true);
    this.actionError.set('');
    this.api.delete(i.id, i.etag).subscribe({
      next: () => { this.busy.set(false); this.router.navigate(this.links.to('integrations')); },
      error: e => this.fail(e),   // busy goes false, which closes the confirm and leaves the error showing
    });
  }
}
