import { HttpErrorResponse } from '@angular/common/http';
import { Component, input, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, Subject, of, throwError } from 'rxjs';
import { ApiService, ContextService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_MODULES, OBSERVABILITY_OPTIONS, ObservabilityConsoleModule } from '@juice-js/observability';
import { OverviewPage } from '../../projects/juice-js/observability/src/lib/pages/overview.page';
import { Chart } from '../../projects/juice-js/observability/src/lib/shared/ui';
import { BUILTIN_MODULES } from '../../projects/juice-js/observability/src/lib/modules/installed-modules';

// Overview 2.2 slice B (spec overview-2.2 §6 B): the board-M page over /health, /alerts, /overview, /releases and, for operators, /platform/overview.

// The chart starts ECharts after a test's own work; jsdom has no ResizeObserver. For the whole file (Vitest isolates files).
vi.stubGlobal('ResizeObserver', class { observe() { /* none */ } disconnect() { /* none */ } unobserve() { /* none */ } });
// These tests check what the chart is given, not how it draws. The real ECharts would load cold inside whichever test draws first: about a
// second of module loading, which a loaded CPU stretches past the 5-second limit (#382, #432).
vi.mock('echarts/core', () => ({ use: () => undefined, init: () => ({ setOption: () => undefined, resize: () => undefined, dispose: () => undefined }) }));
vi.mock('echarts/charts', () => ({ LineChart: {}, ScatterChart: {} }));
vi.mock('echarts/components', () => ({ GridComponent: {}, TooltipComponent: {}, LegendComponent: {}, MarkLineComponent: {}, MarkAreaComponent: {} }));
vi.mock('echarts/renderers', () => ({ SVGRenderer: {} }));

type Handlers =Record<string, (...args: never[]) => Observable<unknown>>;
type Fx = ReturnType<typeof TestBed.createComponent<OverviewPage>>;

const NOW = Date.now();
const ago = (minutes: number) => new Date(NOW - minutes * 60_000).toISOString();
const page = (items: unknown[]) => of({ items, nextCursor: null });
const fail = (status: number) => () => throwError(() => new HttpErrorResponse({ status, error: { title: status === 503 ? 'Platform database unavailable' : 'Internal error', detail: 'secret detail' } }));

const svc = (name: string, state: string, extra: object = {}) => ({ subjectType: 'service', subjectId: `id-${name}`, subjectName: name, environment: 'production', state,
  reasons: [], policyVersion: '1', evaluatedAt: ago(1), evidenceFrom: ago(6), evidenceTo: ago(1), lastEvidenceAt: ago(1), since: ago(60), stale: false, ...extra });
const alert = (id: string, extra: object = {}) => ({ id, rule: `rule-${id}`, subjectKey: `host:db-${id}`, subjectType: 'host', subjectId: `h-${id}`, environment: 'production',
  severity: 'Warning', state: 'Firing', breachStartedAt: null, firedAt: ago(30), resolvedAt: null, lastEvaluatedAt: ago(1), lastValue: null, noData: false, acknowledgedAt: null, acknowledgedBy: null, ...extra });
const hours = (fired: Record<number, number> = {}) => Array.from({ length: 24 }, (_, i) =>
  ({ hour: new Date(Math.floor(NOW / 3_600_000) * 3_600_000 - (23 - i) * 3_600_000).toISOString(), fired: fired[i] ?? 0, critical: 0 }));
const summary = (extra: object = {}) => ({
  at: ago(0), alertsPerHour: hours(), incidents: { open: 0, items: [], truncated: false },
  uptime: { ratio: 0.99946, from: ago(43200), to: ago(0), services: 3, knownSeconds: 2_000_000 }, ...extra,
});
const platform = { at: ago(0), sampledAt: ago(0), status: 'ok', ingestion: null, clickHouse: null, disk: null, backlogs: [],
  workers: [{ name: 'health', state: 'ok', level: 'ok', lastPassEndedAt: ago(1), intervalSeconds: 30, passSeconds: 1, utilisation: 0.1 }] };

let calls: Record<string, number>;
const env = signal('');

