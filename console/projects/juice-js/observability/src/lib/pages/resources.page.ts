import { LinkPipe } from '../core/options';
import { JuiceInput, JuicePaginator, JuiceProgress, JuiceTable } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { apiResource } from '../shared/resource';
import { RouterLink } from '@angular/router';
import { LoadError } from '../shared/load-error';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { TimeText } from '../shared/format';
import { ContextBar } from '../shared/ui';
import { FilterToolbar } from '../shared/filter-toolbar';
import { loadErrorText } from '../shared/telemetry';
import { screenPages } from '../shared/paging';

const TYPES = ['host', 'container', 'k8s-pod', 'database', 'messaging-destination'];

/**
 * Where services run and what they use (Console requirements §11): hosts, containers, pods, databases and
 * destinations, as discovery reconciled them. Never deleted automatically; renames come only from configured aliases.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FilterToolbar, JuiceInput, JuiceTable, LinkPipe, RouterLink, JuicePaginator, JuiceProgress, ContextBar, TimeText, LoadError],
  template: `
    <jc-context-bar><h1>Resources</h1></jc-context-bar>
    <jc-filter-toolbar label="Filter resources">
      <input jcFilterSearch juiceInput type="search" data-testid="page-filter" aria-label="Filter resources" placeholder="Filter resources by name or key…" [value]="filter()" (input)="onFilter($event)">
      <nav class="jc-ft" aria-label="Resources by type">
        @for (t of types; track t) {
          <a class="jc-chip" [class.jc-selected]="t === (type() ?? 'host')" [attr.aria-current]="t === (type() ?? 'host') ? 'page' : null"
            [routerLink]="['resources'] | jcLink" [queryParams]="ctx.keep({ type: t })">{{ t }}</a>
        }
      </nav>
    </jc-filter-toolbar>
    @if (resources.isLoading()) { <juice-progress class="jc-loading-bar" label="Loading" /> }
    @if (resources.error()) { <jc-load-error what="resources" [detail]="error()" (retry)="resources.reload()" /> }
    @if (capped()) { <p class="jc-notice">Showing the first 5,000 only. Narrow the list with the filter field or a type.</p> }
    <table juiceTable class="jc-table">
      <thead><tr><th>Name</th><th>Key</th><th>First seen</th><th>Last seen</th></tr></thead>
      <tbody>
        @for (r of pages.visible(); track r.id) {
          <tr><td><a [routerLink]="['resources', r.id] | jcLink" [queryParams]="ctx.keep()">{{ r.displayName }}</a></td>
              <td class="jc-mono jc-small">{{ r.key }}</td><td><jc-time [at]="r.firstSeen" mode="relative" /></td><td><jc-time [at]="r.lastSeen" mode="relative" /></td></tr>
        } @empty { @if (resources.hasValue()) { <tr><td colspan="4" class="jc-muted">{{ filter() ? 'None match "' + filter() + '".' : 'None seen.' }}</td></tr> } }
      </tbody>
    </table>
    @if (pages.needed()) {
      <juice-paginator [label]="'Resources pages'" [length]="rows().length" [pageSize]="pages.size()" [pageIndex]="pages.index()"
                       [pageSizeOptions]="pages.sizes" (page)="pages.change($event)" />
    }`,
})
export class ResourcesPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  protected readonly types = TYPES;
  readonly type = input<string>();
  protected readonly filter = signal('');

  protected readonly resources = apiResource({
    params: () => this.type() ?? 'host',
    stream: ({ params }) => this.api.resources(params),
  });
  protected readonly error = computed(() => loadErrorText(this.resources.error()));
  protected readonly capped = computed(() => (this.resources.value()?.nextCursor ?? null) !== null);
  protected readonly rows = computed(() => (this.resources.value()?.items ?? [])
    .filter(r => !this.filter() || `${r.displayName} ${r.key}`.toLowerCase().includes(this.filter().toLowerCase())));

  protected readonly pages = screenPages(this.rows);

  protected onFilter(event: Event) { this.filter.set((event.target as HTMLInputElement).value); }
}
