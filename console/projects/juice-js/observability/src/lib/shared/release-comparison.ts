import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output } from '@angular/core';
import { RouterLink } from '@angular/router';
import { map } from 'rxjs';
import { JuiceBadge, JuiceCard, JuiceDelta, JuiceSegment, JuiceSegmented, JuiceTable, JuiceTableScroll, JuiceVisuallyHidden, JuiceProgress } from '@juice-js/ui';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { ComparisonMeasure, ComparisonRow, ComparisonWindow, Release, ReleaseComparison } from '../core/models';
import { LinkPipe } from '../core/options';
import { formatTime, formatValue } from './format';
import { LoadError } from './load-error';
import { apiResource } from './resource';
import { loadErrorText } from './telemetry';
import { Chart, ChartSpan, bandFor, withGaps } from './ui';

export const COMPARISON_WINDOWS: ComparisonWindow[] = ['15m', '30m', '1h', '6h'];
const SIGNALS: Record<ComparisonRow['signal'], { name: string; worseUp: boolean; template: string | null; counts: string }> = {
  errorRate: { name: 'Error rate', worseUp: true, template: 'ErrorRate', counts: 'requests' },
  latencyP95: { name: 'p95 latency', worseUp: true, template: 'LatencyP95', counts: 'requests' },
  // ThroughputAbsent learns a count per 5-minute window, not requests per minute: no normal range for this row.
  throughput: { name: 'Throughput', worseUp: false, template: null, counts: 'minutes with data' },
};
/** States that no longer change: no polling. */
const SETTLED = new Set<ReleaseComparison['state']>(['closed', 'rolled-back', 'superseded']);
const DAY = 86_400_000;
/** A release still short of half its instances 24 hours after it started: it won't compare, so there is nothing to poll for. */
export const stalledOut = (state: string | undefined, startedAt: string) => state === 'stalled' && Date.now() - Date.parse(startedAt) >= DAY;

const minute = (at: string) => formatTime(at, 'minute');
const value = (v: number, unit: ComparisonRow['unit']) => (unit === '{request}/min' ? `${formatValue(v, 'count')} requests/min` : formatValue(v, unit));
const median = (xs: number[]) => { const s = [...xs].sort((a, b) => a - b); const m = s.length >> 1; return s.length % 2 ? s[m] : (s[m - 1] + s[m]) / 2; };

/**
 * A release's before/after comparison (phase-2b-console-before-after §1–6, §11): the service's and its direct dependencies' error rate, p95 and
 * throughput in equal windows around the release, the normal range where a baseline rule learned one, and charts with both windows shaded.
 * It measures what changed at the same time; no string here says why (§5, held by `release-comparison.spec.ts`).
 */