function setup(api: Handlers, opts: { tenant?: Observable<unknown>; modules?: ObservabilityConsoleModule[] } = {}) {
  calls = {};
  env.set('');
  const fake = new Proxy({}, {
    get: (_, name: string) => name === 'tenant$' ? (opts.tenant ?? of({ id: 't1', canOperate: false })) : (...args: unknown[]) => {
      calls[name] = (calls[name] ?? 0) + 1;
      return (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY;
    },
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => true }, { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => false },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } },
      ...(opts.modules ? [{ provide: OBSERVABILITY_MODULES, useValue: opts.modules }] : []),
      { provide: ContextService, useValue: { environment: env, range: () => '1h', absolute: () => null, window: () => ({ from: ago(60), to: ago(0) }),
        keep: (extra = {}) => ({ ...(env() ? { env: env() } : {}), ...extra }), set: () => undefined, around: () => ({}) } }],
  });
}
const base: Handlers = { health: () => page([svc('a', 'Healthy')]), allAlerts: () => page([]), overview: () => of(summary()), releases: () => of({ items: [], truncated: false }) };

async function open(api: Handlers = {}, opts = {}) {
  setup({ ...base, ...api }, opts);
  const f = TestBed.createComponent(OverviewPage);
  await flush(f);
  return f;
}
const flush = async (f: Fx) => { for (let i = 0; i < 3; i++) { f.detectChanges(); await f.whenStable(); } f.detectChanges(); };
const el = (f: Fx) => f.nativeElement as HTMLElement;
const q = (f: Fx, id: string) => el(f).querySelector<HTMLElement>(`[data-testid="${id}"]`);
const text = (e: Element | null) => (e?.textContent ?? '').replace(/\s+/g, ' ').trim();
const errors = (f: Fx) => Array.from(el(f).querySelectorAll('[data-testid="load-error"]'));

describe('Overview page: status, numbers and attention', () => {
  it('renders the status line, the four numbers and the attention list from the reads', async () => {
    const f = await open({
      health: () => page([svc('api', 'Critical', { reasons: ['error_rate_high'] }), svc('b', 'Healthy'), svc('c', 'Healthy')]),
      allAlerts: () => page([alert('1', { severity: 'Critical' }), alert('2', { acknowledgedBy: 'Minh' }), alert('3', { acknowledgedBy: 'Linh' })]),
      overview: () => of(summary({ incidents: { open: 1, truncated: false, items: [{ id: 'i1', title: 'x', severity: 'Critical', state: 'Open', createdAt: ago(42), assigneeName: 'Minh', serviceIds: ['id-api'] }] } })),
    });
    expect(text(q(f, 'overview-status'))).toContain('1 service needs attention');
    expect(text(q(f, 'overview-status'))).toContain('api is critical (error rate high). Everything else (2 of 3 services) is healthy.');
    expect(q(f, 'overview-action')!.textContent).toContain('Open the incident');
    expect(q(f, 'overview-action')!.getAttribute('href')).toBe('/incidents/i1');
    expect(text(q(f, 'number-healthy'))).toContain('2 of 3');
    expect(text(q(f, 'number-firing'))).toContain('1 critical · 2 acknowledged');
    expect(text(q(f, 'number-incidents'))).toContain('oldest 42 min · Assigned to Minh');
    expect(text(q(f, 'number-uptime'))).toContain('99.94%');
    const rows = Array.from(el(f).querySelectorAll('[data-testid="attention-row"]')).map(text);
    expect(rows[0]).toContain('api · error rate high');
    expect(rows[0]).toContain('incident open');
    expect(rows.slice(1)).toEqual([expect.stringMatching(/Alert: rule-1 on host db-1\s*Critical · 30 min ago/),expect.stringContaining('rule-2'), expect.stringContaining('rule-3')]);
    expect(text(q(f, 'attention'))).toContain('The most urgent first. Nothing else needs you right now.');
    expect(text(q(f, 'overview-scope'))).toContain('All environments · updated');
  });

  it('the incidents card reads "Unassigned" and "None open"; the uptime card "—" and "Not enough history yet"', async () => {
    const item = (id: string, minutes: number, assigneeName: string | null) => ({ id, title: id, severity: 'Critical', state: 'Open', createdAt: ago(minutes), assigneeName, serviceIds: [] });
    const incidents = async (count: number, truncated: boolean, items: unknown[]) =>
      text(q(await open({ overview: () => of(summary({ incidents: { open: count, truncated, items } })) }), 'number-incidents'));
    expect(await incidents(1, false, [item('i1', 5, null)])).toContain('oldest 5 min · Unassigned');
    // Two open: the oldest of them, and no one incident's assignee.
    const two = await incidents(2, false, [item('i1', 5, null), item('i2', 90, 'Minh')]);
    expect(two).toContain('oldest 2 h');
    expect(two).not.toContain('Assigned');
    expect(two).not.toContain('Unassigned');
    // A cut list may lack the oldest: no "oldest".
    expect(await incidents(25, true, [item('i1', 5, 'Minh')])).not.toContain('oldest');
    const f = await open({ overview: () => of(summary({ uptime: { ratio: null, from: ago(1), to: ago(0), services: 1, knownSeconds: 10 } })) });
    expect(text(q(f, 'number-incidents'))).toContain('None open');
    expect(text(q(f, 'number-uptime'))).toContain('—');
    expect(text(q(f, 'number-uptime'))).toContain('Not enough history yet');
  });

  it('cuts the attention list at five and links the rest', async () => {
    const f = await open({ health: () => page(['a', 'b', 'c', 'd', 'e', 'f'].map(n => svc(n, 'Degraded'))), allAlerts: () => page([alert('1')]) });
    expect(el(f).querySelectorAll('[data-testid="attention-row"]').length).toBe(5);
    const more = el(f).querySelector('.jc-more')!;
    expect(text(more)).toContain('The most urgent first. 2 more:');
    expect(Array.from(more.querySelectorAll('a')).map(a => a.getAttribute('href'))).toEqual(['/services?state=Degraded', '/alerts?state=firing']);
  });

  it('says nothing needs attention when nothing does', async () => {
    const f = await open();
    expect(text(q(f, 'attention'))).toContain('Nothing needs your attention.');
    expect(text(q(f, 'overview-status'))).toContain('The only service is healthy');
  });

  it('every row stale is the stale status line', async () => {
    const f = await open({ health: () => page([svc('a', 'Healthy', { stale: true }), svc('b', 'Critical', { stale: true })]) });
    expect(q(f, 'overview-status')!.getAttribute('role')).toBe('status');
    expect(text(q(f, 'overview-status'))).toContain('Health data is stale');
    expect(text(q(f, 'overview-status'))).toContain('Counts may be out of date.');
  });

  it('renders names from telemetry as text, cut by CSS with the full text as a title', async () => {
    const name = `<b>x</b>&amp;"‮\n${'n'.repeat(200)}`;
    const f = await open({
      health: () => page([svc(name, 'Critical')]),
      allAlerts: () => page([alert('1', { rule: '<img src=x onerror=alert(1)>' })]),
    });
    expect(el(f).querySelector('b, img')).toBeNull();
    const title = el(f).querySelector<HTMLElement>('[data-testid="attention-row"] strong')!;
    expect(title.textContent).toBe(`${name} · critical`);
    expect(title.getAttribute('title')).toBe(`${name} · critical`);
    expect(title.classList).toContain('jc-ov-cut');
    expect(q(f, 'overview-status')!.textContent).toContain(name);
    expect(text(q(f, 'attention'))).toContain('Alert: <img src=x onerror=alert(1)> on host db-1');
  });
});

