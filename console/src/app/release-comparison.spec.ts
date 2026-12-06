import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { Observable, of } from 'rxjs';
import { ApiService, BaselineBand, ComparisonRow, ContextService, OBSERVABILITY_OPTIONS, Release, ReleaseComparison } from '@juice-js/observability';
import { ReleaseComparisonSection } from '../../projects/juice-js/observability/src/lib/shared/release-comparison';

// Phase 2b (phase-2b-console-before-after §5, §11): the release's before/after comparison against the binding API shape
// (phase-2b-api-comparison §3), with a typed fake until the endpoint lands. ECharts is stubbed: these check what the Console says.
const echart = vi.hoisted(() => ({ setOption: vi.fn(), convertToPixel: () => 0, resize: () => undefined, dispose: () => undefined }));
vi.mock('echarts/core', () => ({ use: () => undefined, init: () => echart }));
vi.mock('echarts/charts', () => ({ LineChart: {}, ScatterChart: {} }));
vi.mock('echarts/components', () => ({ GridComponent: {}, TooltipComponent: {}, LegendComponent: {}, MarkLineComponent: {}, MarkAreaComponent: {} }));
vi.mock('echarts/renderers', () => ({ SVGRenderer: {} }));
vi.stubGlobal('ResizeObserver', class { observe() { /* none */ } disconnect() { /* none */ } unobserve() { /* none */ } });

const at = (minute: number) => new Date(Date.UTC(2026, 11, 7, 14, minute)).toISOString();
const ref = (signal: string, from: number, to: number) => ({ kind: 'metric-window', id: `comparison.${signal}.all|11111111-1111-1111-1111-111111111111|${at(from)}|${at(to)}|1800` });
const release = (over: Partial<Release> = {}): Release => ({ id: 'r1', serviceId: 's1', environment: 'production', fromVersion: '1.4.2', toVersion: '1.5.0',
  startedAt: at(10), completedAt: null, instancesOnNew: 3, instancesTotal: 10, state: 'rolling', ...over });
const row = (signal: ComparisonRow['signal'], before: number | null, after: number | null, over: Partial<ComparisonRow> = {}): ComparisonRow => ({
  signal, subject: { kind: 'service', id: 's1', name: 'checkout-api' }, unit: signal === 'errorRate' ? 'ratio' : signal === 'latencyP95' ? 'ms' : '{request}/min',
  before: before === null ? null : { value: before, samples: 900, ref: ref(signal, -20, 10) },
  after: after === null ? null : { value: after, samples: 880, ref: ref(signal, 40, 70) },
  minimumSamples: signal === 'throughput' ? 15 : 500, state: 'ready', ...over,
});
const comparison = (over: Partial<ReleaseComparison> = {}): ReleaseComparison => ({
  release: { kind: 'release', id: 'r1' }, window: '30m', state: 'closed', halfAt: at(40), afterScope: 'new-version',
  before: { from: at(-20), to: at(10) }, after: { from: at(40), to: at(70) }, finalAt: at(75), overlaps: [],
  rows: [row('errorRate', 0.004, 0.021), row('latencyP95', 41, 44), row('throughput', 820, 805)], dependenciesTruncated: false, ...over,
});
const band = (template: string, lower: number, upper: number, state: BaselineBand['state'] = 'Ready'): BaselineBand => ({
  ruleKey: `b-${template}`, template, subjectKey: 'service:checkout-api@production', state, seasonality: 'none', timeZone: 'UTC', deviations: 3, floor: 0,
  firesAbove: true, learnedDays: 4, minimumDays: 7, points: [40, 45, 50].map(m => ({ at: at(m), centre: (lower + upper) / 2, lower, upper })),
});

/** The endpoints the section reads, typed against the real service. */
type Fake = Pick<ApiService, 'releaseComparison' | 'baselines' | 'releases' | 'serviceStats'>;
const fake = (c: ReleaseComparison, bands: BaselineBand[] = [], next: Release[] = []): Fake => ({
  releaseComparison: () => of(c) as Observable<never>,
  baselines: () => of({ items: bands }) as Observable<never>,
  releases: () => of({ items: next, truncated: false }) as Observable<never>,
  serviceStats: () => of({ stepSeconds: 60, points: [] }) as Observable<never>,
});
const text = (el: Element | null) => (el?.textContent ?? '').replace(/\s+/g, ' ').trim();
const settle = () => new Promise(r => setTimeout(r, 20));

