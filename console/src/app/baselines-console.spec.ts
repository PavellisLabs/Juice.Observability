import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { NEVER, of } from 'rxjs';
import { ApiService, BaselineBand, ContextService } from '@juice-js/observability';
import { Chart } from '../../projects/juice-js/observability/src/lib/shared/ui';
import { ServiceStatsCharts } from '../../projects/juice-js/observability/src/lib/shared/telemetry';

// Phase 2a (W-53): the normal range on a chart, its states, the changes on its axis, and its table view. Drawing is ECharts';
// these check what the Console decides, so ECharts is stubbed (its cold load is not a layout test's cost).
const echart = vi.hoisted(() => ({ setOption: vi.fn(), convertToPixel: (_: unknown, t: number) => (t % 3_600_000) / 10_000, resize: () => undefined, dispose: () => undefined }));
vi.mock('echarts/core', () => ({ use: () => undefined, init: () => echart }));
vi.mock('echarts/charts', () => ({ LineChart: {}, ScatterChart: {} }));
vi.mock('echarts/components', () => ({ GridComponent: {}, TooltipComponent: {}, LegendComponent: {}, MarkLineComponent: {}, MarkAreaComponent: {} }));
vi.mock('echarts/renderers', () => ({ SVGRenderer: {} }));
// The chart starts ECharts after a test's own work; jsdom has no ResizeObserver. For the whole file (Vitest isolates files).
vi.stubGlobal('ResizeObserver', class { observe() { /* none */ } disconnect() { /* none */ } unobserve() { /* none */ } });

const at = (minute: number) => new Date(Date.UTC(2026, 11, 7, 10, minute)).toISOString();
const band = (state: BaselineBand['state'], over: Partial<BaselineBand> = {}): BaselineBand => ({
  ruleKey: 'err', template: 'ErrorRate', subjectKey: 'service:shop|production', state, seasonality: 'none', timeZone: 'UTC',
  deviations: 3, floor: 0.01, firesAbove: true, learnedDays: 14, minimumDays: 7,
  points: [0, 5, 10].map(m => ({ at: at(m), centre: 0.005, lower: 0.004, upper: 0.006 })), ...over,
});
const percent = (v: number) => `${Math.round(v * 1000) / 10} %`;
const text = (el: Element | null) => (el?.textContent ?? '').replace(/\s+/g, ' ').trim();
const settle = () => new Promise(r => setTimeout(r, 20));

describe('chart band and markers (2a)', () => {
  const render = async (b: BaselineBand | null, markers: { at: string; kind: string; label: string }[] = []) => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideNoopAnimations()] });
    const f = TestBed.createComponent(Chart);
    f.componentRef.setInput('title', 'Error rate');
    f.componentRef.setInput('format', percent);
    f.componentRef.setInput('series', [{ name: 'errors', points: [{ at: at(1), value: 0.005 }, { at: at(11), value: 0.021 }] }]);
    f.componentRef.setInput('band', b);
    f.componentRef.setInput('markers', markers);
    f.detectChanges();
    await settle();
    f.detectChanges();
    return f;
  };

  it('a learning band is a state in the caption, never a drawn range', async () => {
    const f = await render(band('Learning', { learnedDays: 3 }));
    expect(text(f.nativeElement.querySelector('figcaption [data-testid="chart-band-state"]'))).toBe('Learning · 3 of 7 days');
    expect(text(f.nativeElement.querySelector('[juiceVisuallyHidden]'))).not.toContain('normal');
  });

  it('a ready band: the summary gives the range and the side, without a state badge', async () => {
    const f = await render(band('Ready'));
    expect(f.nativeElement.querySelector('[data-testid="chart-band-state"]')).toBeNull();
    expect(text(f.nativeElement.querySelector('[juiceVisuallyHidden]'))).toContain('normal 0.4 % to 0.6 %, above the normal range');
  });

  it('too little history reads as words', async () => {
    const f = await render(band('Insufficient'));
    expect(text(f.nativeElement.querySelector('[data-testid="chart-band-state"]'))).toBe('Not enough history');
  });

  it('the table view lists each point, its normal range and the change in its minute', async () => {
    const f = await render(band('Ready'), [{ at: at(11), kind: 'Deployment', label: 'shop 1.5.0' }]);
    expect(text(f.nativeElement.querySelector('[juiceVisuallyHidden]'))).toContain('1 change in this window');
    const toggle = f.nativeElement.querySelector('[data-testid="chart-table-toggle"]') as HTMLButtonElement;
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    toggle.click();
    f.detectChanges();
    const rows = Array.from(f.nativeElement.querySelectorAll('[data-testid="chart-table"] tbody tr') as NodeListOf<Element>).map(r => text(r));
    // Column headers for assistive tech: a bare <th> is read as a cell (Playwright 1.56, the band journey).
    expect([...f.nativeElement.querySelectorAll('[data-testid="chart-table"] th')].map(h => h.getAttribute('scope'))).toEqual(['col', 'col', 'col', 'col']);
    expect(rows).toHaveLength(2);
    expect(rows[1]).toContain('2.1 %');
    expect(rows[1]).toContain('0.4 % to 0.6 %');
    expect(rows[1]).toContain('shop 1.5.0');
  });

  it('without a band or markers there is no table toggle', async () => {
    const f = await render(null);
    expect(f.nativeElement.querySelector('[data-testid="chart-table-toggle"]')).toBeNull();
  });
});