@Component({
  selector: 'jc-release-comparison',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceBadge, JuiceCard, JuiceDelta, JuiceSegment, JuiceSegmented, JuiceTable, JuiceTableScroll, JuiceVisuallyHidden, RouterLink, LinkPipe, LoadError, Chart, JuiceProgress],
  template: `
    <section juiceCard class="jc-card" data-testid="release-comparison" aria-labelledby="jc-comparison-title" [attr.aria-describedby]="c() ? 'jc-comparison-summary' : null">
      <div class="jc-comparison-head">
        <h2 id="jc-comparison-title">Before and after</h2>
        <juice-segmented [value]="window()" (valueChange)="windowChange.emit($any($event))" aria-label="Window" data-testid="comparison-window">
          @for (w of windows; track w) { <button juiceSegment [value]="w">{{ w }}</button> }
        </juice-segmented>
      </div>
      <p class="jc-muted jc-small">Measured around the release. These numbers show what changed at the same time, not why.</p>
      <!-- Outside the @if, so a new window's spans are announced rather than replaced unread. -->
      <p juiceVisuallyHidden aria-live="polite" data-testid="comparison-live">{{ caption() }}</p>
      @if (comparison.isLoading() && !c()) { <juice-progress class="jc-loading-bar" label="Loading the comparison" /> }
      @if (comparison.error()) { <jc-load-error what="the comparison" [detail]="error()" (retry)="comparison.reload()" /> }
      @if (c(); as c) {
        @if (notice(); as n) { <p data-testid="comparison-notice" role="status">{{ n }}</p> }
        @for (o of c.overlaps; track o.releaseId + o.window) {
          <p class="jc-small" data-testid="comparison-overlap">The {{ o.window }}-window includes release
            <a [routerLink]="['releases', o.releaseId] | jcLink" [queryParams]="ctx.keep()">{{ o.toVersion }}</a>
            ({{ o.completedAt ? 'rolled out ' + minute(o.startedAt) + '–' + minute(o.completedAt) : 'rolling since ' + minute(o.startedAt) }}).</p>
        }
        <p juiceVisuallyHidden id="jc-comparison-summary">{{ spoken() }}</p>
        <juice-table-scroll [label]="'Before and after ' + release().toVersion">
          <table juiceTable class="jc-comparison" data-testid="comparison-table">
            <caption>{{ caption() }}</caption>
            <thead><tr><th scope="col">Signal</th><th scope="col">Before</th><th scope="col">After</th><th scope="col">Change</th><th scope="col">Normal range</th><th scope="col">Samples</th></tr></thead>
            @for (g of groups(); track g.name) {
              <tbody>
                <tr><th scope="rowgroup" colspan="6">{{ g.name }}</th></tr>
                @for (r of g.rows; track r.signal) {
                  <tr [attr.data-testid]="'comparison-row-' + r.subject.kind + '-' + r.signal">
                    <th scope="row" data-label="Signal">{{ signalName(r) }}</th>
                    <td data-label="Before">@if (r.before; as m) { {{ show(m, r) }} <a class="jc-small" [routerLink]="spansLink() | jcLink" [queryParams]="spansQuery(r, m)" [attr.aria-label]="spansName(r, m, 'before')">Spans</a> } @else { No telemetry }</td>
                    <td data-label="After">@if (!c.after) { — } @else if (r.after; as m) { {{ show(m, r) }} <a class="jc-small" [routerLink]="spansLink() | jcLink" [queryParams]="spansQuery(r, m)" [attr.aria-label]="spansName(r, m, 'after')">Spans</a> } @else { No telemetry }</td>
                    <td data-label="Change">
                      @switch (change(r)) {
                        @case ('delta') { <juice-delta [from]="r.before!.value" [to]="r.after!.value" [format]="formatOf(r)" [tone]="tone(r)" [label]="signalName(r)" /> }
                        @case ('pending') { {{ pending() }} }
                        @case ('insufficient') { {{ shortOf(r) }} }
                        @case ('none') { — }
                      }
                    </td>
                    <td data-label="Normal range">@if (normal(r); as n) { {{ n.range }} <juice-badge [tone]="n.tone">{{ n.label }}</juice-badge> } @else { — }</td>
                    <td data-label="Samples" class="jc-small" [attr.data-testid]="'comparison-samples-' + r.subject.kind + '-' + r.signal">
                      <span aria-hidden="true">{{ r.before ? r.before.samples : '—' }} · {{ r.after ? r.after.samples : '—' }}</span>
                      <span juiceVisuallyHidden>{{ r.before ? r.before.samples + ' before' : 'none before' }}, {{ r.after ? r.after.samples + ' after' : 'none after' }}</span>
                    </td>
                  </tr>
                }
              </tbody>
            }
          </table>
        </juice-table-scroll>
        @if (c.dependenciesTruncated) { <p class="jc-small jc-muted" data-testid="comparison-truncated">Showing the 25 dependencies seen most recently. {{ serviceName() }} calls more than 25.</p> }
        @else if (!hasDependencies()) { <p class="jc-small jc-muted">No dependency calls seen in these windows.</p> }
        <div class="jc-comparison-charts">
          @for (ch of charts(); track ch.title) {
            <jc-chart [title]="ch.title" [series]="[{ name: ch.title, points: ch.points }]" [format]="ch.format" [band]="ch.band" [loading]="stats.isLoading()" [spans]="spans()" />
          }
        </div>
      }
    </section>
  `,
})
export class ReleaseComparisonSection {
  readonly release = input.required<Release>();
  readonly window = input<ComparisonWindow>('30m');
  readonly windowChange = output<ComparisonWindow>();
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  protected readonly windows = COMPARISON_WINDOWS;
  protected readonly minute = minute;