async function render(c: ReleaseComparison, r: Release = release(), bands: BaselineBand[] = [], next: Release[] = []) {
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({ providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake(c, bands, next) },
    { provide: ContextService, useValue: { keep: (x = {}) => x } },
    { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }] });
  const f = TestBed.createComponent(ReleaseComparisonSection);
  f.componentRef.setInput('release', r);
  f.detectChanges();
  await settle();
  f.detectChanges();
  await settle();
  f.detectChanges();
  const el = f.nativeElement as HTMLElement;
  return { el, f, notice: () => text(el.querySelector('[data-testid="comparison-notice"]')), cells: (id: string) =>
    Array.from(el.querySelectorAll(`[data-testid="comparison-row-${id}"] > *`)).map(c => text(c)) };
}

describe('release before/after comparison (2b)', () => {
  it('closed: values, the change with glyph and words, samples, the new-version scope, and evidence links per window', async () => {
    const { el, cells } = await render(comparison());
    const [signal, before, after, change, , samples] = cells('service-errorRate');
    expect(signal).toBe('Error rate');
    expect(before).toContain('0.4 %');
    expect(after).toContain('2.1 %');
    expect(change).toContain('▲');
    expect(change).toContain('+1.7 pp');
    expect(samples).toBe('900 · 880');
    expect(text(el.querySelector('caption'))).toMatch(/^Before: .+–.+ · After: .+–.+, instances on 1\.5\.0 only$/);
    const link = el.querySelector('[data-testid="comparison-row-service-errorRate"] td:nth-of-type(2) a')!;
    expect(link.getAttribute('aria-label')).toMatch(/^Spans for error rate after 1\.5\.0, .+–.+$/);
    expect(link.getAttribute('href')).toContain('tab=traces');
    expect(cells('service-throughput')[1]).toContain('requests/min');
  });

  it('tone follows the worse direction only: error rate up warns, throughput down warns, p95 down does not', async () => {
    const { el } = await render(comparison({ rows: [row('errorRate', 0.004, 0.021), row('latencyP95', 44, 41), row('throughput', 820, 600)] }));
    const tone = (id: string) => el.querySelector(`[data-testid="comparison-row-service-${id}"] juice-delta`)!.getAttribute('data-tone');
    expect([tone('errorRate'), tone('throughput'), tone('latencyP95')]).toEqual(['warn', 'warn', 'neutral']);
  });

  it('waiting for half: the notice with the rollout counts, before-values only, no change', async () => {
    const { notice, cells } = await render(comparison({ state: 'waiting-half', halfAt: null, after: null, finalAt: null,
      rows: [row('errorRate', 0.004, null, { state: 'pending' })] }));
    expect(notice()).toBe('Comparison starts when half the instances run 1.5.0 (now 3 of 10).');
    expect(cells('service-errorRate').slice(1, 4)).toEqual(['0.4 % Spans', '—', '—']);
  });

  it('stalled: a version never reported reads differently from a rollout that stopped short', async () => {
    const stalled = comparison({ state: 'stalled', halfAt: null, after: null, finalAt: null, rows: [row('errorRate', 0.004, null, { state: 'pending' })] });
    expect((await render(stalled, release({ instancesOnNew: 0, state: 'stalled' }))).notice())
      .toContain('No instance has reported version 1.5.0 since this release started, so there is no after-window.');
    expect((await render(stalled, release({ state: 'stalled' }))).notice())
      .toBe('The rollout stopped at 3 of 10 instances on 1.5.0. The comparison starts when half run it.');
  });

  it('rolled back and superseded: named, with no "Not enough data" for the missing after-window', async () => {
    const gone = (state: ReleaseComparison['state']) => comparison({ state, halfAt: null, after: null, finalAt: null, rows: [row('errorRate', 0.004, null, { state: 'insufficient' })] });
    const back = await render(gone('rolled-back'));
    expect(back.notice()).toBe('Rolled back to 1.4.2 before half the instances ran 1.5.0, so there is no after-window.');
    expect(back.cells('service-errorRate')[3]).toBe('—');
    const replaced = await render(gone('superseded'), release(), [], [release({ id: 'r0', toVersion: '1.4.9', startedAt: at(0) }), release({ id: 'r2', toVersion: '1.6.0', startedAt: at(20) })]);
    expect(replaced.notice()).toBe('Replaced by 1.6.0 before half the instances ran 1.5.0, so there is no after-window.');
  });

  it('insufficient: the unmet minimum in the signal\'s own unit, never a percentage', async () => {
    const { cells } = await render(comparison({ rows: [
      row('errorRate', 0.004, 0.021, { state: 'insufficient', after: { value: 0.021, samples: 120, ref: ref('errorRate', 40, 70) } }),
      row('throughput', 820, 805, { state: 'insufficient', before: { value: 820, samples: 6, ref: ref('throughput', -20, 10) } })] }));
    expect(cells('service-errorRate')[3]).toBe('Not enough data (120 of 500 requests)');
    expect(cells('service-throughput')[3]).toBe('Not enough data (6 of 15 minutes with data)');
  });

  it('normal range: above in the worse direction warns, learning says how far, throughput has none', async () => {
    const { el, cells } = await render(comparison(), release(), [band('ErrorRate', 0.003, 0.005), band('LatencyP95', 30, 60, 'Learning')]);
    expect(cells('service-errorRate')[4]).toBe('0.3 %–0.5 % ▲ above');
    expect(el.querySelector('[data-testid="comparison-row-service-errorRate"] juice-badge')!.getAttribute('data-tone')).toBe('warn');
    expect(cells('service-latencyP95')[4]).toBe('learning (4 of 7 days)');
    expect(cells('service-throughput')[4]).toBe('—');
  });

  it('overlaps, dependencies and their truncation', async () => {
    const dep = (signal: ComparisonRow['signal']) => row(signal, 0.01, 0.01, { subject: { kind: 'dependency', id: 'd1', name: 'payments' } });
    const { el } = await render(comparison({ dependenciesTruncated: true, rows: [row('errorRate', 0.004, 0.021), dep('errorRate')],
      overlaps: [{ window: 'before', releaseId: 'r0', toVersion: '1.4.9', startedAt: at(-15), completedAt: at(-8) },
        { window: 'after', releaseId: 'r2', toVersion: '1.5.1', startedAt: at(52), completedAt: null }] }));
    const overlaps = Array.from(el.querySelectorAll('[data-testid="comparison-overlap"]')).map(text);
    expect(overlaps[0]).toMatch(/^The before-window includes release 1\.4\.9 \(rolled out .+–.+\)\.$/);
    expect(overlaps[1]).toMatch(/^The after-window includes release 1\.5\.1 \(rolling since .+\)\.$/);
    expect(text(el.querySelector('[data-testid="comparison-truncated"]'))).toBe('Showing the 25 dependencies seen most recently. checkout-api calls more than 25.');
    expect(Array.from(el.querySelectorAll('th[scope="rowgroup"]')).map(text)).toEqual(['checkout-api', 'Calls to payments']);
    expect(el.querySelector('[data-testid="comparison-row-dependency-errorRate"] td a')!.getAttribute('href')).toContain('tab=dependencies');
  });

  it('the charts shade both windows, named in their summaries', async () => {
    echart.setOption.mockClear();
    await render(comparison());
    const option = echart.setOption.mock.calls.at(-1)![0] as { series: { markArea?: { data: [{ name: string }, unknown][] } }[] };
    expect(option.series.find(s => s.markArea)!.markArea!.data.map(d => d[0].name)).toEqual(['Before', 'After']);
  });
});