describe('Overview page: health bar and chart', () => {
  it('draws only the states with services, each linking to its list with the environment kept', async () => {
    setup({ ...base, health: () => page([svc('a', 'Healthy'), svc('b', 'Healthy'), svc('c', 'Degraded')]) });
    env.set('production');
    const f = TestBed.createComponent(OverviewPage);
    await flush(f);
    const segments = Array.from(el(f).querySelectorAll<HTMLAnchorElement>('.jc-hbar a'));
    expect(segments.map(s => s.dataset['state'])).toEqual(['Healthy', 'Degraded']);
    expect(segments.map(s => s.getAttribute('href'))).toEqual(['/services?env=production&state=Healthy', '/services?env=production&state=Degraded']);
    expect(segments[0].getAttribute('aria-label')).toBe('2 healthy');
    expect(el(f).querySelector('.jc-hbar-legend li')!.textContent!.trim()).toBe('2 healthy'); // the count and the word apart
    expect(text(q(f, 'overview-scope'))).toContain('production · updated');
  });

  it('gives the chart the 24 hours as they came, the releases as markers, and the caption', async () => {
    const f = await open({
      health: () => page([svc('api', 'Healthy')]),
      overview: () => of(summary({ alertsPerHour: hours({ 22: 2 }) })),
      releases: () => of({ items: [{ id: 'r', serviceId: 'id-api', environment: 'production', fromVersion: '1.4', toVersion: '<i>1.5</i>', startedAt: ago(45), completedAt: null,
        instancesOnNew: 1, instancesTotal: 1, state: 'complete' }], truncated: false }),
    });
    const chart = f.debugElement.query(By.directive(Chart)).componentInstance as Chart;
    const fired = chart.series()[0].points;
    expect(fired.length).toBe(24);
    // The server's UTC hours, untouched: the chart writes them in the viewer's zone (a UTC+05:30 viewer reads hh:30).
    expect(fired.map(p => p.at)).toEqual(hours().map(h => h.hour));
    expect(fired[22].value).toBe(2);
    expect(chart.markers()).toEqual([{ at: ago(45), kind: 'Deployment', label: '<i>1.5</i> of api' }]);
    expect(el(f).querySelector('i')).toBeNull();
    expect(text(q(f, 'chart-caption'))).toMatch(/^2 alerts fired, the latest .+ ago\. Release <i>1\.5<\/i> of api went out 45 min ago\.$/);
  });
});