describe('service charts take their bands and changes (2a)', () => {
  const open = async (env: string | null, query: Record<string, string> = { serviceId: 's1' }) => {
    const calls: Record<string, unknown>[] = [];
    const ctx = { environment: () => env, range: () => '1h', absolute: () => null, window: () => ({ from: at(0), to: at(60) }), keep: () => ({}) };
    const api = {
      serviceStats: () => of({ stepSeconds: 60, points: [{ at: at(1), requestsPerSecond: 1, messagesPerSecond: 0, errorRate: 0.02, p95Ms: 40 }] }),
      baselines: (q: Record<string, unknown>) => { calls.push(q); return of({ items: [band('Ready', { ruleKey: 'b' }), band('Learning', { ruleKey: 'a', template: 'LatencyP95' })] }); },
      timeline: () => of({ from: at(0), to: at(60), truncated: false, entries: [
        { at: at(30), type: 'change', title: 'shop 1.5.0', detail: null, state: 'Deployment', id: 'c1', serviceId: 's1', environment: 'production' },
        { at: at(20), type: 'alert', title: 'error-rate', detail: null, state: 'Firing', id: 'a1', serviceId: 's1', environment: 'production' }] }),
    };
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideNoopAnimations(), { provide: ContextService, useValue: ctx }, { provide: ApiService, useValue: api }] });
    const f = TestBed.createComponent(ServiceStatsCharts);
    f.componentRef.setInput('query', query);
    f.detectChanges();
    await settle();
    f.detectChanges();
    return { f, calls };
  };

  it('in an environment: each chart gets the band of its template, and the changes list under the charts', async () => {
    const { f, calls } = await open('production');
    expect(calls).toEqual([{ serviceId: 's1', environment: 'production', from: at(0), to: at(60) }]);
    const charts = Array.from(f.nativeElement.querySelectorAll('jc-chart')) as HTMLElement[];
    expect(text(charts[1].querySelector('[juiceVisuallyHidden]'))).toContain('normal');           // Error rate: the ErrorRate band
    expect(text(charts[2].querySelector('[data-testid="chart-band-state"]'))).toBe('Learning · 14 of 7 days'); // p95: the LatencyP95 band
    expect(charts[0].querySelector('[data-testid="chart-band-state"]')).toBeNull();               // throughput: no rule
    expect(text(f.nativeElement.querySelector('[data-testid="chart-changes"] summary'))).toBe('Changes in this window (1)');
    expect(text(f.nativeElement.querySelector('[data-testid="chart-changes"] li'))).toContain('Deployment: shop 1.5.0');
  });

  it('across all environments, or for one operation, no band is asked for', async () => {
    expect((await open(null)).calls).toEqual([]);
    expect((await open('production', { serviceId: 's1', operation: 'GET /' })).calls).toEqual([]);
  });
});

import { evidenceRows } from '../../projects/juice-js/observability/src/lib/shared/evidence';

