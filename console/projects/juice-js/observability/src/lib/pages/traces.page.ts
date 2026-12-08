import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { JuiceOption, JuiceSelect, JuiceInput, JuiceField } from '@juice-js/ui';
import { apiResource } from '../shared/resource';
import { Router } from '@angular/router';
import { map } from 'rxjs';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { ContextBar } from '../shared/ui';
import { TraceTable } from '../shared/telemetry';
import { FilterChip, FilterToolbar } from '../shared/filter-toolbar';

/**
 * Trace search (Console requirements §5): narrow from a service and time window to one trace by operation, status,
 * duration, instance, resource, dependency, trace or span id, and span attributes such as `http.route=/orders` or
 * `messaging.destination.name=orders`. Every filter is a URL parameter, so a search is a shareable link.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceOption, JuiceSelect, JuiceInput, JuiceField, ContextBar, TraceTable, FilterToolbar],
  template: `
    <jc-context-bar><h1>Traces</h1></jc-context-bar>
    <jc-filter-toolbar label="Filter traces" [more]="more" [moreCount]="moreCount()" [chips]="chips()" (remove)="remove($event)" (clear)="clear()">
      <input jcFilterSearch juiceInput type="search" data-testid="traces-operation" aria-label="Operation" placeholder="Operation, e.g. GET /orders"
        [value]="op() ?? ''" (change)="text('op', $event)" (keydown.enter)="text('op', $event)">
      <juice-select label="Service" data-testid="traces-service" [value]="service() ?? ''" (valueChange)="set('service', $event)">
        <juice-option value="">Any service</juice-option>
        @for (s of services.value() ?? []; track s.id) { <juice-option [value]="s.id">{{ s.key }}</juice-option> }
      </juice-select>
      <juice-select label="Status" data-testid="traces-status" [value]="status() ?? ''" (valueChange)="set('status', $event)">
        <juice-option value="">Any status</juice-option><juice-option value="error">Errors only</juice-option><juice-option value="ok">No errors</juice-option>
      </juice-select>
    </jc-filter-toolbar>
    <ng-template #more>
      <juice-field label="HTTP status">
        <juice-select [value]="http() ?? ''" (valueChange)="set('http', $event)">
          <juice-option value="">Any</juice-option>
          @for (c of httpClasses; track c) { <juice-option [value]="c">{{ c }}</juice-option> }
        </juice-select>
      </juice-field>
      <juice-field label="Min duration (ms)"><input juiceInput type="number" min="0" [value]="min() ?? ''" (change)="text('min', $event)"></juice-field>
      <juice-field label="Max duration (ms)"><input juiceInput type="number" min="0" [value]="max() ?? ''" (change)="text('max', $event)"></juice-field>
      <juice-field label="Span attributes, comma-separated">
        <input juiceInput [value]="attributes().join(', ')" (change)="text('attr', $event)" placeholder="http.route=/orders, messaging.destination.name=orders"></juice-field>
      <juice-field label="Trace ID"><input juiceInput [value]="trace() ?? ''" (change)="text('trace', $event)"></juice-field>
      <juice-field label="Span ID"><input juiceInput [value]="spanId() ?? ''" (change)="text('spanId', $event)"></juice-field>
    </ng-template>
    <jc-trace-table [query]="query()" [limit]="100" />`,

})
export class TracesPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);

  readonly service = input<string>();
  readonly op = input<string>();
  readonly status = input<string>();
  readonly http = input<string>();
  readonly min = input<string>();
  readonly max = input<string>();
  readonly trace = input<string>();
  readonly spanId = input<string>();
  readonly attr = input<string | string[]>();
  readonly instance = input<string>();
  readonly resource = input<string>();
  readonly dependency = input<string>();

  protected readonly httpClasses = ['2xx', '3xx', '4xx', '5xx'];
  protected readonly services = apiResource({ stream: () => this.api.resources('service').pipe(map(p => p.items)) });
  protected readonly attributes = computed(() => {
    const a = this.attr();
    return a === undefined ? [] : Array.isArray(a) ? a : [a];
  });
  protected readonly query = computed(() => ({
    serviceId: this.service(), operation: this.op(), status: this.status(), httpStatus: this.http(), minDurationMs: this.min(), maxDurationMs: this.max(),
    traceId: this.trace(), spanId: this.spanId(), attribute: this.attributes(), instanceId: this.instance(),
    resourceId: this.resource(), dependencyId: this.dependency(),
  }));

  /** The filters under More filters that are set. */
  protected readonly moreCount = computed(() => [this.http(), this.min(), this.max(), this.trace(), this.spanId()].filter(Boolean).length + (this.attributes().length ? 1 : 0));
  /** Every filter in the URL, as a chip: those inline and under More filters, and the scopes other pages link in with (an instance, say). */
  protected readonly chips = computed<FilterChip[]>(() => {
    const name = (id: string) => this.services.value()?.find(s => s.id === id)?.key ?? id;
    const short = (id: string) => (id.length > 12 ? `${id.slice(0, 8)}…` : id);
    return [
      ...(this.op() ? [{ key: 'op', label: `Operation: ${this.op()}` }] : []),
      ...(this.service() ? [{ key: 'service', label: `Service: ${name(this.service()!)}` }] : []),
      ...(this.status() ? [{ key: 'status', label: this.status() === 'error' ? 'Errors only' : 'No errors' }] : []),
      ...(this.http() ? [{ key: 'http', label: `HTTP ${this.http()}` }] : []),
      ...(this.min() ? [{ key: 'min', label: `≥ ${this.min()} ms` }] : []),
      ...(this.max() ? [{ key: 'max', label: `≤ ${this.max()} ms` }] : []),
      ...this.attributes().map(a => ({ key: 'attr', value: a, label: a })),
      ...(this.trace() ? [{ key: 'trace', label: `Trace ${short(this.trace()!)}` }] : []),
      ...(this.spanId() ? [{ key: 'spanId', label: `Span ${short(this.spanId()!)}` }] : []),
      ...(this.instance() ? [{ key: 'instance', label: 'One instance' }] : []),
      ...(this.resource() ? [{ key: 'resource', label: 'One resource' }] : []),
      ...(this.dependency() ? [{ key: 'dependency', label: 'One dependency' }] : []),
    ];
  });

  /** A filter changed: into the URL at once (blank removes it). Attributes are a list, from comma-separated text. */
  protected set(key: string, value: unknown) {
    const v = key === 'attr' && typeof value === 'string' ? value.split(',').map(a => a.trim()).filter(Boolean) : value;
    void this.router.navigate([], { queryParams: { [key]: v === '' || v === undefined || (Array.isArray(v) && !v.length) ? null : v }, queryParamsHandling: 'merge' });
  }

  protected text(key: string, event: Event) { this.set(key, (event.target as HTMLInputElement).value.trim()); }

  protected remove(chip: FilterChip) {
    this.set(chip.key, chip.key === 'attr' ? this.attributes().filter(a => a !== chip.value) : null);
  }

  clear() {
    void this.router.navigate([], { queryParams: this.ctx.keep() });
  }
}
