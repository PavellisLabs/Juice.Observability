import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { JuiceOption, JuiceSelect, JuiceField } from '@juice-js/ui';
import { apiResource } from '../shared/resource';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { map } from 'rxjs';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { ContextBar } from '../shared/ui';
import { FilterToolbar } from '../shared/filter-toolbar';
import { MetricExplorer } from '../shared/telemetry';

/** Metrics of a service or a host (Console requirements §7): pick a scope, then a metric. */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceOption, JuiceSelect, FormsModule, ContextBar, MetricExplorer, FilterToolbar],
  template: `
    <jc-context-bar><h1>Metrics</h1></jc-context-bar>
    <jc-filter-toolbar label="Scope of the metrics">
        <juice-select label="Service" [ngModel]="service() ?? ''" (ngModelChange)="scope({ service: $event || null, resource: null })">
          <juice-option value="">Any service</juice-option>
          @for (s of services.value() ?? []; track s.id) { <juice-option [value]="s.id">{{ s.key }}</juice-option> }
        </juice-select>
        <juice-select label="Host" [ngModel]="resource() ?? ''" (ngModelChange)="scope({ resource: $event || null, service: null })">
          <juice-option value="">Any host</juice-option>
          @for (h of hosts.value() ?? []; track h.id) { <juice-option [value]="h.id">{{ h.displayName }}</juice-option> }
        </juice-select>
    </jc-filter-toolbar>
    <jc-metric-explorer [scope]="query()" [initial]="metric() ?? null" />`,
})
export class MetricsPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  readonly service = input<string>();
  readonly resource = input<string>();
  readonly metric = input<string>();

  protected readonly services = apiResource({ stream: () => this.api.resources('service').pipe(map(p => p.items)) });
  protected readonly hosts = apiResource({ stream: () => this.api.resources('host').pipe(map(p => p.items)) });
  protected readonly query = computed(() => ({ serviceId: this.service(), resourceId: this.resource() }));

  scope(change: Record<string, string | null>) {
    void this.router.navigate([], { queryParams: change, queryParamsHandling: 'merge' });
  }
}