describe('a baseline alert\'s evidence rows (2a)', () => {
  it('the normal and how far from it come after the threshold, in the template\'s unit, then how it was learned', () => {
    const rows = evidenceRows({
      template: 'ErrorRate', thresholdSource: 'baseline', value: '0.021', samples: '51003', threshold: '0.0076', centre: '0.004', spread: '0.001', k: '3',
      floor: '0.01', direction: 'above', bucket: 'Tue 14:00', timeZone: 'Europe/Berlin', seasonality: 'weekly', history: '14', baselineSamples: '2880',
    });
    expect(rows.map(r => r.key)).toEqual(['template', 'value', 'threshold', 'centre', 'spread', 'k', 'floor', 'direction', 'bucket', 'timeZone', 'seasonality',
      'history', 'baselineSamples', 'samples', 'thresholdSource']);
    const by = Object.fromEntries(rows.map(r => [r.key, r]));
    expect(by['centre'].label).toBe('Normal');
    expect(by['centre'].value).toBe(by['value'].value.replace('2.1', '0.4'));
    expect(by['k'].label).toBe('Deviations');
    expect(by['baselineSamples'].value).toBe('2,880');
    expect(by['bucket'].value).toBe('Tue 14:00');
    expect(by['direction'].value).toBe('Above');
  });
});

import { ReleaseList } from '../../projects/juice-js/observability/src/lib/shared/releases';
import { ReleasePage } from '../../projects/juice-js/observability/src/lib/pages/release.page';
import { ReleaseComparisonSection } from '../../projects/juice-js/observability/src/lib/shared/release-comparison';
import { Router } from '@angular/router';
import { By } from '@angular/platform-browser';
import { OBSERVABILITY_OPTIONS, Release } from '@juice-js/observability';

describe('releases and rollout (2a, the 3a release read)', () => {
  const release = (over: Partial<Release>): Release => ({ id: 'r1', serviceId: 's1', environment: 'production', fromVersion: '1.4.2', toVersion: '1.5.0',
    startedAt: at(0), completedAt: null, instancesOnNew: 3, instancesTotal: 10, state: 'rolling', ...over });
  const providers = (api: unknown) => [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: api },
    { provide: ContextService, useValue: { environment: () => 'production', range: () => '1h', absolute: () => null, window: () => ({ from: at(0), to: at(60) }), keep: (x = {}) => x } },
    { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }];

  it('the list: versions, the state in words, the rollout as "3 of 10", how long it took, and the truncation notice', async () => {
    const items = [release({}), release({ id: 'r2', state: 'rolled-back', fromVersion: null, completedAt: at(45) }), release({ id: 'r3', state: 'stalled' })];
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: providers({ releases: () => of({ items, truncated: true }) }) });
    const f = TestBed.createComponent(ReleaseList);
    f.componentRef.setInput('serviceId', 's1');
    f.detectChanges();
    await settle();
    f.detectChanges();
    const rows = Array.from(f.nativeElement.querySelectorAll('[data-testid="releases"] tbody tr') as NodeListOf<Element>).map(r => text(r));
    expect(rows[0]).toContain('1.4.2 → 1.5.0');
    expect(rows[0]).toContain('Rolling');
    expect(rows[0]).toContain('3 of 10');
    expect(rows[1]).toContain('Rolled back');
    expect(rows[1]).toContain('45 min');
    expect(rows[1]).not.toContain('→');
    expect(rows[2]).toContain('Stalled');
    expect(f.nativeElement.querySelector('[data-testid="releases-truncated"]')).not.toBeNull();
  });

  it('the page: the rollout, the instances still on the old version, and the ways on', async () => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: providers({ release: () => of(release({})), environments: () => of({ items: [] }), releaseComparison: () => NEVER }) });
    const f = TestBed.createComponent(ReleasePage);
    f.componentRef.setInput('id', 'r1');
    f.detectChanges();
    await settle();
    f.detectChanges();
    expect(text(f.nativeElement.querySelector('[data-testid="release-title"]'))).toContain('1.4.2 → 1.5.0 Rolling');
    expect(text(f.nativeElement.querySelector('[data-testid="release-rollout"]'))).toContain('3 of 10 instances on 1.5.0 · 7 on 1.4.2');
    expect(f.nativeElement.querySelector('[data-testid="release-timeline"]').getAttribute('href')).toContain('service=s1');
  });
  it('?window= picks the comparison window, an unknown one falls back to 30m, and a choice navigates with the others kept', async () => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: providers({ release: () => of(release({})), environments: () => of({ items: [] }), releaseComparison: () => NEVER }) });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const f = TestBed.createComponent(ReleasePage);
    f.componentRef.setInput('id', 'r1');
    f.componentRef.setInput('window', '6h');
    f.detectChanges();
    await settle();
    f.detectChanges();
    const section = () => f.debugElement.query(By.directive(ReleaseComparisonSection)).componentInstance as ReleaseComparisonSection;
    expect(section().window()).toBe('6h');
    f.componentRef.setInput('window', '2d');
    f.detectChanges();
    expect(section().window()).toBe('30m');
    section().windowChange.emit('1h');
    expect(navigate).toHaveBeenCalledWith([], { queryParams: { window: '1h' }, queryParamsHandling: 'merge', replaceUrl: true });
  });
});

