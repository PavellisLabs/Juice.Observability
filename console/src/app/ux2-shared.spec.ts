import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { FormsModule } from '@angular/forms';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import {
  Chart, DurationInput, NeedsRole, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, PageHeader, SeverityBadge, consoleFont, evidenceRows, formatUnit, humanise, provideJuiceObservability, templateLabel,
} from '@juice-js/observability';
import { PageHeader as LayoutPageHeader } from '@juice-js/layout';
import { ThemeService } from '@juice-js/ui/theme';
import { settle } from './modules/testing';

const TEMPLATE_KEYS = ['ErrorRate', 'LatencyP95', 'ThroughputAbsent', 'DeliveryFailureRate', 'HostMemory', 'HostCpu', 'HostDisk', 'MediatorErrors', 'ConsumerFailures',
  'MetricThreshold', 'SloBurn', 'IntegrationHealth'];

describe('formatUnit', () => {
  it('drops UCUM braces and reads the common units', () => {
    expect(formatUnit('{charge}/s')).toBe('charge/s');
    expect(formatUnit('{request}')).toBe('requests');
    expect(formatUnit('{requests}')).toBe('requests');
    expect(formatUnit('1')).toBe('');
    expect(formatUnit('By/s')).toBe('B/s');
    expect(formatUnit('%')).toBe('%');
    expect(formatUnit('')).toBe('');
    expect(formatUnit(null)).toBe('');
    expect(formatUnit(undefined)).toBe('');
  });
  it('returns markup as text and keeps a long unit whole', () => {
    expect(formatUnit('<b>{x}</b>')).toBe('<b>x</b>');
    const long = 'u'.repeat(200);
    expect(formatUnit(long)).toBe(long);
    expect(formatUnit('{a}\u0007')).toBe('as');
  });
});

describe('templateLabel and humanise', () => {
  it('names every template', () => {
    const labels = TEMPLATE_KEYS.map(templateLabel);
    expect(labels).toContain('Error rate');
    expect(templateLabel('LatencyP95')).toBe('Latency (p95)');
    expect(templateLabel('ThroughputAbsent')).toBe('Traffic stopped');
    expect(templateLabel('HostCpu')).toBe('Host CPU');
    expect(templateLabel('SloBurn')).toBe('SLO burn rate');
    expect(templateLabel('MetricThreshold')).toBe('Metric threshold');
    for (const l of labels) expect(l).not.toMatch(/^[A-Z][a-z]+[A-Z]/);
    expect(new Set(labels).size).toBe(TEMPLATE_KEYS.length);
  });
  it('humanises an unknown template, and a prototype name', () => {
    expect(templateLabel('SomethingNew')).toBe('Something new');
    expect(templateLabel('constructor')).toBe('Constructor');
    expect(templateLabel('')).toBe('—');
  });
  it('humanise reads camelCase, digits, underscores and capitals', () => {
    expect(humanise('recoveryThreshold')).toBe('Recovery threshold');
    expect(humanise('p95Latency')).toBe('P95 latency');
    expect(humanise('uses_queue')).toBe('Uses queue');
    expect(humanise('ABC')).toBe('ABC');
    expect(humanise('HTTPServer')).toBe('HTTP server');
    expect(humanise('')).toBe('—');
    expect(humanise('a\u0007b')).toBe('Ab');
    expect(humanise('<b>x</b>')).toBe('<b>x</b>');
  });
});

