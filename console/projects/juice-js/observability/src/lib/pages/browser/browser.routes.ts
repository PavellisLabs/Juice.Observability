import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { Routes, RouterLink } from '@angular/router';
import { JuiceTable } from '@juice-js/ui';
import { ContextService } from '../../core/context.service';
import { LinkPipe } from '../../core/options';
import { formatDuration } from '../../shared/format';
import { LoadError } from '../../shared/load-error';
import { apiResource } from '../../shared/resource';
import { loadErrorText, Loading } from '../../shared/telemetry';
import { ContextBar } from '../../shared/ui';
import { BrowserApi, appKey } from './browser-api';
import { VitalValue } from './vitals';

/** Browser application overview (RUM-4): every browser app seen in the window, with its page views, vitals (p75), JavaScript errors and API p95. */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ContextBar, JuiceTable, LinkPipe, LoadError, Loading, RouterLink, VitalValue],
  template: `
    <jc-context-bar><h1>Browser</h1></jc-context-bar>
    @if (data.isLoading()) { <jc-loading [refresh]="data.hasValue()" /> }
    @if (data.error()) { <jc-load-error what="browser applications" [detail]="error()" (retry)="data.reload()" /> }
    <table juiceTable class="jc-table" data-testid="browser-apps">
      <thead><tr><th>Application</th><th>Environment</th><th>Page views</th><th>LCP</th><th>INP</th><th>CLS</th><th>JS errors</th><th>API p95</th></tr></thead>
      <tbody>
        @for (a of apps(); track a.key + a.environment) {
          <tr data-testid="browser-app">
            <td><a [routerLink]="['browser', a.key] | jcLink" [queryParams]="ctx.keep({ env: a.environment })">{{ a.key }}</a></td>
            <td>{{ a.environment }}</td>
            <td>{{ a.pageViews }}</td>
            <td><jc-vital vital="lcp" [value]="a.lcp" /></td>
            <td><jc-vital vital="inp" [value]="a.inp" /></td>
            <td><jc-vital vital="cls" [value]="a.cls" /></td>
            <td>{{ a.errors }}</td>
            <td>{{ ms(a.apiP95) }}</td>
          </tr>
        } @empty { @if (data.hasValue()) { <tr><td colspan="8" class="jc-muted" data-testid="browser-empty">
          No browser telemetry in this window. Register a browser source and add the browser SDK to your app; its pages appear here a minute after the first view.
        </td></tr> } }
      </tbody>
    </table>`,
})
export class BrowserAppsPage {
  protected readonly ctx = inject(ContextService);
  protected readonly ms = formatDuration;
  private readonly api = inject(BrowserApi);
  protected readonly data = apiResource({
    params: () => ({ env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() }),
    stream: ({ params }) => this.api.apps({ environment: params.env, ...this.ctx.window() }),
  });
  protected readonly error = computed(() => loadErrorText(this.data.error()));
  protected readonly apps = computed(() => (this.data.value()?.items ?? []).map(a => ({ ...a, key: appKey(a) })));
}

/** The Browser area: the overview, and one application's views (`browser/:app`, the app's key encoded as one segment). */
export const BROWSER_ROUTES: Routes = [
  { path: '', title: 'Browser · Pavellis Observability', component: BrowserAppsPage },
  { path: ':app', title: 'Browser application · Pavellis Observability', loadComponent: () => import('./browser-app.page').then(m => m.BrowserAppPage) },
];
export default BROWSER_ROUTES;