describe('Overview page: failures', () => {
  it('/overview 503: load errors on the incidents and uptime cards and the chart; health and alerts still shown', async () => {
    const f = await open({ overview: fail(503) });
    expect(errors(f).length).toBe(3);
    for (const id of ['number-incidents', 'number-uptime', 'alerts-chart']) expect(q(f, id)!.querySelector('[data-testid="load-error"]')).not.toBeNull();
    expect(text(q(f, 'number-incidents'))).toContain('Platform database unavailable');
    expect(text(q(f, 'overview-status'))).toContain('The only service is healthy');
    expect(text(q(f, 'number-firing'))).toContain('Nothing firing');
  });

  it('/overview 404 (an API before 2.2): "—" and no error', async () => {
    const f = await open({ overview: fail(404) });
    expect(errors(f).length).toBe(0);
    expect(text(q(f, 'number-incidents'))).toContain('—');
    expect(text(q(f, 'number-uptime'))).toContain('—');
    expect(q(f, 'alerts-chart')).toBeNull();
  });

  it('health failing is one load error, with no counts and no all-good sentence; Retry recovers', async () => {
    let failing = true;
    const f = await open({ health: () => (failing ? fail(500)() : page([svc('a', 'Healthy')])) });
    expect(errors(f).length).toBe(1);
    expect(text(errors(f)[0])).toContain("Couldn't load service health");
    expect(text(el(f))).not.toContain('secret detail');
    expect(text(el(f))).not.toContain('healthy');
    expect(text(el(f))).not.toContain('Nothing needs your attention');
    failing = false;
    errors(f)[0].querySelector<HTMLButtonElement>('[data-testid="load-error-retry"]')!.click();
    await flush(f);
    expect(calls['health']).toBe(2);
    expect(errors(f).length).toBe(0);
    expect(text(q(f, 'overview-status'))).toContain('The only service is healthy');
  });

  it('alerts failing marks only the firing card; the status says nothing about alerts', async () => {
    const f = await open({ health: () => page([svc('a', 'Healthy')]), allAlerts: fail(500) });
    expect(errors(f).length).toBe(1);
    expect(q(f, 'number-firing')!.querySelector('[data-testid="load-error"]')).not.toBeNull();
    expect(text(el(f))).not.toContain('Nothing firing');
    expect(text(q(f, 'overview-status'))).not.toContain('No alerts are firing');
    expect(text(q(f, 'overview-status'))).not.toContain('healthy');
    expect(text(q(f, 'overview-status'))).toContain('No service needs attention');
  });

  it('a late answer for the previous environment is never shown', async () => {
    const answers: Record<string, Subject<unknown>> = { '': new Subject(), staging: new Subject() };
    setup({ ...base, health: (q: { environment: string }) => answers[q.environment] });
    const f = TestBed.createComponent(OverviewPage);
    // Not whenStable: a read still pending keeps the page unstable.
    const tick = async () => { f.detectChanges(); await new Promise(r => setTimeout(r)); f.detectChanges(); };
    await tick();
    env.set('staging');
    await tick();
    answers[''].next({ items: [svc('old', 'Critical')], nextCursor: null });
    answers[''].complete();
    await tick();
    expect(text(el(f))).not.toContain('old');
    answers['staging'].next({ items: [svc('new', 'Degraded')], nextCursor: null });
    answers['staging'].complete();
    await tick();
    expect(text(q(f, 'overview-status'))).toContain('new is degraded');
  });

  it('a first run is the waiting card, with no numbers', async () => {
    const f = await open({ health: () => page([]) });
    expect(text(q(f, 'overview-first-run'))).toContain('Waiting for first telemetry (about 2 min)');
    expect(q(f, 'number-healthy')).toBeNull();
  });
});

@Component({ selector: 'test-slo', template: `<p data-testid="slo-card">SLO {{ environment() }}</p>` })
class SloCard { readonly environment = input(''); readonly range = input(''); }