describe('evidenceRows', () => {
  const real = {
    template: 'ErrorRate', from: '2026-11-30T13:48:50.0000000+00:00', to: '2026-11-30T13:53:50.0000000+00:00', condition: 'Breach', samples: '12345',
    threshold: '0.05', recoveryThreshold: '0.03', thresholdSource: 'baseline', value: '0.0912345', metric: 'http.x', kind: 'Gauge', aggregation: 'Avg', filters: 'a=b', window: '00:02:00',
  };
  it('has a fixed order, then the rest A to Z', () => {
    expect(evidenceRows(real).map(r => r.key)).toEqual(
      ['template', 'condition', 'value', 'threshold', 'recoveryThreshold', 'window', 'from', 'to', 'aggregation', 'filters', 'kind', 'metric', 'samples', 'thresholdSource']);
  });
  it('shows plain labels and values, keeping the key', () => {
    const rows = Object.fromEntries(evidenceRows(real).map(r => [r.key, r]));
    expect(rows['template'].value).toBe('Error rate');
    expect(rows['recoveryThreshold'].label).toBe('Recovery threshold');
    expect(rows['threshold'].value).toBe('5 %');
    expect(rows['value'].value).toBe('9.12 %');
    expect(rows['window'].value).toBe('2 m 00 s');
    expect(rows['from'].value).toMatch(/Nov 30, .*:50/);
    expect(rows['samples'].value).toBe('12,345');
    expect(rows['condition'].value).toBe('Breach');
    expect(evidenceRows(real).map(r => r.value).join(' ')).not.toMatch(/\d\.\d{4,}/);
    expect(evidenceRows(real).map(r => r.label).join(' ')).not.toMatch(/[a-z][A-Z]/);
  });
  it('NaN is a dash, a metric threshold takes the metric unit, unknown keys are kept', () => {
    expect(evidenceRows({ template: 'ErrorRate', value: 'NaN' })[1].value).toBe('—');
    expect(evidenceRows({ template: 'MetricThreshold', value: '250', threshold: '200' }, 'ms').map(r => r.value)).toEqual(['Metric threshold', '250 ms', '200 ms']);
    const odd = evidenceRows({ 'weird<b>Key': '<i>v</i>', noData: 'NoData' }).map(r => ({ label: r.label, value: r.value }));
    expect(odd).toContainEqual({ label: 'Weird<b>key', value: '<i>v</i>' });
    expect(evidenceRows({})).toEqual([]);
  });
});

@Component({ imports: [SeverityBadge], template: `<jc-severity [severity]="s" />` })
class SeverityHost { s: string | null | undefined = null; }

describe('SeverityBadge', () => {
  function render(s: string | null | undefined) {
    TestBed.configureTestingModule({ providers: [provideNoopAnimations()] });
    const f = TestBed.createComponent(SeverityHost);
    f.componentInstance.s = s;
    f.detectChanges();
    const badge = (f.nativeElement as HTMLElement).querySelector('.jc-sev')!;
    return { text: badge.textContent!.trim(), cls: badge.className, icon: badge.querySelector('[data-testid="sev-icon"]')!.getAttribute('data-icon') };
  }
  afterEach(() => TestBed.resetTestingModule());

  it('maps each level to its tone and icon, case-insensitively', () => {
    expect(render('Critical')).toMatchObject({ cls: expect.stringContaining('jc-sev-critical'), icon: 'error', text: expect.stringContaining('Critical') });
    TestBed.resetTestingModule();
    expect(render('critical')).toMatchObject({ cls: expect.stringContaining('jc-sev-critical'), text: expect.stringContaining('critical') });
    TestBed.resetTestingModule();
    expect(render('Warning')).toMatchObject({ cls: expect.stringContaining('jc-sev-warning'), icon: 'warning' });
    TestBed.resetTestingModule();
    expect(render('Info')).toMatchObject({ cls: expect.stringContaining('jc-sev-info'), icon: 'info' });
  });
  it('shows other text and no severity neutrally', () => {
    const foo = render('Foo');
    expect(foo.cls).toContain('jc-sev-none');
    expect(foo.text).toContain('Foo');
    TestBed.resetTestingModule();
    expect(render(null).text).toContain('No severity');
    TestBed.resetTestingModule();
    expect(render('constructor').cls).toContain('jc-sev-none');
  });
});

@Component({ imports: [DurationInput, FormsModule], template: `<jc-duration label="Every" name="schedule" testid="d" [units]="units" [(ngModel)]="seconds" [disabled]="off" />` })
class DurationHost { seconds: number | null = null; units: ('s' | 'min' | 'h' | 'd')[] = ['s', 'min', 'h']; off = false; changes = 0; }