import { AlertBaseline } from '../../projects/juice-js/observability/src/lib/shared/alert-baseline';

describe('change markers as buttons (2a follow-up)', () => {
  const lines = () => {
    const option = echart.setOption.mock.calls.at(-1)![0] as { series: { markLine?: { data: { xAxis: string; lineStyle: { width: number } }[] } }[] };
    return option.series.find(s => s.markLine)!.markLine!.data;
  };
  it('each group is a button: merged ones count, open their changes, and the focused one thickens its line', async () => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideNoopAnimations()] });
    const f = TestBed.createComponent(Chart);
    document.body.appendChild(f.nativeElement);
    f.componentRef.setInput('title', 'Error rate');
    f.componentRef.setInput('series', [{ name: 'errors', points: [{ at: at(0), value: 0.01 }, { at: at(59), value: 0.01 }] }]);
    f.componentRef.setInput('markers', [{ at: at(10), kind: 'Deployment', label: 'shop 1.5.0' }, { at: at(10), kind: 'Configuration', label: 'pool 80' },
      { at: at(50), kind: 'Deployment', label: 'shop 1.5.1' }]);
    f.detectChanges();
    await settle();
    f.detectChanges();
    const buttons = Array.from(f.nativeElement.querySelectorAll('[data-testid="chart-marker"]')) as HTMLButtonElement[];
    expect(buttons.map(b => b.getAttribute('aria-label'))).toEqual([expect.stringMatching(/^2 changes at /), expect.stringMatching(/^Deployment at .*: shop 1\.5\.1$/)]);
    expect(text(buttons[0])).toBe('○2');
    expect(lines().map(l => l.lineStyle.width)).toEqual([1, 1]);
    buttons[1].dispatchEvent(new FocusEvent('focus'));
    f.detectChanges();
    expect(lines().map(l => l.lineStyle.width)).toEqual([1, 2]);
    buttons[0].click();
    f.detectChanges();
    expect(Array.from(document.querySelectorAll('.juice-popover li')).map(li => text(li))).toEqual([expect.stringContaining('Deployment: shop 1.5.0'), expect.stringContaining('Configuration: pool 80')]);
    f.nativeElement.remove();
  });
});

describe('the legend clears the top gridline (#441)', () => {
  const top = async (series: { name: string; points: { at: string; value: number }[] }[], markers: { at: string; kind: string; label: string }[] = []) => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideNoopAnimations()] });
    const f = TestBed.createComponent(Chart);
    f.componentRef.setInput('title', 'Alerts per hour');
    f.componentRef.setInput('series', series);
    f.componentRef.setInput('markers', markers);
    f.detectChanges();
    await settle();
    f.detectChanges();
    const option = echart.setOption.mock.calls.at(-1)![0] as { grid: { top: number }; legend?: unknown };
    // The markers' row: under the legend when there is one (the wrap's class moves them there), else on the top edge.
    const under = (f.nativeElement as HTMLElement).querySelector('.jc-chart-wrap')!.classList.contains('jc-chart-wrap--legend');
    return { top: option.grid.top, legend: !!option.legend, under };
  };
  const line = (name: string) => ({ name, points: [{ at: at(0), value: 1 }, { at: at(59), value: 2 }] });
  it('two series show a legend with room above the plot; one series keeps the small inset', async () => {
    expect(await top([line('critical'), line('warning')])).toEqual({ top: 34, legend: true, under: true });
    expect(await top([line('critical')])).toEqual({ top: 16, legend: false, under: false });
  });
  it('change markers get their own row under a legend, clear of its items and of the plot', async () => {
    const deploy = [{ at: at(10), kind: 'Deployment', label: 'shop 1.5.0' }];
    expect(await top([line('critical'), line('warning')], deploy)).toEqual({ top: 48, legend: true, under: true });
    expect(await top([line('critical')], deploy)).toEqual({ top: 28, legend: false, under: false });
  });
});