  // The release is read again every 30 s while it rolls, a new object each time: the reads below key on its values, so an unchanged one fetches nothing.
  private readonly releaseId = computed(() => this.release().id);
  private readonly serviceId = computed(() => this.release().serviceId);
  private readonly environment = computed(() => this.release().environment);
  private readonly startedAt = computed(() => this.release().startedAt);

  protected readonly comparison = apiResource({
    params: () => ({ id: this.releaseId(), window: this.window() }),
    stream: ({ params }) => this.api.releaseComparison(params.id, params.window),
  });
  protected readonly c = computed(() => this.comparison.value());
  private readonly from = computed(() => this.c()?.before.from);
  /** The charts' end: the after-window's once closed, else now, taken again with each read of the comparison. */
  private readonly to = computed(() => { const c = this.c(); return c?.state === 'closed' && c.after ? c.after.to : new Date().toISOString(); });
  /** The normal ranges over the charts' time, for the service's rows and charts. */
  private readonly bands = apiResource({
    params: () => (this.from() ? { serviceId: this.serviceId(), environment: this.environment(), from: this.from()!, to: this.to() } : undefined),
    stream: ({ params }) => this.api.baselines(params).pipe(map(r => r.items)),
  });
  /** The service's stats from the before-window's start to the charts' end. */
  protected readonly stats = apiResource({
    params: () => (this.from() ? { serviceId: this.serviceId(), environment: this.environment(), from: this.from()!, to: this.to() } : undefined),
    stream: ({ params }) => this.api.serviceStats(params).pipe(map(s => ({ ...s, ...params }))),
  });
  protected readonly charts = computed(() => {
    const s = this.stats.value(), bands = this.bands.value();
    const pick = (field: 'errorRate' | 'p95Ms' | 'requestsPerSecond', scale = 1) =>
      (s ? withGaps(s.points.map(p => ({ at: p.at, value: p[field] === null ? null : p[field] * scale })), s.from, s.to, s.stepSeconds) : []);
    return [
      { title: 'Error rate', points: pick('errorRate'), format: (v: number) => value(v, 'ratio'), band: bandFor(bands, 'ErrorRate') },
      { title: 'p95 latency', points: pick('p95Ms'), format: (v: number) => value(v, 'ms'), band: bandFor(bands, 'LatencyP95') },
      { title: 'Throughput', points: pick('requestsPerSecond', 60), format: (v: number) => value(v, '{request}/min'), band: null },
    ];
  });
  /** The release that replaced this one, for "Replaced by 1.6.0". */
  private readonly next = apiResource({
    params: () => (this.c()?.state === 'superseded' ? { serviceId: this.serviceId(), environment: this.environment(), startedAt: this.startedAt() } : undefined),
    stream: ({ params: r }) => this.api.releases({ serviceId: r.serviceId, environment: r.environment, from: r.startedAt, to: new Date().toISOString() })
      .pipe(map(page => page.items.filter(x => x.startedAt > r.startedAt).sort((a, b) => a.startedAt.localeCompare(b.startedAt))[0] ?? null)),
  });

  constructor() {
    effect(onCleanup => {
      const state = this.c()?.state;
      if (!state || SETTLED.has(state) || stalledOut(state, this.startedAt())) return;
      const timer = setTimeout(() => this.comparison.reload(), 30_000);
      onCleanup(() => clearTimeout(timer));
    });
  }

