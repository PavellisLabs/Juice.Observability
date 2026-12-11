import { ChangeDetectionStrategy, Component, Injector, runInInjectionContext, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { OAuthService } from 'angular-oauth2-oidc';
import {
  ConsoleRoles, InlineConfirm, KeyValueTable, NeedsRole, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, TimePipe, TimeText, ValuePipe,
  formatSpan, formatTime, formatValue, templateUnit,
} from '@juice-js/observability';
import { canAdmin, canOperate } from './core/can-admin';
import { settings } from './core/settings';

function jwt(payload: object): string {
  const b64 = (o: object) => btoa(JSON.stringify(o)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  return `${b64({ alg: 'none' })}.${b64(payload)}.sig`;
}

describe('formatTime', () => {
  beforeEach(() => { vi.useFakeTimers(); vi.setSystemTime(new Date('2026-12-01T10:00:00Z')); });
  afterEach(() => vi.useRealTimers());

  it('shows the zone, 24 hours and no year for this year', () => {
    expect(formatTime('2026-11-30T13:48:50.0000000+00:00', 'minute', 'UTC')).toBe('Nov 30, 13:48 UTC');
    expect(formatTime('2026-11-30T13:48:50.0000000+00:00', 'minute', 'Asia/Bangkok')).toBe('Nov 30, 20:48 GMT+7');
    expect(formatTime('2026-11-30T13:48:50.0000000+00:00', 'second', 'UTC')).toBe('Nov 30, 13:48:50 UTC');
  });

  it('Z and +00:00 are the same instant', () => {
    expect(formatTime('2026-11-30T13:48:50Z', 'second', 'UTC')).toBe(formatTime('2026-11-30T13:48:50+00:00', 'second', 'UTC'));
  });

  it('reads a +05:45 offset and 0, 3 and 9 fraction digits', () => {
    expect(formatTime('2026-11-30T20:00:10+05:45', 'second', 'UTC')).toBe('Nov 30, 14:15:10 UTC');
    expect(formatTime('2026-11-30T13:48:50Z', 'second', 'UTC')).toBe('Nov 30, 13:48:50 UTC');
    expect(formatTime('2026-11-30T13:48:50.123Z', 'second', 'UTC')).toBe('Nov 30, 13:48:50 UTC');
    expect(formatTime('2026-11-30T13:48:50.123456789Z', 'second', 'UTC')).toBe('Nov 30, 13:48:50 UTC');
  });

  it('shows the year when it is not this year', () => {
    expect(formatTime('2025-12-31T23:59:59Z', 'second', 'UTC')).toBe('Dec 31 2025, 23:59:59 UTC');
  });

  it('follows the daylight saving time of the zone (Europe/Berlin, last Sunday of October)', () => {
    expect(formatTime('2026-10-25T00:30:00Z', 'minute', 'Europe/Berlin')).toBe('Oct 25, 02:30 GMT+2');
    expect(formatTime('2026-10-25T01:30:00Z', 'minute', 'Europe/Berlin')).toBe('Oct 25, 02:30 GMT+1');
  });

  it('shows midnight as 00, not 24', () => {
    expect(formatTime('2026-11-30T00:05:00Z', 'minute', 'UTC')).toBe('Nov 30, 00:05 UTC');
  });

  it('empty is a dash; text that is not a whole timestamp is returned unchanged', () => {
    expect(formatTime(null)).toBe('—');
    expect(formatTime(undefined)).toBe('—');
    expect(formatTime('')).toBe('—');
    expect(formatTime('not a date')).toBe('not a date');
    expect(formatTime('<b>x</b>')).toBe('<b>x</b>');
    expect(formatTime('2026-11-30')).toBe('2026-11-30');
    expect(formatTime('2026-13-45T99:99:99Z')).toBe('2026-13-45T99:99:99Z');
    expect(formatTime('2026-11-30T13:48:50Z', 'minute', 'Not/AZone')).toBe('2026-11-30T13:48:50Z');
  });

  it('the pipe and jc-time render it as text, never as markup', () => {
    expect(new TimePipe().transform('2026-11-30T13:48:50Z', 'second')).toMatch(/^Nov 30, \d\d:\d\d:50 /);
    @Component({ imports: [TimeText], template: `<jc-time [at]="at" /><jc-time [at]="at" mode="relative" /><jc-time [at]="bad" />` })
    class Host { at = '2026-12-01T09:59:00Z'; bad = '<b>x</b>'; }
    const f = TestBed.createComponent(Host);
    f.detectChanges();
    const times = Array.from((f.nativeElement as HTMLElement).querySelectorAll('time'));
    expect(times[0].getAttribute('datetime')).toBe('2026-12-01T09:59:00Z');
    expect(times[0].getAttribute('title')).toMatch(/^Dec 1, \d\d:\d\d:00 /);
    expect(times[1].textContent).toBe('1 min ago');
    expect(times[1].getAttribute('title')).toBe(times[0].getAttribute('title'));
    expect(times[2].textContent).toBe('<b>x</b>');
    expect(times[2].querySelector('b')).toBeNull();
    expect(times[2].hasAttribute('datetime')).toBe(false);
  });
});

describe('templateUnit and formatValue', () => {
  it('maps every template to its unit', () => {
    for (const t of ['ErrorRate', 'DeliveryFailureRate', 'HostMemory', 'HostCpu', 'HostDisk']) expect(templateUnit(t)).toBe('ratio');
    expect(templateUnit('LatencyP95')).toBe('ms');
    for (const t of ['ThroughputAbsent', 'MediatorErrors', 'ConsumerFailures', 'IntegrationHealth']) expect(templateUnit(t)).toBe('count');
    expect(templateUnit('SloBurn')).toBe('burn');
    expect(templateUnit('MetricThreshold', 'By')).toBe('By');
    expect(templateUnit('MetricThreshold', null)).toBeNull();
    expect(templateUnit('MetricThreshold')).toBeNull();
    expect(templateUnit('Brand New')).toBeNull();
    expect(templateUnit('toString')).toBeNull();
  });

  it('formats a ratio as a percentage with 3 significant digits', () => {
    expect(formatValue(0.05, 'ratio')).toBe('5 %');
    expect(formatValue(0.49910873440285203, 'ratio')).toBe('49.9 %');
    expect(formatValue(1.5, 'ratio')).toBe('150 %');
    expect(formatValue(0, 'ratio')).toBe('0 %');
    expect(formatValue(-0, 'ratio')).toBe('0 %');
  });

  it('formats durations, bytes, counts, burn rates and other units', () => {
    expect(formatValue(1000, 'ms')).toBe('1.00 s');
    expect(formatValue(800, 'ms')).toBe('800 ms');
    expect(formatValue(1.5, 's')).toBe('1.50 s');
    expect(formatValue(2048, 'By')).toBe('2.0 KB');
    expect(formatValue(12345, 'count')).toBe('12,345');
    expect(formatValue(2.5678, 'count')).toBe('2.57');
    expect(formatValue(14.4, 'burn')).toBe('14.4×');
    expect(formatValue(3.456, '{charge}/s')).toBe('3.46 charge/s');
    expect(formatValue(12.3456, 'W')).toBe('12.3 W');
    expect(formatValue(5, 'ms')).toBe('5 ms');
    expect(formatValue(4.5678, null)).toBe('4.57');
    expect(formatValue(4.5678, '1')).toBe('4.57');
  });

  it('handles the edges: zero, negative, tiny, huge, and not-a-number', () => {
    expect(formatValue(0, null)).toBe('0');
    expect(formatValue(-0.003, null)).toBe('-0.003');
    expect(formatValue(1e-9, null)).toBe('0.000000001');
    expect(formatValue(1e12, null)).toBe('1,000,000,000,000');
    expect(formatValue(Number.NaN, 'ratio')).toBe('—');
    expect(formatValue(Infinity, 'ms')).toBe('—');
    expect(formatValue(-Infinity, null)).toBe('—');
    expect(formatValue(null, 'ratio')).toBe('—');
    expect(formatValue(undefined, 'By')).toBe('—');
    expect(new ValuePipe().transform(0.05, 'ratio')).toBe('5 %');
  });
});

describe('formatSpan', () => {
  it('reads a TimeSpan', () => {
    expect(formatSpan('00:02:00')).toBe('2 m 00 s');
    expect(formatSpan('00:00:00.5000000')).toBe('500 ms');
    expect(formatSpan('00:00:30')).toBe('30.00 s');
  });

  it('is a dash for anything else', () => {
    for (const bad of ['', null, undefined, 'P2M', 'abc', 5, {}]) expect(formatSpan(bad)).toBe('—');
  });

  it('counts the days of a day-prefixed span', () => {
    // 1 day 2 h 3 m 4 s = 93,784 s: formatDuration shows minutes and seconds.
    expect(formatSpan('1.02:03:04')).toBe('1563 m 04 s');
  });
});

describe('ConsoleRoles', () => {
  let token = '';
  function roles(claim = 'roles') {
    settings.auth.roleClaim = claim;
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [
        { provide: OAuthService, useValue: { getAccessToken: () => token } },
        { provide: OBSERVABILITY_CAN_ADMIN, useFactory: canAdmin },
        { provide: OBSERVABILITY_CAN_OPERATE, useFactory: canOperate },
      ],
    });
    return TestBed.inject(ConsoleRoles);
  }
  afterEach(() => { settings.auth.roleClaim = 'roles'; token = ''; });

  it('a viewer has neither role, an operator the operator role, an admin both', () => {
    const r = roles();
    token = jwt({ roles: ['viewer'] });
    expect([r.has('operator'), r.has('admin')]).toEqual([false, false]);
    token = jwt({ roles: ['operator'] });
    expect([r.has('operator'), r.has('admin')]).toEqual([true, false]);
    token = jwt({ roles: ['admin'] });
    expect([r.has('operator'), r.has('admin')]).toEqual([true, true]);
  });

  it('reads the claim as a string, an array, in any case; a missing claim or token is no role', () => {
    const r = roles();
    token = jwt({ roles: 'Operator' });
    expect(r.has('operator')).toBe(true);
    token = jwt({ roles: ['Viewer', 'ADMIN'] });
    expect(r.has('admin')).toBe(true);
    token = jwt({ sub: 'x' });
    expect(r.has('operator')).toBe(false);
    token = '';
    expect([r.has('operator'), r.has('admin')]).toEqual([false, false]);
    token = 'a.b.c';
    expect(r.has('operator')).toBe(false);
  });

  it('follows a custom role claim', () => {
    const r = roles('groups');
    token = jwt({ groups: ['operator'], roles: ['admin'] });
    expect([r.has('operator'), r.has('admin')]).toEqual([true, false]);
  });

  it('reads the token on every check: a refresh that drops the role is seen', () => {
    const r = roles();
    token = jwt({ roles: ['admin'] });
    expect(r.has('admin')).toBe(true);
    token = jwt({ roles: ['viewer'] });
    expect(r.has('admin')).toBe(false);
    expect(r.has('operator')).toBe(false);
  });

  it('says what the role is', () => {
    const r = roles();
    expect(r.reason('operator')).toBe('Needs the operator or admin role.');
    expect(r.reason('admin')).toBe('Needs the admin role.');
  });

  it('the hosts without a role source (the default tokens) hide nothing', () => {
    TestBed.resetTestingModule();
    expect(TestBed.inject(ConsoleRoles).has('admin')).toBe(true);
  });
});