describe('DurationInput', () => {
  async function mount(seconds: number | null, tweak: (h: DurationHost) => void = () => {}) {
    TestBed.configureTestingModule({ providers: [provideNoopAnimations()] });
    const f = TestBed.createComponent(DurationHost);
    f.componentInstance.seconds = seconds;
    tweak(f.componentInstance);
    f.detectChanges();
    await f.whenStable();
    f.detectChanges();
    const el = f.nativeElement as HTMLElement;
    const input = () => el.querySelector<HTMLInputElement>('input[data-testid="d"]')!;
    const select = () => el.querySelector<HTMLSelectElement>('select.jc-duration-unit')!;
    const type = async (v: string) => { input().value = v; input().dispatchEvent(new Event('input')); f.detectChanges(); await f.whenStable(); f.detectChanges(); };
    const unit = async (u: string) => { select().value = u; select().dispatchEvent(new Event('change')); f.detectChanges(); await f.whenStable(); f.detectChanges(); };
    const error = () => el.querySelector('[data-testid="duration-error"]')?.textContent?.trim() ?? null;
    return { f, h: f.componentInstance, input, select, type, unit, error };
  }
  afterEach(() => TestBed.resetTestingModule());

  it('shows a value in the largest unit that divides it', async () => {
    for (const [seconds, text, unit] of [[120, '2', 'min'], [90, '90', 's'], [0, '0', 's'], [86_400, '24', 'h'], [3600, '1', 'h']] as const) {
      const m = await mount(seconds);
      expect([m.input().value, m.select().value]).toEqual([text, unit]);
      TestBed.resetTestingModule();
    }
    const d = await mount(86_400, h => { h.units = ['s', 'min', 'h', 'd']; });
    expect([d.input().value, d.select().value]).toEqual(['1', 'd']);
    TestBed.resetTestingModule();
    const empty = await mount(null);
    expect([empty.input().value, empty.select().value]).toEqual(['', 's']);
  });

  it('keeps the typed number when the unit changes', async () => {
    const m = await mount(null);
    await m.type('5');
    expect(m.h.seconds).toBe(5);
    await m.unit('min');
    expect(m.h.seconds).toBe(300);
    expect(m.input().value).toBe('5');
  });

  it('reads decimals, rounds, and does not drift through ngModel', async () => {
    const m = await mount(null);
    await m.unit('min');
    await m.type('1.5');
    expect(m.h.seconds).toBe(90);
    await m.type('0.1');
    expect(m.h.seconds).toBe(6);
    expect(m.input().value).toBe('0.1');
    expect(m.select().value).toBe('min');
  });

  it('turns an empty field into null and a bad one into null with its own error', async () => {
    const m = await mount(60);
    await m.type('');
    expect(m.h.seconds).toBeNull();
    expect(m.error()).toBeNull();
    for (const bad of ['-5', '1e400', 'abc', 'Infinity', '0x10']) {
      await m.type('7');
      expect(m.h.seconds).toBe(420);
      await m.type(bad);
      expect(m.h.seconds, bad).toBeNull();
      expect(m.error(), bad).toBe('Enter a number of minutes.');
      expect(m.input().getAttribute('aria-invalid')).toBe('true');
    }
    await m.type('3');
    expect(m.error()).toBeNull();
  });

  it('emits nothing when disabled', async () => {
    const m = await mount(120, h => { h.off = true; });
    expect(m.input().disabled).toBe(true);
    await m.type('9');
    await m.unit('s');
    expect(m.h.seconds).toBe(120);
  });

  it('carries the field name and the id of the message under it', async () => {
    const m = await mount(60);
    expect(m.input().getAttribute('data-field')).toBe('schedule');
    expect(m.input().name).toBe('schedule');
  });
});

describe('PageHeader', () => {
  it('is the layout component, re-exported (the Console no longer has its own)', () => {
    expect(PageHeader).toBe(LayoutPageHeader);
  });
  @Component({ imports: [PageHeader], template: `<jc-page-header title="Routes" subtitle="Who gets what" [crumbs]="[{ label: 'Alerts', link: ['/alerts'] }, { label: 'Notifications' }]"><button>Act</button></jc-page-header>` })
  class Host {}
  it('renders crumbs, one h1, the subtitle and the projected actions', () => {
    TestBed.configureTestingModule({ providers: [provideRouter([])] });
    const f = TestBed.createComponent(Host);
    f.detectChanges();
    const el = f.nativeElement as HTMLElement;
    // A div, not a <header>: inside the page's main it would be a second banner landmark (juice-layout 3.2).
    expect(el.querySelector('header')).toBeNull();
    expect(el.querySelectorAll('.jc-page-header h1.jc-page-title')).toHaveLength(1);
    expect(el.querySelector('h1')!.textContent).toBe('Routes');
    expect(el.querySelectorAll('.jc-crumb')).toHaveLength(2);
    expect(el.querySelector('a.jc-crumb')!.getAttribute('href')).toBe('/alerts');
    expect(el.querySelector('.jc-page-subtitle')!.textContent).toBe('Who gets what');
    expect(el.querySelector('.jc-page-header button')!.textContent).toBe('Act');
    expect(el.querySelector('[role="combobox"]')).toBeNull();
    TestBed.resetTestingModule();
  });
});