describe('a ratio chart\'s band (#464)', () => {
  it('is never below 0, in the drawing and the summary, and the legend names it once', async () => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideNoopAnimations()] });
    const f = TestBed.createComponent(Chart);
    f.componentRef.setInput('title', 'Error rate');
    f.componentRef.setInput('format', (v: number) => `${(v * 100).toFixed(1)} %`);
    f.componentRef.setInput('series', [{ name: 'errors', points: [0, 5, 10].map(m => ({ at: at(m), value: 0.001 })) }]);
    f.componentRef.setInput('band', band('Ready', { points: [0, 5, 10].map(m => ({ at: at(m), centre: -0.001, lower: -0.004, upper: 0.006 })) }));
    f.detectChanges();
    await settle();
    f.detectChanges();
    const option = echart.setOption.mock.calls.at(-1)![0] as { legend: { data: string[] }; series: { name: string; data: [string, number | null][] }[] };
    expect(option.legend.data).toEqual(['errors', 'Normal range']);
    const drawn = option.series.filter(x => x.name === 'Normal range').flatMap(x => x.data.map(([, v]) => v ?? 0));
    expect(drawn.length).toBe(9);
    expect(Math.min(...drawn)).toBe(0);
    const summary = (f.nativeElement as HTMLElement).querySelector('[juiceVisuallyHidden]')!.textContent!;
    expect(summary).toContain('normal 0.0 % to 0.6 %');
    expect(summary).not.toContain('-');
  });
});

describe('the alert page\'s normal range (2a follow-up)', () => {
  const alert = (over: Record<string, unknown> = {}) => ({ id: 'a1', rule: 'err', subjectKey: 'service:shop|production', subjectType: 'service', subjectId: 's1', environment: 'production',
    severity: 'Warning', state: 'Firing', breachStartedAt: at(45), firedAt: at(47), resolvedAt: null, lastEvaluatedAt: at(40), lastValue: 0.02, noData: false, acknowledgedAt: null, acknowledgedBy: null, ...over });
  const open = async (evidence: Record<string, string>, over: Record<string, unknown> = {}) => {
    const calls: Record<string, unknown>[] = [];
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideNoopAnimations(), { provide: ApiService, useValue: {
      serviceStats: () => of({ stepSeconds: 60, points: [{ at: at(31), requestsPerSecond: 1, messagesPerSecond: 0, errorRate: 0.02, p95Ms: 40 }] }),
      baselines: (q: Record<string, unknown>) => { calls.push(q); return of({ items: [band('Ready')] }); },
      timeline: () => of({ from: at(0), to: at(59), truncated: false, entries: [
        { at: at(10), type: 'change', title: 'old', detail: null, state: 'Configuration', id: 'c0', serviceId: 's1', environment: 'production' },
        { at: at(25), type: 'change', title: 'shop 1.5.0', detail: null, state: 'Deployment', id: 'c1', serviceId: 's1', environment: 'production' }] }),
    } }] });
    const f = TestBed.createComponent(AlertBaseline);
    f.componentRef.setInput('alert', alert(over));
    f.componentRef.setInput('evidence', evidence);
    f.detectChanges();
    await settle();
    f.detectChanges();
    return { f, calls };
  };
  it('a baseline alert on a service shows its signal with the rule\'s band, and the changes in the 30 minutes before', async () => {
    const { f, calls } = await open({ thresholdSource: 'baseline', template: 'ErrorRate' });
    expect(calls[0]).toEqual(expect.objectContaining({ serviceId: 's1', environment: 'production', rule: 'err' }));
    expect(text(f.nativeElement.querySelector('[data-testid="alert-baseline"] figcaption'))).toContain('Error rate');
    expect(text(f.nativeElement.querySelector('[data-testid="alert-changes-before"]'))).toContain('Deployment: shop 1.5.0');
    expect(text(f.nativeElement.querySelector('[data-testid="alert-changes-before"]'))).not.toContain('old');
  });
  it('a fixed-threshold alert, or a host baseline alert, has no chart', async () => {
    expect((await open({ thresholdSource: 'fixed', template: 'ErrorRate' })).f.nativeElement.querySelector('[data-testid="alert-baseline"]')).toBeNull();
    expect((await open({ thresholdSource: 'baseline', template: 'HostCpu' }, { subjectType: 'host' })).f.nativeElement.querySelector('[data-testid="alert-baseline"]')).toBeNull();
  });
});