describe('NeedsRole', () => {
  let granted: string[] = [];
  // Eager host: a host that is OnPush shows the new answer at its own next check, whatever the token did.
  @Component({
    changeDetection: ChangeDetectionStrategy.Eager,
    imports: [NeedsRole],
    template: `<button data-testid="act" disabled aria-describedby="why-act">Act</button><jc-needs-role role="operator" id="why-act" /><jc-needs-role role="admin" id="why-admin" />`,
  })
  class Host {}

  function render() {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({
      providers: [
        { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => granted.includes('operator') || granted.includes('admin') },
        { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => granted.includes('admin') },
      ],
    });
    const f = TestBed.createComponent(Host);
    f.detectChanges();
    return f;
  }

  it('renders the reason only for a missing role, under the id the button points at', () => {
    granted = ['viewer'];
    const el = render().nativeElement as HTMLElement;
    const notes = Array.from(el.querySelectorAll('[data-testid="needs-role"]'));
    expect(notes.map(n => n.textContent)).toEqual(['Needs the operator or admin role.', 'Needs the admin role.']);
    expect(el.querySelector('[data-testid="act"]')!.getAttribute('aria-describedby')).toBe(notes[0].id);
  });

  it('renders nothing for a role the user has', () => {
    granted = ['operator'];
    const el = render().nativeElement as HTMLElement;
    expect(Array.from(el.querySelectorAll('.jc-needs-role')).map(n => n.textContent)).toEqual(['Needs the admin role.']);
    granted = ['admin'];
    expect(((render().nativeElement) as HTMLElement).querySelector('.jc-needs-role')).toBeNull();
  });

  it('shows the reason again when the role is dropped while the page is open', () => {
    granted = ['admin'];
    const f = render();
    expect((f.nativeElement as HTMLElement).querySelector('.jc-needs-role')).toBeNull();
    granted = [];
    f.changeDetectorRef.markForCheck();   // a zoneless app re-checks a view something marked; the token itself marks nothing
    f.detectChanges();
    expect((f.nativeElement as HTMLElement).querySelectorAll('.jc-needs-role').length).toBe(2);
  });
});