describe('Overview page: the overview-number slot', () => {
  const library = (component: () => Promise<unknown>): ObservabilityConsoleModule =>
    ({ name: 'core', routes: [], overviewNumbers: [{ key: 'slo', order: 1, component: component as never }] });

  it('replaces the uptime card', async () => {
    const f = await open({}, { modules: [library(() => Promise.resolve(SloCard))] });
    await flush(f);
    expect(q(f, 'slo-card')).not.toBeNull();
    expect(q(f, 'number-uptime')).toBeNull();
  });

  it('falls back to the core card when it fails to load', async () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    const f = await open({}, { modules: [library(() => Promise.reject(new Error('chunk')))] });
    await flush(f);
    expect(q(f, 'slo-card')).toBeNull();
    expect(text(q(f, 'number-uptime'))).toContain('Service uptime, 30 days');
    warn.mockRestore();
  });
});

describe('Overview page: platform summary', () => {
  const operator = of({ id: 't1', canOperate: true });

  it('a viewer has none and asks for no /platform/overview', async () => {
    const f = await open({ platformOverview: () => of(platform) });
    expect(q(f, 'platform-summary')).toBeNull();
    expect(calls['platformOverview']).toBeUndefined();
    expect(calls['tenantGet']).toBeUndefined();
  });

  it('an operator\'s is open with its rows, "Hide details" folds it in place, and it links to the Platform page', async () => {
    const f = await open({ platformOverview: () => of(platform) }, { tenant: operator });
    const box = q(f, 'platform-summary')!;
    expect(text(box.querySelector('h2'))).toBe('Platform OK');
    const toggle = q(f, 'platform-summary-toggle')!;
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(box.querySelector<HTMLElement>('#jc-psum-rows')!.hidden).toBe(false);
    expect(text(box)).toContain('Health and rules engine');
    expect(text(toggle)).toBe('Hide details');
    expect(q(f, 'open-platform')!.getAttribute('href')).toBe('/platform');
    toggle.click();
    await flush(f);
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(box.querySelector<HTMLElement>('#jc-psum-rows')!.hidden).toBe(true);
    expect(text(toggle)).toBe('Show details');
  });

  it('is hidden on a 403 (a role taken away)', async () => {
    const f = await open({ platformOverview: fail(403) }, { tenant: operator });
    expect(q(f, 'platform-summary')).toBeNull();
    expect(errors(f).length).toBe(0);
  });

  it('a failed read shows the error with no "Hide details", as there is nothing to hide', async () => {
    const f = await open({ platformOverview: fail(500) }, { tenant: operator });
    expect(q(f, 'platform-summary')!.querySelector('[data-testid="load-error"]')).not.toBeNull();
    expect(q(f, 'platform-summary-toggle')).toBeNull();
  });

  const instance = (name: string, state: string) => ({ id: name, name, state, lastSuccessAt: ago(1) });
  const withModules = (names: string[]) => () => of({ items: BUILTIN_MODULES.filter(m => names.includes(m.name)) });

  it('has a row per integration instance when the module is installed', async () => {
    const f = await open({ platformOverview: () => of(platform), modules: withModules(['core', 'integrations']),
      tenantGet: () => page([instance('<b>prom</b>', 'Enabled'), instance('k8s', 'Failed'), instance('old-jira', 'Disabled')]) }, { tenant: operator });
    const box = q(f, 'platform-summary')!;
    expect(text(box.querySelector('h2'))).toBe('1 integration failing');
    // A disabled instance is in neither the header's count nor the rows.
    expect(box.querySelectorAll('.jc-psum-row').length).toBe(3 + 2);
    expect(text(box)).not.toContain('old-jira');
    expect(text(box)).toContain('<b>prom</b>');
    expect(box.querySelector('b')).toBeNull();
  });

  it('reads "Platform OK" with no integration rows when the module is absent or refuses', async () => {
    let f = await open({ platformOverview: () => of(platform), modules: withModules(['core']), tenantGet: () => page([instance('k8s', 'Enabled')]) }, { tenant: operator });
    expect(text(q(f, 'platform-summary')!.querySelector('h2'))).toBe('Platform OK');
    expect(text(q(f, 'platform-summary'))).not.toContain('k8s');
    f = await open({ platformOverview: () => of(platform), modules: withModules(['core', 'integrations']), tenantGet: fail(403) }, { tenant: operator });
    expect(text(q(f, 'platform-summary')!.querySelector('h2'))).toBe('Platform OK');
    expect(errors(f).length).toBe(0);
  });
});
