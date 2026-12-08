import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { JuiceOption, JuiceSelect, JuiceInput, JuiceField } from '@juice-js/ui';
import { apiResource } from '../shared/resource';
import { Router } from '@angular/router';
import { map } from 'rxjs';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { ContextBar } from '../shared/ui';
import { LogTable } from '../shared/telemetry';
import { FilterChip, FilterToolbar } from '../shared/filter-toolbar';

/** Log search (Console requirements §7): by service, severity, text, trace or span; each record links to its trace. */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceOption, JuiceSelect, JuiceInput, JuiceField, ContextBar, LogTable, FilterToolbar],
  template: `
    <jc-context-bar><h1>Logs</h1></jc-context-bar>
    <jc-filter-toolbar label="Filter logs" [more]="more" [moreCount]="moreCount()" [chips]="chips()" (remove)="set($event.key, null)" (clear)="clear()">
      <input jcFilterSearch juiceInput type="search" data-testid="logs-text" aria-label="Message contains" placeholder="Message contains…"
        [value]="q() ?? ''" (change)="text('q', $event)" (keydown.enter)="text('q', $event)">
      <juice-select label="Service" data-testid="logs-service" [value]="service() ?? ''" (valueChange)="set('service', $event)">
        <juice-option value="">Any service</juice-option>
        @for (s of services.value() ?? []; track s.id) { <juice-option [value]="s.id">{{ s.key }}</juice-option> }
      </juice-select>
      <juice-select label="Severity at least" data-testid="logs-severity" [value]="severity() ?? ''" (valueChange)="set('severity', $event)">
        <juice-option value="">Any severity</juice-option>
        @for (l of levels; track l.value) { <juice-option [value]="l.value">{{ l.name }} and above</juice-option> }
      </juice-select>
    </jc-filter-toolbar>
    <ng-template #more>
      <juice-field label="Trace ID"><input juiceInput [value]="trace() ?? ''" (change)="text('trace', $event)"></juice-field>
      <juice-field label="Span ID"><input juiceInput [value]="spanId() ?? ''" (change)="text('spanId', $event)"></juice-field>
    </ng-template>
    <jc-log-table [query]="query()" />`,

})
export class LogsPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);

  readonly service = input<string>();
  readonly severity = input<string>();
  readonly q = input<string>();
  readonly trace = input<string>();
  readonly spanId = input<string>();
  readonly instance = input<string>();
  readonly resource = input<string>();

  protected readonly services = apiResource({ stream: () => this.api.resources('service').pipe(map(p => p.items)) });
  protected readonly query = computed(() => ({
    serviceId: this.service(), minSeverity: this.severity(), q: this.q(), traceId: this.trace(), spanId: this.spanId(),
    instanceId: this.instance(), resourceId: this.resource(),
  }));

  protected readonly levels = [{ value: '5', name: 'Debug' }, { value: '9', name: 'Info' }, { value: '13', name: 'Warn' }, { value: '17', name: 'Error' }, { value: '21', name: 'Fatal' }];
  protected readonly moreCount = computed(() => [this.trace(), this.spanId()].filter(Boolean).length);
  /** The filters set, as chips; the main search shows in its own field (an echo of it as page text would be a second copy). */
  protected readonly chips = computed<FilterChip[]>(() => {
    const name = (id: string) => this.services.value()?.find(s => s.id === id)?.key ?? id;
    const short = (id: string) => (id.length > 12 ? `${id.slice(0, 8)}…` : id);
    const level = this.levels.find(l => l.value === this.severity())?.name ?? this.severity();
    return [
      ...(this.service() ? [{ key: 'service', label: `Service: ${name(this.service()!)}` }] : []),
      ...(this.severity() ? [{ key: 'severity', label: `${level} and above` }] : []),
      ...(this.trace() ? [{ key: 'trace', label: `Trace ${short(this.trace()!)}` }] : []),
      ...(this.spanId() ? [{ key: 'spanId', label: `Span ${short(this.spanId()!)}` }] : []),
      ...(this.instance() ? [{ key: 'instance', label: 'One instance' }] : []),
      ...(this.resource() ? [{ key: 'resource', label: 'One resource' }] : []),
    ];
  });

  /** A filter changed: into the URL at once (blank removes it). */
  protected set(key: string, value: unknown) {
    void this.router.navigate([], { queryParams: { [key]: value === '' || value === undefined ? null : value }, queryParamsHandling: 'merge' });
  }

  protected text(key: string, event: Event) { this.set(key, (event.target as HTMLInputElement).value.trim()); }

  clear() { void this.router.navigate([], { queryParams: this.ctx.keep() }); }
}