describe('InlineConfirm', () => {
  @Component({
    imports: [InlineConfirm],
    template: `<jc-confirm label="End now" question="End this silence now?" confirmLabel="End it" testid="end" [busy]="busy()" [disabled]="off()"
      [describedBy]="'why'" (confirmed)="count = count + 1" />`,
  })
  class Host { busy = signal(false); off = signal(false); count = 0; }

  async function setup() {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideNoopAnimations()] });
    const f = TestBed.createComponent(Host);
    const el = f.nativeElement as HTMLElement;
    const flush = async () => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };
    await flush();
    const btn = (id: string) => el.querySelector<HTMLButtonElement>(`[data-testid="${id}"]`);
    return { f, el, btn, flush, host: f.componentInstance };
  }

  it('the first click opens the question, Keep closes it', async () => {
    const { btn, flush, host, el } = await setup();
    expect(btn('end')!.textContent).toContain('End now');
    expect(btn('end')!.getAttribute('aria-describedby')).toBe('why');
    expect(btn('end-confirm')).toBeNull();
    btn('end')!.click(); await flush();
    expect(el.textContent).toContain('End this silence now?');
    expect(btn('end-confirm')!.textContent).toContain('End it');
    expect(btn('end-keep')!.textContent).toContain('Keep');
    btn('end-keep')!.click(); await flush();
    expect(btn('end')).not.toBeNull();
    expect(btn('end-confirm')).toBeNull();
    expect(host.count).toBe(0);
  });

  it('a double click on confirm emits once', async () => {
    const { btn, flush, host } = await setup();
    btn('end')!.click(); await flush();
    const confirm = btn('end-confirm')!;
    confirm.click(); confirm.click();
    await flush();
    expect(host.count).toBe(1);
  });

  it('busy disables every button, and busy true then false closes it, so the next opening can confirm again', async () => {
    const { btn, flush, host } = await setup();
    btn('end')!.click(); await flush();
    btn('end-confirm')!.click();
    host.busy.set(true); await flush();
    expect(btn('end-confirm')!.disabled).toBe(true);
    expect(btn('end-keep')!.disabled).toBe(true);
    btn('end-confirm')!.click(); await flush();
    expect(host.count).toBe(1);
    host.busy.set(false); await flush();
    expect(btn('end-confirm')).toBeNull();
    expect(btn('end')!.disabled).toBe(false);
    btn('end')!.click(); await flush();
    btn('end-confirm')!.click(); await flush();
    expect(host.count).toBe(2);
  });

  it('the first button is disabled while busy and when disabled, and a disabled button never opens', async () => {
    const { btn, flush, host } = await setup();
    host.off.set(true); await flush();
    expect(btn('end')!.disabled).toBe(true);
    btn('end')!.click(); await flush();
    expect(btn('end-confirm')).toBeNull();
    host.off.set(false); host.busy.set(true); await flush();
    expect(btn('end')!.disabled).toBe(true);
  });

  it('closes when it becomes disabled while open', async () => {
    const { btn, flush, host } = await setup();
    btn('end')!.click(); await flush();
    host.off.set(true); await flush();
    expect(btn('end-confirm')).toBeNull();
  });

  it('destroyed mid-flight, it does not throw', async () => {
    const { f, btn, flush, host } = await setup();
    btn('end')!.click(); await flush();
    btn('end-confirm')!.click();
    host.busy.set(true); await flush();
    f.destroy();
    expect(() => host.busy.set(false)).not.toThrow();
    expect(() => TestBed.tick()).not.toThrow();
  });
});