// §5: the section measures, never explains or judges. Every state's visible and spoken text is checked against the "Never" list.
describe('comparison wording (2b §5)', () => {
  const NEVER = /\b(caused?|causes|because|due to|root cause|regression|regressed|broke|broken|safe|good release|bad release|healthy release|recommend\w*|should roll back|verdict|significan\w*|risk)\b/i;
  const states: [string, ReleaseComparison, Release?][] = [
    ['closed', comparison()],
    ['open', comparison({ state: 'open', finalAt: at(75), rows: [row('errorRate', 0.004, 0.01, { state: 'pending' })] })],
    ['waiting', comparison({ state: 'waiting-half', after: null, halfAt: null, finalAt: null })],
    ['stalled none', comparison({ state: 'stalled', after: null, halfAt: null, finalAt: null }), release({ instancesOnNew: 0 })],
    ['stalled some', comparison({ state: 'stalled', after: null, halfAt: null, finalAt: null })],
    ['stalled 24 h', comparison({ state: 'stalled', after: null, halfAt: null, finalAt: null }), release({ startedAt: '2026-01-01T00:00:00Z' })],
    ['rolled back', comparison({ state: 'rolled-back', after: null, halfAt: null, finalAt: null })],
    ['superseded', comparison({ state: 'superseded', after: null, halfAt: null, finalAt: null })],
    ['insufficient', comparison({ rows: [row('errorRate', 0.004, 0.02, { state: 'insufficient' })], dependenciesTruncated: true,
      overlaps: [{ window: 'after', releaseId: 'r2', toVersion: '1.5.1', startedAt: at(52), completedAt: null }] })],
  ];
  it.each(states)('%s: no word that names a cause or a verdict', async (_, c, r) => {
    const { el } = await render(c, r ?? release(), [band('ErrorRate', 0.003, 0.005)]);
    const spoken = Array.from(el.querySelectorAll('[aria-label]')).map(e => e.getAttribute('aria-label')).join(' ');
    const all = `${el.textContent} ${spoken}`;
    expect(all.match(NEVER)?.[0] ?? null).toBeNull();
    expect(text(el)).toContain('These numbers show what changed at the same time, not why.');
  });
});

