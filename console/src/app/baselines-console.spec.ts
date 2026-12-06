import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { of } from 'rxjs';
import { ApiService, BaselineBand, ContextService } from '@juice-js/observability';
import { Chart } from '../../projects/juice-js/observability/src/lib/shared/ui';
import { ServiceStatsCharts } from '../../projects/juice-js/observability/src/lib/shared/telemetry';

// Phase 2a (W-53): the normal range on a chart, its states, the changes on its axis, and its table view. Drawing is ECharts';
// these check what the Console decides, so ECharts is stubbed (its cold load is not a layout test's cost).
vi.mock('echarts/core', () => ({ use: () => undefined, init: () => ({ setOption: () => undefined, resize: () => undefined, dispose: () => undefined }) }));
vi.mock('echarts/charts', () => ({ LineChart: {}, ScatterChart: {} }));
vi.mock('echarts/components', () => ({ GridComponent: {}, TooltipComponent: {}, LegendComponent: {}, MarkLineComponent: {} }));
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