describe('KeyValueTable times', () => {
  it('shows a whole ISO timestamp as a time with its zone; a date alone, a clock time and other text stay as they are', () => {
    @Component({ imports: [KeyValueTable], template: `<jc-kv [values]="values" />` })
    class Host {
      values = { a_iso: '2026-11-30T13:48:50.0000000+00:00', b_date: '2026-11-30', c_clock: '12:00', d_text: 'hello', e_html: '<i>x</i>' };
    }
    TestBed.resetTestingModule();
    const f = TestBed.createComponent(Host);
    f.detectChanges();
    const cell = (k: string) => Array.from((f.nativeElement as HTMLElement).querySelectorAll('tr')).find(r => r.querySelector('th')!.textContent === k)!.querySelector('td')!;
    expect(cell('a_iso').textContent).toMatch(/^\w{3} \d{1,2}( \d{4})?, \d\d:\d\d:50 \S+$/);
    expect(cell('a_iso').textContent).not.toContain('+00:00');
    expect(cell('b_date').textContent).toBe('2026-11-30');
    expect(cell('c_clock').textContent).toBe('12:00');
    expect(cell('d_text').textContent).toBe('hello');
    expect(cell('e_html').textContent).toBe('<i>x</i>');
    expect(cell('e_html').querySelector('i')).toBeNull();
  });

  it('a long key may break after its dots and underscores only (#442)', () => {
    @Component({ imports: [KeyValueTable], template: `<jc-kv [values]="values" />` })
    class Host { values = { 'http.response.status_code': '500' }; }
    TestBed.resetTestingModule();
    const f = TestBed.createComponent(Host);
    f.detectChanges();
    const th = (f.nativeElement as HTMLElement).querySelector('th')!;
    expect(th.textContent).toBe('http.response.status_code');
    expect(Array.from(th.querySelectorAll('wbr'), w => w.previousElementSibling!.textContent)).toEqual(['http.', 'response.', 'status_', 'code']);
  });
});