// #234's own JSON-shape test (ComparisonWordingTests.Response_has_no_verdict_delta_or_significance_fields) serialised with the API's Web options:
// its object, as the API writes it. A field renamed or added on either side fails here.
const FROM_API = `{"release":{"kind":"release","id":"00000000-0000-0000-0000-000000000000"},"window":"30m","state":"closed",
  "halfAt":"1970-01-01T00:00:00+00:00","afterScope":"new-version","before":{"from":"1970-01-01T00:00:00+00:00","to":"1970-01-01T00:00:00+00:00"},
  "after":{"from":"1970-01-01T00:00:00+00:00","to":"1970-01-01T00:00:00+00:00"},"finalAt":"1970-01-01T00:00:00+00:00",
  "overlaps":[{"window":"before","releaseId":"00000000-0000-0000-0000-000000000000","toVersion":"1.0","startedAt":"1970-01-01T00:00:00+00:00","completedAt":"1970-01-01T00:00:00+00:00"}],
  "rows":[{"signal":"errorRate","subject":{"kind":"service","id":"00000000-0000-0000-0000-000000000000","name":"orders"},"unit":"ratio",
    "before":{"value":1,"samples":2,"ref":{"kind":"release","id":"00000000-0000-0000-0000-000000000000"}},
    "after":{"value":1,"samples":2,"ref":{"kind":"release","id":"00000000-0000-0000-0000-000000000000"}},"minimumSamples":500,"state":"ready"}],
  "dependenciesTruncated":false}`;
/** The property names that test asserts, in its order. */
const API_NAMES = ['after', 'afterScope', 'before', 'completedAt', 'dependenciesTruncated', 'finalAt', 'from', 'halfAt', 'id', 'kind', 'minimumSamples', 'name', 'overlaps', 'ref',
  'release', 'releaseId', 'rows', 'samples', 'signal', 'startedAt', 'state', 'subject', 'to', 'toVersion', 'unit', 'value', 'window'];

describe('#233 against #234: the comparison as the API writes it', () => {
  const names = (v: unknown, into = new Set<string>()): Set<string> => {
    if (Array.isArray(v)) v.forEach(x => names(x, into));
    else if (v && typeof v === 'object') for (const [k, x] of Object.entries(v)) { into.add(k); names(x, into); }
    return into;
  };
  // Typed: a literal of every field the model has, with the API's values, so a field the model gains or renames stops compiling.
  const typed: ReleaseComparison = {
    release: { kind: 'release', id: '0' }, window: '30m', state: 'closed', halfAt: null, afterScope: 'new-version', before: { from: '', to: '' }, after: null, finalAt: null,
    overlaps: [{ window: 'before', releaseId: '0', toVersion: '1.0', startedAt: '', completedAt: null }],
    rows: [{ signal: 'errorRate', subject: { kind: 'service', id: '0', name: 'orders' }, unit: 'ratio', before: { value: 1, samples: 2, ref: { kind: 'release', id: '0' } },
      after: null, minimumSamples: 500, state: 'ready' }], dependenciesTruncated: false,
  };

  it('the model has exactly the fields the API writes', () => {
    expect([...names(JSON.parse(FROM_API))].sort()).toEqual(API_NAMES);
    expect([...names(typed)].sort()).toEqual(API_NAMES);
  });

  it('the section renders the API\'s JSON as it comes', async () => {
    const { el } = await render(JSON.parse(FROM_API) as ReleaseComparison);
    expect(el.querySelectorAll('[data-testid^="comparison-row-"]').length).toBe(1);
  });
});
