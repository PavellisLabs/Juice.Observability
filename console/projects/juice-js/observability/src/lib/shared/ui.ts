import { ObservabilityLinks } from '../core/options';
import { JuiceOption, JuiceSelect, JuiceField } from '@juice-js/ui';
import { OBSERVABILITY_ICON_PROVIDERS } from './icons';
import { JuiceIcon } from '@juice-js/icons';
import {
  ChangeDetectionStrategy, Component, ElementRef, OnDestroy, afterRenderEffect, computed, effect, inject, input, signal, viewChild,
} from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { catchError, map, of, tap } from 'rxjs';
import type { ECharts, EChartsOption } from 'echarts';
import { ApiService } from '../core/api.service';
import { ContextService, RANGES } from '../core/context.service';
import { HealthState } from '../core/models';
import { formatTime, isIsoTimestamp } from './format';
import { JuiceChartFrame, chartTheme } from '@juice-js/ui';
import { ThemeService } from '@juice-js/ui/theme';

/** A health state, with "no data" for a missing one (Console requirements §10: missing data is not zero). */
@Component({
  selector: 'jc-health',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<span class="jc-badge" [class]="'jc-health-' + (state() ?? 'none').toLowerCase()"
    [attr.title]="stale() ? 'Evaluation has stopped: this state may be out of date' : null">
    {{ state() ?? 'No data' }}@if (stale()) {<span class="jc-stale"> · stale</span>}</span>`,
})
export class HealthBadge {
  readonly state = input<HealthState | null | undefined>();
  readonly stale = input(false);
}

/** Observed or inferred dependency evidence (Console requirements §9): inferred is never shown as confirmed. */
@Component({
  selector: 'jc-confidence',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<span class="jc-badge" [class.jc-observed]="observed()" [class.jc-inferred]="inferred()" [class.jc-declared]="declared()"
    [attr.title]="observed() ? 'Seen in traces: a call from one service to the other'
      : declared() ? 'Declared by an integration: reported by a plugin, not seen in traces' : 'Inferred from span attributes, not a confirmed call'">
    {{ observed() ? 'observed' : declared() ? 'declared' : 'inferred' }}</span>`,
})
export class ConfidenceBadge {
  readonly confidence = input.required<string>();
  protected readonly observed = computed(() => this.confidence().toLowerCase() === 'observed');
  protected readonly declared = computed(() => this.confidence().toLowerCase() === 'declared');
  protected readonly inferred = computed(() => !this.observed() && !this.declared());
}