describe('token injection without an app', () => {
  it('canAdmin and canOperate build in an injection context', () => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [{ provide: OAuthService, useValue: { getAccessToken: () => jwt({ roles: ['operator'] }) } }] });
    runInInjectionContext(TestBed.inject(Injector), () => {
      expect(canAdmin()()).toBe(false);
      expect(canOperate()()).toBe(true);
    });
  });
});

describe('UX review format fixes', () => {
  beforeEach(() => { vi.useFakeTimers(); vi.setSystemTime(new Date('2026-12-01T10:00:00Z')); });
  afterEach(() => vi.useRealTimers());

  it('a zero duration reads "0 s"', () => {
    expect(formatSpan('00:00:00')).toBe('0 s');
    expect(formatValue(0, 's')).toBe('0 s');
    expect(formatValue(0, 'ms')).toBe('0 s');
  });

  it('millisecond precision keeps the fraction, in the cell and its title', () => {
    expect(formatTime('2026-11-30T13:48:50.1234567+00:00', 'millisecond', 'UTC')).toBe('Nov 30, 13:48:50.123 UTC');
    expect(formatTime('2026-11-30T13:48:50Z', 'millisecond', 'UTC')).toBe('Nov 30, 13:48:50.000 UTC');
    @Component({ imports: [TimeText], template: `<jc-time [at]="at" precision="millisecond" />` })
    class Host { at = '2026-12-01T09:59:00.042Z'; }
    const f = TestBed.createComponent(Host);
    f.detectChanges();
    const t = (f.nativeElement as HTMLElement).querySelector('time')!;
    expect(t.textContent).toMatch(/:00\.042 /);
    expect(t.getAttribute('title')).toMatch(/:00\.042 /);
  });

  it('a negative duration or size keeps its sign', () => {
    expect(formatValue(-2000, 'ms')).toBe('-2.00 s');
    expect(formatValue(-5000, 'By')).toBe('-4.9 KB');
    expect(formatValue(-0.5, 'ms')).toBe('-0.50 ms');
  });

  it('a future time says "in ..."', () => {
    @Component({ imports: [TimeText], template: `<jc-time [at]="a" mode="relative" /><jc-time [at]="b" mode="relative" /><jc-time [at]="c" mode="relative" />` })
    class Host { a = '2026-12-01T10:00:30Z'; b = '2026-12-01T10:05:00Z'; c = '2026-12-03T10:00:00Z'; }
    const f = TestBed.createComponent(Host);
    f.detectChanges();
    const texts = Array.from((f.nativeElement as HTMLElement).querySelectorAll('time')).map(t => t.textContent);
    expect(texts).toEqual(['in 30 s', 'in 5 min', 'in 2 d']);
  });
});
