import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { JuiceOption, JuiceSelect, JuiceInput, JuiceField, JuiceButton } from '@juice-js/ui';
import { apiResource } from '../shared/resource';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { map } from 'rxjs';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { ContextBar } from '../shared/ui';
import { TraceTable } from '../shared/telemetry';

/**
 * Trace search (Console requirements §5): narrow from a service and time window to one trace by operation, status,
 * duration, instance, resource, dependency, trace or span id, and span attributes such as `http.route=/orders` or
 * `messaging.destination.name=orders`. Every filter is a URL parameter, so a search is a shareable link.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceOption, JuiceSelect, JuiceInput, JuiceField, JuiceButton, FormsModule, ContextBar, TraceTable],
  template: `
    <jc-context-bar><h1>Traces</h1></jc-context-bar>
    <form class="jc-filter-form" (ngSubmit)="apply(f.value)" #f="ngForm">
      <juice-field label="Service">
        <juice-select name="service" [ngModel]="service() ?? ''">
          <juice-option value="">Any</juice-option>
          @for (s of services.value() ?? []; track s.id) { <juice-option [value]="s.id">{{ s.key }}</juice-option> }
        </juice-select>
      </juice-field>
      <juice-field label="Operation"><input juiceInput name="op" [ngModel]="op() ?? ''"></juice-field>
      <juice-field class="jc-field-sm" label="Status">
        <juice-select name="status" [ngModel]="status() ?? ''">
          <juice-option value="">Any</juice-option><juice-option value="error">Error</juice-option><juice-option value="ok">No error</juice-option>
        </juice-select>
      </juice-field>
      <juice-field class="jc-field-sm" label="HTTP status">
        <juice-select name="http" [ngModel]="http() ?? ''">
          <juice-option value="">Any</juice-option>
          @for (c of httpClasses; track c) { <juice-option [value]="c">{{ c }}</juice-option> }
        </juice-select>
      </juice-field>
      <juice-field class="jc-field-md" label="Min duration (ms)"><input juiceInput type="number" min="0" name="min" [ngModel]="min() ?? ''"></juice-field>
      <juice-field class="jc-field-md" label="Max duration (ms)"><input juiceInput type="number" min="0" name="max" [ngModel]="max() ?? ''"></juice-field>
      <juice-field label="Trace ID"><input juiceInput name="trace" [ngModel]="trace() ?? ''"></juice-field>
      <juice-field label="Span ID"><input juiceInput name="spanId" [ngModel]="spanId() ?? ''"></juice-field>
      <juice-field class="jc-field-wide" label="Attributes">
        <input juiceInput name="attr" [ngModel]="attributes().join(', ')" placeholder="http.route=/orders, messaging.destination.name=orders">
      </juice-field>
      <button juiceButton variant="primary" type="submit">Search</button>
      <button juiceButton variant="ghost" type="button" (click)="clear()">Clear</button>
    </form>
    @if (instance() || resource() || dependency()) {
      <p class="jc-muted">Also filtered by {{ scopeText() }}.
        <a href="" (click)="$event.preventDefault(); apply({ instance: null, resource: null, dependency: null })">Remove</a></p>
    }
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
  protected readonly scopeText = computed(() =>
    [this.instance() && 'an instance', this.resource() && 'a resource', this.dependency() && 'a dependency'].filter(x => !!x).join(', '));
  protected readonly attributes = computed(() => {
    const a = this.attr();
    return a === undefined ? [] : Array.isArray(a) ? a : [a];
  });
  protected readonly query = computed(() => ({
    serviceId: this.service(), operation: this.op(), status: this.status(), httpStatus: this.http(), minDurationMs: this.min(), maxDurationMs: this.max(),
    traceId: this.trace(), spanId: this.spanId(), attribute: this.attributes(), instanceId: this.instance(),
    resourceId: this.resource(), dependencyId: this.dependency(),
  }));

  apply(value: Record<string, unknown>) {
    const queryParams: Record<string, unknown> = {};
    for (const [key, v] of Object.entries(value)) queryParams[key] = v === '' || v === undefined ? null : v;
    if (typeof value['attr'] === 'string') {
      queryParams['attr'] = (value['attr'] as string).split(',').map(a => a.trim()).filter(Boolean);
    }
    void this.router.navigate([], { queryParams, queryParamsHandling: 'merge' });
  }

  clear() {
    void this.router.navigate([], { queryParams: this.ctx.keep() });
  }
}