/** Attributes as a key/value table, sorted, values wrapped. A value that is a whole ISO 8601 timestamp shows as a time with its zone. */
@Component({
  selector: 'jc-kv',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (entries().length === 0) { <p class="jc-muted">{{ empty() }}</p> }
    @else {
      <table class="jc-kv"><tbody>
        @for (e of entries(); track e[0]) { <tr><th>{{ e[0] }}</th><td>{{ e[1] }}</td></tr> }
      </tbody></table>
    }`,
})
export class KeyValueTable {
  readonly values = input<Record<string, string | null | undefined>>({});
  readonly empty = input('None');
  protected readonly entries = computed(() =>
    Object.entries(this.values()).filter((e): e is [string, string] => e[1] !== null && e[1] !== undefined && e[1] !== '')
      .sort((a, b) => a[0].localeCompare(b[0]))
      .map((e): [string, string] => [e[0], isIsoTimestamp(e[1]) ? formatTime(e[1], 'second') : e[1]]));
}

/**
 * The context bar on every page (Console requirements §13, §17): environment, time range, and a global lookup for a
 * trace id, a span id or a service name.
 */
@Component({
  selector: 'jc-context-bar',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: OBSERVABILITY_ICON_PROVIDERS,
  imports: [JuiceOption, JuiceSelect, JuiceField, JuiceIcon, FormsModule],
  template: `
    <div class="jc-context">
      <ng-content />
      <span class="jc-spacer"></span>
      <juice-field class="jc-field-sm" label="Environment">
        
        <juice-select [value]="ctx.environment()" (valueChange)="ctx.set({ env: $any($event) || null })">
          <juice-option value="">All</juice-option>
          @for (e of environments(); track e.id) { <juice-option [value]="e.key">{{ e.key }}</juice-option> }
          @if (unknownEnvironment(); as unknown) { <juice-option [value]="unknown" data-testid="unknown-environment">{{ unknown }}{{ environmentsLoaded() ? ' (not in this list)' : '' }}</juice-option> }
        </juice-select>
      </juice-field>
      <juice-field class="jc-field-sm" label="Time range">
        
        <juice-select [value]="ctx.range()" (valueChange)="ctx.set({ range: $any($event) })">
          @for (r of ranges; track r) { <juice-option [value]="r">Last {{ r }}</juice-option> }
          @if (ctx.range() === 'custom') { <juice-option value="custom" disabled>Custom window</juice-option> }
        </juice-select>
      </juice-field>
      <form class="jc-lookup" (ngSubmit)="lookup()">
        <juice-icon name="search" />
        <input name="q" [(ngModel)]="query" placeholder="Trace ID, span ID or service" aria-label="Go to trace, span or service">
      </form>
    </div>
    @if (message()) { <p class="jc-muted jc-lookup-message">{{ message() }}</p> }`,
})
export class ContextBar {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly links = inject(ObservabilityLinks);
  protected readonly ranges = Object.keys(RANGES);
  protected readonly environmentsLoaded = signal(false);
  protected readonly environments = toSignal(this.api.environments().pipe(map(p => p.items ?? []), tap(() => this.environmentsLoaded.set(true)), catchError(() => of([]))), { initialValue: [] });
  /** An environment named in the address that none of the data has (a typo, a retired one): the select shows it rather than nothing, so the empty page reads as "nothing there". */
  protected readonly unknownEnvironment = computed(() => {
    const env = this.ctx.environment();
    return env && !this.environments().some(e => e.key === env) ? env : null;
  });
  protected query = '';
  protected readonly message = signal('');

  lookup() {
    const q = this.query.trim();
    if (!q) return;
    this.message.set('Searching…');
    this.api.search(q).subscribe({
      next: page => {
        const hit = page.items[0];
        if (!hit) { this.message.set(`Nothing found for "${q}".`); return; }
        this.message.set(page.items.length > 1 ? `${page.items.length} matches; showing the first.` : '');
        const extra = hit.kind === 'span' ? { span: hit.id } : {};
        void (hit.kind === 'service'
          ? this.router.navigate(this.links.to('services', hit.id), { queryParams: this.ctx.keep() })
          : this.router.navigate(this.links.to('traces', hit.traceId), { queryParams: this.ctx.keep(extra) }));
      },
      error: () => this.message.set('Search failed.'),
    });
  }
}

/** The font the Console's text is set in at this element, for what draws its own text (a chart, the graph) to match it. */
export function consoleFont(el: Element): string {
  return getComputedStyle(el).fontFamily;
}

export interface ChartSeries { name: string; points: { at: string; value: number | null }[]; unit?: string; }

/**
 * The API returns no point for a bucket without data; give each missing bucket a null so the chart shows a gap
 * instead of drawing a line across it (no data is not zero).
 */
export function withGaps(points: { at: string; value: number | null }[], from: string, to: string, stepSeconds: number) {
  const step = stepSeconds * 1000;
  const byTime = new Map(points.map(p => [new Date(p.at).getTime(), p.value]));
  const out: { at: string; value: number | null }[] = [];
  for (let t = Math.floor(new Date(from).getTime() / step) * step; t < new Date(to).getTime(); t += step) {
    out.push({ at: new Date(t).toISOString(), value: byTime.get(t) ?? null });
  }
  return out;
}

/**
 * A time series chart (Apache ECharts, loaded on first use) in a juice-chart-frame: caption, fixed height, loading and empty
 * states, and a summary for screen readers. A missing bucket is a gap in the line, never zero.
 */
@Component({
  selector: 'jc-chart',
  host: { '[attr.title]': 'null' },   // see PageHeader: the title is drawn by the component, not a native tooltip
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceChartFrame],
  template: `<juice-chart-frame [label]="title()" [state]="state()" [summary]="summary()"><div #host class="jc-chart"></div></juice-chart-frame>`,
})
export class Chart implements OnDestroy {
  readonly title = input('');
  readonly series = input<ChartSeries[]>([]);
  readonly format = input<(v: number) => string>(v => String(Math.round(v * 100) / 100));
  /** Moments to mark with a vertical line. */
  readonly marks = input<string[]>([]);
  /** The figures are on their way: the frame keeps its height. */
  readonly loading = input(false);
  private readonly host = viewChild.required<ElementRef<HTMLDivElement>>('host');
  protected readonly state = computed(() => this.loading() ? 'loading' : this.series().every(s => s.points.every(p => p.value === null)) ? 'empty' : 'ready');
  /** Each line's latest value, for screen readers. */
  protected readonly summary = computed(() => this.series().map(s => {
    const last = [...s.points].reverse().find(p => p.value !== null);
    return last ? `${s.name}: ${this.format()(last.value!)} at the end of the window` : '';
  }).filter(Boolean).join('; '));
  private readonly theme = inject(ThemeService);
  private chart?: ECharts;
  private observer?: ResizeObserver;