  protected readonly notice = computed(() => {
    const c = this.c(), r = this.release();
    if (!c) return null;
    const half = `before half the instances ran ${r.toVersion}, so there is no after-window.`;
    switch (c.state) {
      case 'waiting-half': return `Comparison starts when half the instances run ${r.toVersion} (now ${r.instancesOnNew} of ${r.instancesTotal}).`;
      case 'rolled-back': return `Rolled back to ${r.fromVersion ?? 'the earlier version'} ${half}`;
      case 'superseded': return `Replaced by ${this.next.value()?.toVersion ?? 'a later version'} ${half}`;
      case 'stalled':
        if (r.instancesOnNew === 0) return `No instance has reported version ${r.toVersion} since this release started, so there is no after-window. `
          + `The comparison matches the release's version with the service.version the app reports.`;
        return stalledOut(c.state, r.startedAt)
          ? `Half the instances did not run ${r.toVersion} within 24 hours of the release, so there is no after-window.`
          : `The rollout stopped at ${r.instancesOnNew} of ${r.instancesTotal} instances on ${r.toVersion}. The comparison starts when half run it.`;
      default: return null;
    }
  });
  /** The after-window "to now" only while it runs; in the late-data grace after its end it reads as the span it is. */
  protected readonly caption = computed(() => {
    const c = this.c(), r = this.release();
    if (!c) return '';
    const before = `Before: ${minute(c.before.from)}–${minute(c.before.to)}`;
    if (!c.after) return before;
    const scope = c.afterScope === 'new-version' ? `instances on ${r.toVersion} only` : 'all instances (the app reports no version)';
    const running = c.state === 'open' && Date.now() < Date.parse(c.after.to);
    const after = running ? `${minute(c.after.from)} to now, until ${minute(c.after.to)}` : `${minute(c.after.from)}–${minute(c.after.to)}`;
    return `${before} · After: ${after}, ${scope}`;
  });
  /** "After-window ends at 15:10", then "Final at 15:15, …" during the late-data grace. */
  protected readonly pending = computed(() => {
    const c = this.c()!;
    if (!c.after) return '—';
    return Date.now() < Date.parse(c.after.to) || !c.finalAt ? `After-window ends at ${minute(c.after.to)}` : `Final at ${minute(c.finalAt)}, while late telemetry arrives`;
  });
  protected readonly serviceRows = computed(() => (this.c()?.rows ?? []).filter(r => r.subject.kind === 'service'));
  protected readonly serviceName = computed(() => this.serviceRows()[0]?.subject.name ?? 'The service');
  protected readonly hasDependencies = computed(() => (this.c()?.rows ?? []).some(r => r.subject.kind === 'dependency'));
  protected readonly groups = computed(() => {
    const deps = new Map<string, ComparisonRow[]>();
    for (const r of (this.c()?.rows ?? []).filter(r => r.subject.kind === 'dependency')) deps.set(r.subject.name, [...(deps.get(r.subject.name) ?? []), r]);
    return [{ name: this.serviceName(), rows: this.serviceRows() }, ...[...deps].map(([name, rows]) => ({ name: `Calls to ${name}`, rows }))];
  });
  protected readonly spans = computed<ChartSpan[]>(() => {
    const c = this.c();
    return c ? [{ ...c.before, label: 'Before' }, ...(c.after ? [{ ...c.after, label: 'After' }] : [])] : [];
  });
  /** One sentence per service signal, for screen readers (§5): words only. */
  protected readonly spoken = computed(() => {
    const c = this.c()!, r = this.release();
    const minutes = { '15m': '15-minute', '30m': '30-minute', '1h': '1-hour', '6h': '6-hour' }[c.window];
    const lines = this.serviceRows().map(row => {
      const n = this.normal(row);
      const values = row.before && row.after && c.after ? `${this.show(row.before, row)} then ${this.show(row.after, row)}` : row.before ? `${this.show(row.before, row)} before` : 'no telemetry';
      return `${this.signalName(row)} ${values}${n && !n.learning ? `, ${n.said}` : ''}.${n?.learning ? ` ${n.said}` : ''}`;
    });
    const ends = c.state === 'open' && c.after ? `The after-window ends at ${minute(c.after.to)}.` : '';
    return [`Before and after ${r.toVersion}, ${minutes} windows.`, this.notice() ?? '', ends, ...lines].filter(Boolean).join(' ');
  });