describe('Chart font', () => {
  it('consoleFont is the element\'s computed font-family', () => {
    const el = document.createElement('div');
    el.style.fontFamily = 'Roboto, sans-serif';
    document.body.appendChild(el);
    expect(consoleFont(el)).toBe(getComputedStyle(el).fontFamily);
    expect(consoleFont(el)).toContain('Roboto');
    el.remove();
  });

  it('the chart passes its host\'s font to echarts', async () => {
    vi.stubGlobal('ResizeObserver', class { observe() {} disconnect() {} unobserve() {} });
    TestBed.configureTestingModule({
      providers: [provideNoopAnimations(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]), provideJuiceObservability({ approvalCount: false })],
    });
    const f = TestBed.createComponent(Chart);
    document.body.appendChild(f.nativeElement);
    f.componentRef.setInput('series', [{ name: 's', points: [{ at: '2026-12-01T10:00:00Z', value: 1 }] }]);
    f.detectChanges();
    const host = f.nativeElement.querySelector('div.jc-chart') as HTMLElement;
    host.style.fontFamily = 'Fira Test, serif';
    for (let i = 0; i < 400 && !(f.componentInstance as unknown as { chart?: unknown }).chart; i++) { await new Promise(r => setTimeout(r, 50)); await settle(1); }
    const chart = (f.componentInstance as unknown as { chart?: { getOption(): { textStyle?: { fontFamily?: string } | { fontFamily?: string }[] } } }).chart;
    expect(chart).toBeTruthy();
    const ts = chart!.getOption().textStyle;
    expect((Array.isArray(ts) ? ts[0] : ts)?.fontFamily).toBe(getComputedStyle(host).fontFamily);
    expect(getComputedStyle(host).fontFamily).toContain('Fira Test');
    f.nativeElement.remove();
    vi.unstubAllGlobals();
    TestBed.resetTestingModule();
  }, 30_000);

  it('a theme change repaints with the CSS read again; a hover repaint reuses what was read (#373)', async () => {
    vi.stubGlobal('ResizeObserver', class { observe() {} disconnect() {} unobserve() {} });
    TestBed.configureTestingModule({
      providers: [provideNoopAnimations(), provideHttpClient(), provideHttpClientTesting(), provideRouter([]), provideJuiceObservability({ approvalCount: false })],
    });
    const f = TestBed.createComponent(Chart);
    document.body.appendChild(f.nativeElement);
    f.componentRef.setInput('series', [{ name: 's', points: [{ at: '2026-12-01T10:00:00Z', value: 1 }] }]);
    f.detectChanges();
    const host = f.nativeElement.querySelector('div.jc-chart') as HTMLElement;
    host.style.fontFamily = 'Before Test, serif';
    const component = f.componentInstance as unknown as { chart?: { getOption(): { textStyle: { fontFamily: string } | { fontFamily: string }[] } } };
    for (let i = 0; i < 400 && !component.chart; i++) { await new Promise(r => setTimeout(r, 50)); await settle(1); }
    // jsdom resolves no var(), so the font stands for the colours: both are read in the one step.
    const font = () => [component.chart!.getOption().textStyle].flat()[0].fontFamily;
    expect(font()).toContain('Before Test');

    host.style.fontFamily = 'After Test, serif';
    f.componentRef.setInput('highlight', '2026-12-01T10:00:00Z');
    f.detectChanges();
    await settle(1);
    expect(font(), 'a hover or highlight repaint keeps what was read').toContain('Before Test');

    const theme = TestBed.inject(ThemeService);
    theme.setMode(theme.resolved() === 'dark' ? 'light' : 'dark');
    f.detectChanges();
    await settle(1);
    expect(font(), 'a theme change reads it again').toContain('After Test');
    f.nativeElement.remove();
    vi.unstubAllGlobals();
    TestBed.resetTestingModule();
  }, 30_000);
});

@Component({ imports: [NeedsRole], template: `<jc-needs-role role="admin" id="why-a" /><jc-needs-role role="admin" [id]="'why-b'" />` })
class NeedsHost {}

describe('NeedsRole id', () => {
  it('puts the id on the reason span only, for a static and a bound id', () => {
    TestBed.configureTestingModule({ providers: [{ provide: OBSERVABILITY_CAN_ADMIN, useValue: () => false }, { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => false }] });
    const f = TestBed.createComponent(NeedsHost);
    f.detectChanges();
    const el = f.nativeElement as HTMLElement;
    for (const id of ['why-a', 'why-b']) {
      const owners = el.querySelectorAll(`[id="${id}"]`);
      expect(owners, id).toHaveLength(1);
      expect(owners[0].tagName.toLowerCase()).toBe('span');
    }
    TestBed.resetTestingModule();
  });
});