  constructor() {
    // ECharts loads once there is something to draw: a chart still loading its figures never fetches it.
    const ready = afterRenderEffect(() => {
      if (this.state() === 'loading') return;
      ready.destroy();
      void this.init();
    });
    // A theme or accent switch repaints: ECharts cannot read CSS, chartTheme() resolves the tokens for it.
    effect(() => { this.series(); this.marks(); this.theme.resolved(); this.theme.accent(); this.render(); });
  }

  private async init() {
    // Only what a line chart needs: the full library is three times the size.
    const [echarts, charts, components, renderers] = await Promise.all([
      import('echarts/core'), import('echarts/charts'), import('echarts/components'), import('echarts/renderers')]);
    echarts.use([charts.LineChart, components.GridComponent, components.TooltipComponent, components.LegendComponent, components.MarkLineComponent, renderers.SVGRenderer]);
    this.chart = echarts.init(this.host().nativeElement, undefined, { renderer: 'svg' });
    this.observer = new ResizeObserver(() => this.chart?.resize());
    this.observer.observe(this.host().nativeElement);
    this.render();
  }

  private render() {
    if (!this.chart) return;
    const format = this.format();
    const host = this.host().nativeElement;
    const theme = chartTheme(host);
    const option: EChartsOption = {
      animation: false,
      textStyle: { fontFamily: consoleFont(host) },
      color: theme.series,
      grid: { left: 56, right: 16, top: 16, bottom: 28 },
      tooltip: { trigger: 'axis', valueFormatter: v => (typeof v === 'number' ? format(v) : '—') },
      legend: this.series().length > 1 ? { top: 0, textStyle: { color: theme.text } } : undefined,
      xAxis: { type: 'time', axisLabel: { color: theme.text, hideOverlap: true }, axisLine: { lineStyle: { color: theme.grid } } },
      yAxis: { type: 'value', axisLabel: { color: theme.text, formatter: (v: number) => format(v) },
        splitLine: { lineStyle: { color: theme.grid } } },
      series: this.series().map((s, i) => ({
        name: s.name, type: 'line', showSymbol: false, connectNulls: false,
        data: s.points.map(p => [p.at, p.value]),
        ...(i === 0 && this.marks().length ? { markLine: {
          silent: true, symbol: 'none', label: { show: false }, lineStyle: { color: theme.text, type: 'dashed' as const },
          data: this.marks().map(at => ({ xAxis: at })),
        } } : {}),
      })),
    };
    this.chart.setOption(option, true);
  }

  ngOnDestroy() {
    this.observer?.disconnect();
    this.chart?.dispose();
  }
}