  protected signalName(r: ComparisonRow) { return SIGNALS[r.signal].name; }
  protected show(m: ComparisonMeasure, r: ComparisonRow) { return value(m.value, r.unit); }
  protected formatOf(r: ComparisonRow) { return r.unit === 'ratio' ? 'percent' : (v: number) => value(v, r.unit); }
  /** Warn only in the signal's worse direction; never by size. */
  protected tone(r: ComparisonRow) { const up = r.after!.value > r.before!.value; return up === SIGNALS[r.signal].worseUp && r.after!.value !== r.before!.value ? 'warn' : 'neutral'; }
  protected change(r: ComparisonRow): 'delta' | 'pending' | 'insufficient' | 'none' {
    const c = this.c()!;
    if (!c.after) return 'none';
    return r.state === 'ready' ? 'delta' : r.state === 'pending' ? 'pending' : r.state === 'insufficient' ? 'insufficient' : 'none';
  }
  /** "Not enough data (120 of 500 requests)": the window furthest from its minimum. */
  protected shortOf(r: ComparisonRow) {
    const have = Math.min(r.before?.samples ?? 0, r.after?.samples ?? 0);
    return `Not enough data (${have} of ${r.minimumSamples} ${SIGNALS[r.signal].counts})`;
  }
  /** The service row's normal range over the after-window: `label` for the badge, `said` in words for the summary. */
  protected normal(r: ComparisonRow): { range: string; label: string; said: string; learning: boolean; tone: 'warn' | 'neutral' } | null {
    const template = SIGNALS[r.signal].template;
    const band = r.subject.kind === 'service' && template ? bandFor(this.bands.value(), template) : null;
    if (!band) return null;
    if (band.state === 'Learning') {
      const days = `${band.learnedDays} of ${band.minimumDays} days`;
      return { range: '', label: `learning (${days})`, said: `Its normal range is still learning (${days}).`, learning: true, tone: 'neutral' };
    }
    const after = this.c()?.after;
    const points = after && r.after ? band.points.filter(p => p.lower !== null && p.upper !== null && p.at >= after.from && p.at < after.to) : [];
    if (!points.length) return null;
    const [lower, upper] = [median(points.map(p => p.lower!)), median(points.map(p => p.upper!))];
    const side = r.after!.value > upper ? 'above' : r.after!.value < lower ? 'below' : 'inside';
    const worse = side !== 'inside' && (side === 'above') === SIGNALS[r.signal].worseUp;
    return { range: `${value(lower, r.unit)}–${value(upper, r.unit)}`, label: side === 'inside' ? 'inside' : `${side === 'above' ? '▲' : '▼'} ${side}`,
      said: `${side} its normal range`, learning: false, tone: worse ? 'warn' : 'neutral' };
  }
  /** The spans behind a value: the service's traces, or its dependencies, over the measure's own window. */
  protected spansLink(): string[] { return ['services', this.serviceId()]; }
  protected spansQuery(r: ComparisonRow, m: ComparisonMeasure) {
    const [, , from, to] = m.ref.id.split('|');
    return this.ctx.keep({ env: this.environment(), tab: r.subject.kind === 'service' ? 'traces' : 'dependencies', range: null, from, to });
  }
  protected spansName(r: ComparisonRow, m: ComparisonMeasure, side: 'before' | 'after') {
    const [, , from, to] = m.ref.id.split('|');
    return `Spans for ${this.signalName(r).toLowerCase()} ${side} ${this.release().toVersion}, ${minute(from)}–${minute(to)}`;
  }
  protected error() { return loadErrorText(this.comparison.error()); }
}
