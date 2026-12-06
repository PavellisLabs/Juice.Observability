import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { JuiceCard } from '@juice-js/ui';
import { forkJoin, map } from 'rxjs';
import { ApiService } from '../core/api.service';
import { Alert } from '../core/models';
import { formatTime, humanise } from './format';
import { apiResource } from './resource';
import { Chart, ChartMarker, withGaps } from './ui';

/** The signal a service baseline template watches, and how its values read. */
const SIGNALS: Record<string, { field: 'errorRate' | 'p95Ms' | 'requestsPerSecond'; name: string; format: (v: number) => string }> = {
  ErrorRate: { field: 'errorRate', name: 'Error rate', format: v => `${Math.round(v * 1000) / 10} %` },
  LatencyP95: { field: 'p95Ms', name: 'p95 latency', format: v => `${Math.round(v)} ms` },
  ThroughputAbsent: { field: 'requestsPerSecond', name: 'Requests per second', format: v => `${Math.round(v * 100) / 100}` },
};
const HOURS = 3 * 3_600_000;

/**
 * A baseline alert's signal around its breach (phase-2a-console-design §4): 3 hours either side, the rule's normal range,
 * and the service's changes, with the ones in the 30 minutes before the breach named under it. Service templates only;
 * a host or metric baseline alert keeps its evidence rows.
 */
@Component({
  selector: 'jc-alert-baseline',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceCard, Chart],
  template: `
    @if (signal(); as s) {
      <section juiceCard class="jc-card" data-testid="alert-baseline">
        <h2>Normal range</h2>
        <jc-chart [title]="s.name" [series]="[{ name: s.name, points: data.value()?.points ?? [] }]" [format]="s.format" [loading]="data.isLoading()"
          [band]="data.value()?.band ?? null" [markers]="data.value()?.changes ?? []" />
        @if (before().length) {
          <p class="jc-small" data-testid="alert-changes-before">Changes before this alert:
            @for (c of before(); track c.at + c.label) { <span class="jc-nowrap">{{ c.time }} · {{ c.kindText }}: {{ c.label }}</span>@if (!$last) { ; } }</p>
        }
      </section>
    }
  `,
})
export class AlertBaseline {
  readonly alert = input.required<Alert>();
  readonly evidence = input.required<Record<string, string>>();
  private readonly api = inject(ApiService);

  protected readonly signal = computed(() => {
    const a = this.alert();
    const ok = this.evidence()['thresholdSource'] === 'baseline' && a.subjectType === 'service' && a.subjectId && a.environment && (a.breachStartedAt ?? a.firedAt);
    return ok ? SIGNALS[this.evidence()['template'] ?? ''] ?? null : null;
  });
  private readonly window = computed(() => {
    const at = Date.parse(this.alert().breachStartedAt ?? this.alert().firedAt ?? '');
    return { from: new Date(at - HOURS).toISOString(), to: new Date(Math.min(at + HOURS, Date.now())).toISOString(), breach: at };
  });
  protected readonly data = apiResource({
    params: () => (this.signal() ? { alert: this.alert(), field: this.signal()!.field, ...this.window() } : undefined),
    stream: ({ params }) => {
      const scope = { serviceId: params.alert.subjectId!, environment: params.alert.environment!, from: params.from, to: params.to };
      return forkJoin([this.api.serviceStats(scope), this.api.baselines({ ...scope, rule: params.alert.rule }), this.api.timeline(scope)]).pipe(map(([stats, bands, timeline]) => ({
        points: withGaps(stats.points.map(p => ({ at: p.at, value: p[params.field] })), params.from, params.to, stats.stepSeconds),
        band: bands.items[0] ?? null,
        changes: timeline.entries.filter(e => e.type === 'change').map(e => ({
          at: e.at, kind: e.state ?? 'Other', label: e.title, time: formatTime(e.at, 'minute'), kindText: humanise(e.state ?? 'Other'),
        }) satisfies ChartMarker & Record<string, string>),
      })));
    },
  });
  /** The changes in the 30 minutes before the breach, oldest first: correlated in time, never named as the cause. */
  protected readonly before = computed(() => {
    const breach = this.window().breach;
    return (this.data.value()?.changes ?? []).filter(c => Date.parse(c.at) <= breach && Date.parse(c.at) >= breach - 30 * 60_000)
      .sort((a, b) => Date.parse(a.at) - Date.parse(b.at));
  });
}
