import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { JuiceOption, JuiceSelect, JuiceInput, JuiceField, JuiceButton } from '@juice-js/ui';
import { apiResource } from '../shared/resource';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { map } from 'rxjs';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { ContextBar } from '../shared/ui';
import { LogTable } from '../shared/telemetry';

/** Log search (Console requirements §7): by service, severity, text, trace or span; each record links to its trace. */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceOption, JuiceSelect, JuiceInput, JuiceField, JuiceButton, FormsModule, ContextBar, LogTable],
  template: `
    <jc-context-bar><h1>Logs</h1></jc-context-bar>
    <!-- On a phone the fields past "Message contains" sit behind "Filters (n)", so the records start on the first screen (#217). -->
    <form class="jc-filter-form" [class.jc-filters-open]="filtersOpen()" (ngSubmit)="apply(f.value)" #f="ngForm">
      <juice-field class="jc-more-filter" label="Service">
        <juice-select name="service" [ngModel]="service() ?? ''">
          <juice-option value="">Any</juice-option>
          @for (s of services.value() ?? []; track s.id) { <juice-option [value]="s.id">{{ s.key }}</juice-option> }
        </juice-select>
      </juice-field>
      <juice-field class="jc-field-sm jc-more-filter" label="Severity at least">
        <juice-select name="severity" [ngModel]="severity() ?? ''">
          <juice-option value="">Any</juice-option><juice-option value="5">Debug</juice-option><juice-option value="9">Info</juice-option>
          <juice-option value="13">Warn</juice-option><juice-option value="17">Error</juice-option><juice-option value="21">Fatal</juice-option>
        </juice-select>
      </juice-field>
      <juice-field class="jc-field-wide" label="Message contains"><input juiceInput name="q" [ngModel]="q() ?? ''"></juice-field>
      <juice-field class="jc-more-filter" label="Trace ID"><input juiceInput name="trace" [ngModel]="trace() ?? ''"></juice-field>
      <juice-field class="jc-more-filter" label="Span ID"><input juiceInput name="spanId" [ngModel]="spanId() ?? ''"></juice-field>
      <button juiceButton variant="ghost" type="button" class="jc-filters-toggle" data-testid="logs-filters-toggle" [attr.aria-expanded]="filtersOpen()"
        (click)="filtersOpen.set(!filtersOpen())">Filters ({{ moreFilters() }})</button>
      <button juiceButton variant="primary" type="submit">Search</button>
      <button juiceButton variant="ghost" type="button" (click)="clear()">Clear</button>
    </form>
    <jc-log-table [query]="query()" />`,
})
export class LogsPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);

  readonly service = input<string>();
  /** Whether the narrow layout shows the fields behind "Filters (n)"; wide layouts always show them. */
  protected readonly filtersOpen = signal(false);
  readonly severity = input<string>();
  readonly q = input<string>();
  readonly trace = input<string>();
  readonly spanId = input<string>();
  /** How many of the fields behind "Filters" are set, so a hidden filter is never a surprise. */
  protected readonly moreFilters = computed(() => [this.service(), this.severity(), this.trace(), this.spanId()].filter(Boolean).length);
  readonly instance = input<string>();
  readonly resource = input<string>();

  protected readonly services = apiResource({ stream: () => this.api.resources('service').pipe(map(p => p.items)) });
  protected readonly query = computed(() => ({
    serviceId: this.service(), minSeverity: this.severity(), q: this.q(), traceId: this.trace(), spanId: this.spanId(),
    instanceId: this.instance(), resourceId: this.resource(),
  }));

  apply(value: Record<string, unknown>) {
    const queryParams: Record<string, unknown> = {};
    for (const [key, v] of Object.entries(value)) queryParams[key] = v === '' || v === undefined ? null : v;
    void this.router.navigate([], { queryParams, queryParamsHandling: 'merge' });
  }

  clear() { void this.router.navigate([], { queryParams: this.ctx.keep() }); }
}
