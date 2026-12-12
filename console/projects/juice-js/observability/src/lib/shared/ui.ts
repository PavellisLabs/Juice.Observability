import { JuiceOption, JuiceSelect, JuiceField } from '@juice-js/ui';
import { OBSERVABILITY_ICON_PROVIDERS } from './icons';
import { JuiceIcon } from '@juice-js/icons';
import {
  ChangeDetectionStrategy, Component, ElementRef, OnDestroy, afterRenderEffect, computed, effect, inject, input, signal, viewChild,
} from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { catchError, map, of, tap } from 'rxjs';
import type { ECharts, EChartsOption, SeriesOption } from 'echarts';
import { ApiService } from '../core/api.service';
import { ContextService, RANGES } from '../core/context.service';
import { BaselineBand, HealthState } from '../core/models';
import { formatTime, humanise, isIsoTimestamp } from './format';
import { JuiceBadge, JuiceButton, JuiceChartFrame, JuicePopover, JuiceTable, JuiceTableScroll, chartTheme } from '@juice-js/ui';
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
        @for (e of entries(); track e[0]) { <tr><th>@for (part of e[2]; track $index) {<span>{{ part }}</span><wbr>}</th><td>{{ e[1] }}</td></tr> }
      </tbody></table>
    }`,
})
export class KeyValueTable {
  readonly values = input<Record<string, string | null | undefined>>({});
  readonly empty = input('None');
  protected readonly entries = computed(() =>
    Object.entries(this.values()).filter((e): e is [string, string] => e[1] !== null && e[1] !== undefined && e[1] !== '')
      .sort((a, b) => a[0].localeCompare(b[0]))
      // A long key (http.response.status_code) breaks after its dots and underscores, not mid-word (#442).
      .map(e => [e[0], isIsoTimestamp(e[1]) ? formatTime(e[1], 'second') : e[1], e[0].split(/(?<=[._])/)] as const));
}

/**
 * The context bar on every page (Console requirements §13, §17): the page's title and actions, and its scope (environment
 * and time range). Going to an ID is the shell's go-to lookup (goToId).
 */
@Component({
  selector: 'jc-context-bar',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: OBSERVABILITY_ICON_PROVIDERS,
  imports: [JuiceOption, JuiceSelect, JuiceButton, JuiceIcon],
  template: `
    <div class="jc-context">
      <div class="jc-context-main"><ng-content /></div>
      <div class="jc-scope" role="group" aria-label="Scope of every page: environment and time range">
        <span class="jc-scope-item"><juice-icon name="layers" aria-hidden="true" />
          <juice-select label="Environment" data-testid="scope-environment" [value]="ctx.environment()" (valueChange)="ctx.set({ env: $any($event) || null })">
            <juice-option value="">All environments</juice-option>
            @for (e of environments(); track e.id) { <juice-option [value]="e.key">{{ e.key }}</juice-option> }
            @if (unknownEnvironment(); as unknown) { <juice-option [value]="unknown" data-testid="unknown-environment">{{ unknown }}{{ environmentsLoaded() ? ' (not in this list)' : '' }}</juice-option> }
          </juice-select></span>
        <span class="jc-scope-item"><juice-icon name="schedule" aria-hidden="true" />
          <juice-select label="Time range" data-testid="scope-range" [value]="ctx.range()" (valueChange)="ctx.set({ range: $any($event) })">
            @for (r of ranges; track r) { <juice-option [value]="r">{{ rangeText[r] ?? 'Last ' + r }}</juice-option> }
            @if (ctx.range() === 'custom') { <juice-option value="custom" disabled>Custom window</juice-option> }
          </juice-select></span>
        @if (changed()) {
          <button juiceButton variant="ghost" size="sm" type="button" data-testid="scope-reset" (click)="ctx.set({ env: null, range: null, from: null, to: null })"
            aria-label="Reset to all environments and the last hour">Reset</button>
        }
      </div>
    </div>`,
})
export class ContextBar {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  protected readonly ranges = Object.keys(RANGES);
  protected readonly rangeText: Record<string, string> = {
    '15m': 'Last 15 minutes', '1h': 'Last hour', '6h': 'Last 6 hours', '24h': 'Last 24 hours', '7d': 'Last 7 days',
  };
  /** Away from the default scope (every environment, the last hour): Reset shows. */
  protected readonly changed = computed(() => !!this.ctx.environment() || this.ctx.range() !== '1h');
  protected readonly environmentsLoaded = signal(false);
  protected readonly environments = toSignal(this.api.environments().pipe(map(p => p.items ?? []), tap(() => this.environmentsLoaded.set(true)), catchError(() => of([]))), { initialValue: [] });
  /** An environment named in the address that none of the data has (a typo, a retired one): the select shows it rather than nothing, so the empty page reads as "nothing there". */
  protected readonly unknownEnvironment = computed(() => {
    const env = this.ctx.environment();
    return env && !this.environments().some(e => e.key === env) ? env : null;
  });
}

/** The font the Console's text is set in at this element, for what draws its own text (a chart, the graph) to match it. */
export function consoleFont(el: Element): string {
  return getComputedStyle(el).fontFamily;
}

export interface ChartSeries { name: string; points: { at: string; value: number | null }[]; unit?: string; }
/** A change on a chart's time axis: its glyph names the kind (with the label beside it, never the shape alone). */
export interface ChartMarker { at: string; kind: string; label: string; }
/** A shaded stretch of the time axis, named on the chart and in its summary ("Before", "After"). */
export interface ChartSpan { from: string; to: string; label: string; }

/** One glyph per change kind (phase-2a-console-design §5): a second cue beside the label, never the only one. */
export const MARKER_GLYPHS: Record<string, string> = {
  Deployment: '◆', Version: '◆', Configuration: '●', Migration: '■', FeatureFlag: '▲', Infrastructure: '✚', DependencyUpgrade: '⬡',
};
export const markerGlyph = (kind: string) => MARKER_GLYPHS[kind] ?? '○';

/**
 * The API returns no point for a bucket without data; give each missing bucket a null so the chart shows a gap
 * instead of drawing a line across it (no data is not zero).
 */
/** A chart's band: the first baseline rule (by key) whose template watches its signal. */
export function bandFor(bands: readonly BaselineBand[] | null | undefined, template: string): BaselineBand | null {
  return (bands ?? []).filter(b => b.template === template).sort((a, b) => a.ruleKey.localeCompare(b.ruleKey))[0] ?? null;
}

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
  imports: [JuiceChartFrame, JuiceBadge, JuiceButton, JuiceTable, JuiceTableScroll, JuicePopover],
  template: `
    <juice-chart-frame [label]="title()" [state]="state()" [summary]="summary()">
      @if (bandNote(); as note) { <juice-badge juiceChartMeta tone="neutral" data-testid="chart-band-state">{{ note }}</juice-badge> }
      @if (band() || markers().length) {
        <button juiceButton juiceChartActions variant="ghost" size="sm" [attr.aria-expanded]="table()" (click)="table.set(!table())" data-testid="chart-table-toggle">
          {{ table() ? 'Hide table' : 'Show as table' }}</button>
      }
      <div class="jc-chart-wrap" [class.jc-chart-wrap--legend]="legend()">
        <div #host class="jc-chart"></div>
        <!-- The changes as buttons on the top edge: keyboard and screen readers reach them, each opens its changes, and hovering or focusing one thickens its line. -->
        @for (g of glyphs(); track g.at) {
          <button type="button" class="jc-chart-glyph" [style.left.px]="g.x" [juicePopover]="list" [attr.aria-label]="g.name"
            (mouseenter)="hovered.set(g.at)" (mouseleave)="hovered.set(null)" (focus)="hovered.set(g.at)" (blur)="hovered.set(null)" data-testid="chart-marker">
            <span aria-hidden="true">{{ g.glyph }}@if (g.changes.length > 1) {<span class="jc-chart-glyph-count">{{ g.changes.length }}</span>}</span></button>
          <ng-template #list>
            <ul class="jc-chart-glyph-list">@for (c of g.changes; track c.at + c.label) { <li>{{ time(c.at) }} · {{ kind(c.kind) }}: {{ c.label }}</li> }</ul>
          </ng-template>
        }
      </div>
    </juice-chart-frame>
    @if (table()) {
      <juice-table-scroll [label]="title() + ', as a table'" class="jc-chart-table">
        <table juiceTable data-testid="chart-table">
          <thead><tr><th scope="col">Time</th><th scope="col" juiceNum>{{ series()[0]?.name ?? 'Value' }}</th>@if (band()) { <th scope="col" juiceNum>Normal range</th> }<th scope="col">Change</th></tr></thead>
          <tbody>
            @for (r of rows(); track r.at) {
              <tr><td>{{ r.time }}</td><td juiceNum>{{ r.value }}</td>@if (band()) { <td juiceNum>{{ r.normal }}</td> }<td>{{ r.change }}</td></tr>
            }
          </tbody>
        </table>
      </juice-table-scroll>
    }
  `,
})
export class Chart implements OnDestroy {
  readonly title = input('');
  readonly series = input<ChartSeries[]>([]);
  readonly format = input<(v: number) => string>(v => String(Math.round(v * 100) / 100));
  /** The smallest step between y ticks: 1 for counts, so a small maximum doesn't draw 0.5 steps that a whole-number format repeats. */
  readonly minInterval = input<number | undefined>(undefined);
  /** Moments to mark with a vertical line. */
  readonly marks = input<string[]>([]);
  /** The normal range a baseline rule learned for this signal (W-53): drawn under the first series. */
  readonly band = input<BaselineBand | null>(null);
  /** Changes in the window, each a labelled line; ones too close to tell apart on the axis merge into a count. */
  readonly markers = input<ChartMarker[]>([]);
  /** A change to show thickened (its `at`), as when its row in a list outside the chart has the focus. */
  readonly highlight = input<string | null>(null);
  readonly spans = input<ChartSpan[]>([]);
  /** The marker button under the pointer or with the focus. */
  protected readonly hovered = signal<string | null>(null);
  /** The marker groups' buttons: where each sits on the axis, its glyph and its changes. */
  protected readonly glyphs = signal<{ at: string; x: number; glyph: string; name: string; changes: ChartMarker[] }[]>([]);
  protected readonly time = (at: string) => formatTime(at, 'minute');
  protected readonly kind = (kind: string) => humanise(kind);
  protected readonly table = signal(false);
  /** The figures are on their way: the frame keeps its height. */
  readonly loading = input(false);
  private readonly host = viewChild.required<ElementRef<HTMLDivElement>>('host');
  /** A legend shows for two or more series or a drawn (ready) band. */
  protected readonly legend = computed(() => this.series().length > 1 || this.band()?.state === 'Ready');
  protected readonly state = computed(() => this.loading() ? 'loading' : this.series().every(s => s.points.every(p => p.value === null)) ? 'empty' : 'ready');
  /** Each line's latest value, for screen readers, with the normal range and the changes when there are any. */
  protected readonly summary = computed(() => {
    const format = this.format();
    const lines = this.series().map(s => {
      const last = [...s.points].reverse().find(p => p.value !== null);
      return last ? `${s.name}: ${format(last.value!)} at the end of the window` : '';
    });
    const first = this.series()[0];
    const last = first ? [...first.points].reverse().find(p => p.value !== null) : undefined;
    const normal = last ? this.normalAt(last.at) : null;
    if (last && normal) {
      const side = last.value! > normal.upper ? 'above the normal range' : last.value! < normal.lower ? 'below the normal range' : 'within the normal range';
      lines.push(`normal ${format(normal.lower)} to ${format(normal.upper)}, ${side}`);
    }
    for (const s of this.spans()) lines.push(`${s.label} ${formatTime(s.from, 'minute')} to ${formatTime(s.to, 'minute')}`);
    if (this.markers().length) lines.push(`${this.markers().length} change${this.markers().length === 1 ? '' : 's'} in this window`);
    return lines.filter(Boolean).join('; ');
  });
  /** The band's state, when it isn't a drawn range. */
  protected readonly bandNote = computed(() => {
    const band = this.band();
    if (!band || band.state === 'Ready') return '';
    return band.state === 'Learning' ? `Learning · ${band.learnedDays} of ${band.minimumDays} days` : 'Not enough history';
  });
  /** The table view: the first series' points, the normal range at each, and the changes in its minute. */
  protected readonly rows = computed(() => {
    const format = this.format();
    return (this.series()[0]?.points ?? []).filter(p => p.value !== null).map(p => {
      const normal = this.normalAt(p.at);
      const minute = Math.floor(Date.parse(p.at) / 60_000);
      return {
        at: p.at, time: formatTime(p.at, 'minute'), value: format(p.value!),
        normal: normal ? `${format(normal.lower)} to ${format(normal.upper)}` : '—',
        change: this.markers().filter(m => Math.floor(Date.parse(m.at) / 60_000) === minute).map(m => m.label).join('; '),
      };
    });
  });
  private readonly theme = inject(ThemeService);
  /** The colours and font from CSS, read again only when the theme or accent changes: a hover repaint doesn't force 13 style reads. */
  private readonly look = computed(() => {
    this.theme.resolved();
    this.theme.accent();
    const host = this.host().nativeElement;
    return { theme: chartTheme(host), font: consoleFont(host) };
  });
  private chart?: ECharts;
  private observer?: ResizeObserver;
  private destroyed = false;

  constructor() {
    // ECharts loads once there is something to draw: a chart still loading its figures never fetches it.
    const ready = afterRenderEffect(() => {
      if (this.state() === 'loading') return;
      ready.destroy();
      void this.init();
    });
    // A theme or accent switch repaints: ECharts cannot read CSS, chartTheme() resolves the tokens for it.
    effect(() => { this.series(); this.marks(); this.band(); this.markers(); this.highlight(); this.spans(); this.hovered(); this.theme.resolved(); this.theme.accent(); this.render(); });
  }

  private async init() {
    // Only what a line chart needs: the full library is three times the size.
    const [echarts, charts, components, renderers] = await Promise.all([
      import('echarts/core'), import('echarts/charts'), import('echarts/components'), import('echarts/renderers')]);
    // The page may have gone while the library loaded.
    if (this.destroyed) return;
    echarts.use([charts.LineChart, charts.ScatterChart, components.GridComponent, components.TooltipComponent, components.LegendComponent,
      components.MarkLineComponent, components.MarkAreaComponent, renderers.SVGRenderer]);
    this.chart = echarts.init(this.host().nativeElement, undefined, { renderer: 'svg' });
    this.observer = new ResizeObserver(() => { this.chart?.resize(); this.render(); });
    this.observer.observe(this.host().nativeElement);
    this.render();
  }

  /**
   * A drawn band's points, never below 0: baselines learn rates, ratios and latencies, and a range whose lower edge reads -0.4 % would
   * claim a value that can't happen (the y axis then starts at 0 too, as it does for figures that never go negative).
   */
  private readonly normal = computed(() => {
    const band = this.band();
    if (!band || band.state !== 'Ready') return null;
    const floor = (v: number | null) => (v === null ? null : Math.max(0, v));
    return band.points.map(p => ({ at: p.at, lower: floor(p.lower), upper: floor(p.upper), centre: floor(p.centre) }));
  });

  /** The band's range at a moment: the 5-minute point it falls in. */
  private normalAt(at: string): { lower: number; upper: number } | null {
    const bucket = Math.floor(Date.parse(at) / 300_000);
    const p = this.normal()?.find(b => Math.floor(Date.parse(b.at) / 300_000) === bucket);
    return p && p.lower !== null && p.upper !== null ? { lower: p.lower, upper: p.upper } : null;
  }

  /** The band's series: the lower edge, the range stacked on it (filled), the centre dashed, and the first series' points outside it. */
  private bandSeries(theme: ReturnType<typeof chartTheme>): SeriesOption[] {
    const band = this.band(), points = this.normal();
    if (!band || !points) return [];
    const edge = { color: theme.bandEdge, width: 1 };
    const quiet = { silent: true, showSymbol: false, connectNulls: false, tooltip: { show: false } } as const;
    const zone = band.seasonality === 'weekly' ? ` (each hour of the week, ${band.timeZone})` : '';
    const outside = (above: boolean) => (this.series()[0]?.points ?? []).flatMap(p => {
      const normal = p.value === null ? null : this.normalAt(p.at);
      return normal && (above ? p.value! > normal.upper : p.value! < normal.lower) ? [[p.at, p.value]] : [];
    });
    const mark = (above: boolean) => ({
      name: above ? 'Above normal' : 'Below normal', type: 'scatter' as const, symbol: 'triangle', symbolRotate: above ? 0 : 180, symbolSize: 9,
      itemStyle: { color: theme.series[0], borderColor: theme.band, borderWidth: 1 }, data: outside(above), z: 5, tooltip: { show: false },
    });
    // One name for the edge, the range and its dashed centre: the legend lists the band once and shows or hides it whole.
    const name = `Normal range${zone}`;
    return [
      { ...quiet, name, type: 'line', stack: 'band', lineStyle: edge, data: points.map(p => [p.at, p.lower]) },
      { ...quiet, name, type: 'line', stack: 'band', lineStyle: edge, areaStyle: { color: theme.band, opacity: 1 },
        data: points.map(p => [p.at, p.lower === null || p.upper === null ? null : p.upper - p.lower]) },
      { ...quiet, name, type: 'line', lineStyle: { color: theme.reference, width: 1, type: 'dashed' }, data: points.map(p => [p.at, p.centre]) },
      mark(true), mark(false),
    ];
  }

  /** The change groups: markers closer than 12px on the axis merge into one, with a count. */
  private markerGroups(width: number): ChartMarker[][] {
    const all = [...this.markers()].sort((a, b) => Date.parse(a.at) - Date.parse(b.at));
    if (!all.length) return [];
    const times = this.series().flatMap(s => s.points.map(p => Date.parse(p.at)));
    const span = times.length ? Math.max(...times) - Math.min(...times) : 0;
    // 12px of the plot (its width less the grid's 72px of margins), in time; with no layout to measure, nothing merges.
    const plot = width - 72;
    const near = span > 0 && plot > 0 ? span * 12 / plot : 0;
    const groups: ChartMarker[][] = [];
    for (const m of all) {
      const last = groups.at(-1);
      if (last && Date.parse(m.at) - Date.parse(last[0].at) <= near) last.push(m);
      else groups.push([m]);
    }
    return groups;
  }

  private render() {
    if (!this.chart) return;
    const format = this.format();
    const host = this.host().nativeElement;
    const { theme, font } = this.look();
    const band = this.bandSeries(theme);
    const groups = this.markerGroups(host.clientWidth);
    const lit = this.hovered() ?? this.highlight();
    const changes = groups.map(g => ({
      xAxis: g[0].at, label: { show: false },
      lineStyle: { color: theme.marker, type: 'solid' as const, width: g.some(m => m.at === lit) ? 2 : 1 },
    }));
    const lines = [
      ...this.marks().map(at => ({ xAxis: at, lineStyle: { color: theme.text, type: 'dashed' as const }, label: { show: false } })),
      ...changes,
    ];
    const option: EChartsOption = {
      animation: false,
      textStyle: { fontFamily: font },
      color: theme.series,
      // A legend (about 24px at the top) gets room above the top tick label, which hangs half its height over the gridline; the change
      // markers then sit in a 24px row under it, clear of both (#441, #464).
      grid: { left: 56, right: 16, top: this.legend() ? (changes.length ? 48 : 34) : changes.length ? 28 : 16, bottom: 28 },
      tooltip: { trigger: 'axis', valueFormatter: v => (typeof v === 'number' ? format(v) : '—') },
      legend: this.legend()
        ? { top: 0, textStyle: { color: theme.text }, data: [...this.series().map(s => s.name), ...(band.length ? [band[0].name as string] : [])] }
        : undefined,
      xAxis: { type: 'time', axisLabel: { color: theme.text, hideOverlap: true }, axisLine: { lineStyle: { color: theme.grid } } },
      yAxis: { type: 'value', minInterval: this.minInterval(), axisLabel: { color: theme.text, formatter: (v: number) => format(v) },
        splitLine: { lineStyle: { color: theme.grid } } },
      series: this.series().map((s, i) => ({
        name: s.name, type: 'line', showSymbol: false, connectNulls: false,
        data: s.points.map(p => [p.at, p.value]),
        ...(i === 0 && lines.length ? { markLine: { silent: true, symbol: 'none', data: lines } } : {}),
        ...(i === 0 && this.spans().length ? { markArea: { silent: true, itemStyle: { color: theme.grid, opacity: 0.35 },
          label: { color: theme.text, position: 'insideTop' as const }, data: this.spans().map(p => [{ name: p.label, xAxis: p.from }, { xAxis: p.to }]) } } : {}),
      })),
    };
    (option.series as unknown[]).unshift(...band);
    this.chart.setOption(option, true);
    const chart = this.chart;
    this.glyphs.set(groups.map(g => {
      const mixed = new Set(g.map(m => m.kind)).size > 1;
      return {
        at: g[0].at, x: Number(chart.convertToPixel?.({ xAxisIndex: 0 }, Date.parse(g[0].at)) ?? 0), glyph: mixed ? '○' : markerGlyph(g[0].kind), changes: g,
        name: g.length > 1 ? `${g.length} changes at ${formatTime(g[0].at, 'minute')}` : `${humanise(g[0].kind)} at ${formatTime(g[0].at, 'minute')}: ${g[0].label}`,
      };
    }));
  }

  ngOnDestroy() {
    this.destroyed = true;
    this.observer?.disconnect();
    this.chart?.dispose();
  }
}
