import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { JuiceButton, JuiceCard } from '@juice-js/ui';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, map, of } from 'rxjs';
import { ApiService } from '../../core/api.service';
import type { IntegrationInstanceDto } from '../../core/integrations-api';
import { Page, PlatformLevel } from '../../core/models';
import { LinkPipe } from '../../core/options';
import { InstalledModules } from '../../modules/installed-modules';
import { formatAgo, plural } from '../format';
import { LoadError } from '../load-error';
import { formatRate } from '../platform-panel';
import { apiResource } from '../resource';
import { loadErrorText } from '../telemetry';

const DOT: Record<PlatformLevel, string> = { ok: 'jc-health-healthy', warn: 'jc-health-degraded', bad: 'jc-health-unhealthy', unknown: 'jc-health-unknown' };
const RANK: Record<PlatformLevel, number> = { ok: 0, unknown: 1, warn: 2, bad: 3 };
const worst = (levels: PlatformLevel[]): PlatformLevel => levels.reduce((w, l) => (RANK[l] > RANK[w] ? l : w), 'ok' as PlatformLevel);
const INTEGRATION: Record<string, PlatformLevel> = { Enabled: 'ok', Degraded: 'warn', Failed: 'bad' };

interface Row { key: string; label: string; detail: string; level: PlatformLevel }

/**
 * The Overview's platform status for operators, its main rows shown until the operator hides them (owner, 10 Dec); the full panel is the Platform page. A viewer sees
 * nothing and asks for nothing (`/platform/overview` is for operators), and a 403 from a role taken away since sign-in hides it.
 */
@Component({
  selector: 'jc-platform-summary',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceCard, JuiceButton, LoadError, RouterLink, LinkPipe],
  styles: `
    .jc-psum-head { display: flex; align-items: center; gap: 8px; margin: 0; font-size: var(--jc-font-md); }
    .jc-psum-row { display: grid; grid-template-columns: 8px minmax(0, 1fr) auto; gap: 8px; align-items: center; padding: 6px 0; border-top: 1px solid var(--jc-border); font-size: var(--jc-font-sm); }
    .jc-psum-label { overflow-wrap: anywhere; }
    .jc-dot { width: 8px; height: 8px; border-radius: 50%; background: currentColor; flex: none; }`,
  template: `
    @if (shown()) {
      <section juiceCard class="jc-card" aria-labelledby="jc-psum-title" data-testid="platform-summary">
        <div class="jc-row">
          <h2 #psumTitle id="jc-psum-title" class="jc-psum-head" tabindex="-1">@if (head(); as h) { <span class="jc-dot" [class]="dot(h.level)"></span>{{ h.text }} } @else { Platform }</h2>
          <span class="jc-spacer"></span>
          @if (rows().length) {
            <button juiceButton variant="ghost" size="sm" type="button" aria-controls="jc-psum-rows" [attr.aria-expanded]="open()" (click)="open.set(!open())"
            data-testid="platform-summary-toggle">{{ open() ? 'Hide details' : 'Show details' }}</button>
          }
        </div>
        @if (error()) { <jc-load-error what="platform status" [detail]="error()" [focusAfter]="psumTitle" (retry)="platform.reload()" /> }
        <div id="jc-psum-rows" [hidden]="!open()">
          @for (r of rows(); track r.key) {
            <div class="jc-psum-row"><span class="jc-dot" [class]="dot(r.level)"></span>
              <span class="jc-psum-label">{{ r.label }}</span><span class="jc-muted">{{ r.detail }}</span></div>
          }
          <p class="jc-small"><span class="jc-muted">Summary. Workers, backlogs, storage and query load are on the Platform page.</span>&ngsp;
            <a [routerLink]="['platform'] | jcLink" data-testid="open-platform">Open Platform page →</a></p>
        </div>
      </section>
    }`,
})
export class PlatformSummary {
  private readonly api = inject(ApiService);
  private readonly installed = inject(InstalledModules);
  protected readonly open = signal(true);

  private readonly canOperate = toSignal(this.api.tenant$.pipe(map(t => !!t.canOperate), catchError(() => of(false))), { initialValue: false });
  /** Idle (no request) until the tenant says the user is an operator. */
  protected readonly platform = apiResource({ params: () => this.canOperate() || undefined, stream: () => this.api.platformOverview() });
  /** Only after the platform answered, so a viewer or a refused operator never asks; a refused or failed list just leaves the rows out. */
  private readonly instances = apiResource({
    params: () => (this.platform.hasValue() && this.installed.names().has('integrations')) || undefined,
    stream: () => this.api.tenantGet<Page<IntegrationInstanceDto>>('/integrations/instances', { limit: 100 })
      .pipe(map(p => p.items), catchError(() => of([] as IntegrationInstanceDto[]))),
  });
  private readonly refused = computed(() => (this.platform.error() as { status?: number } | undefined)?.status === 403);
  protected readonly shown = computed(() => this.platform.hasValue() || (!!this.platform.error() && !this.refused()));
  protected readonly error = computed(() => (this.platform.error() && !this.refused() ? loadErrorText(this.platform.error()) : ''));

  private readonly listed = computed(() => (this.instances.value() ?? []).filter(i => i.state !== 'Disabled'));
  protected readonly head = computed(() => {
    const o = this.platform.value();
    if (!o) return null;
    const n = this.listed().length;
    const failing = this.listed().filter(i => i.state === 'Degraded' || i.state === 'Failed').length;
    const parts = [o.status === 'ok' ? '' : 'Platform degraded', failing ? `${failing} ${plural(failing, 'integration')} failing` : ''].filter(Boolean);
    if (parts.length) return { text: parts.join(' · '), level: (o.status === 'ok' ? 'warn' : 'bad') as PlatformLevel };
    return { text: n ? `Platform and ${n} ${plural(n, 'integration')} OK` : 'Platform OK', level: 'ok' as PlatformLevel };
  });
  protected readonly rows = computed<Row[]>(() => {
    const o = this.platform.value();
    if (!o) return [];
    const worker = (name: string) => o.workers.find(w => w.name === name);
    const passed = (name: string) => formatAgo(worker(name)?.lastPassEndedAt);
    const signals = o.ingestion?.signals ?? [];
    return [
      { key: 'ingestion', label: 'API and Collector', level: o.ingestion ? worst(signals.map(s => s.level)) : 'unknown',
        detail: o.ingestion ? `ingesting ${formatRate(signals.reduce((n, s) => n + (s.acceptedPerSecond ?? 0), 0))}` : 'no Collector figures' },
      { key: 'health', label: 'Health and rules engine', level: worst(['health', 'rules'].map(n => worker(n)?.level ?? 'unknown')), detail: `evaluated ${passed('health')}` },
      { key: 'discovery', label: 'Discovery', level: worker('discovery')?.level ?? 'unknown', detail: `last pass ${passed('discovery')}` },
      ...this.listed().map(i => ({
        key: `i:${i.id}`, label: i.name, level: INTEGRATION[i.state] ?? 'unknown',
        detail: `${i.state.toLowerCase()}${i.lastSuccessAt ? ` · synced ${formatAgo(i.lastSuccessAt)}` : ''}`,
      })),
    ];
  });
  protected dot(level: PlatformLevel) { return `jc-dot ${DOT[level]}`; }
}
