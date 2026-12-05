import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of, throwError } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { OverviewPage } from '../../projects/juice-js/observability/src/lib/pages/overview.page';
import { ServicesPage } from '../../projects/juice-js/observability/src/lib/pages/services.page';
import { PlatformPanel } from '../../projects/juice-js/observability/src/lib/shared/platform-panel';
import { AlertsPage } from '../../projects/juice-js/observability/src/lib/pages/alerts.page';
import { SilencesPage } from '../../projects/juice-js/observability/src/lib/pages/silences.page';

// UX audit (high): a failed read is not an empty one. Overview showed "Internal error" above six "0 services" tiles, "Nothing firing." and
// "Every evaluated service is healthy." during an outage. Each panel now shows "Couldn't load <thing>" with Retry in place of what it would have shown.

type Calls = Record<string, number>;
type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;

const failure = () => throwError(() => new HttpErrorResponse({ status: 500, error: { title: 'Internal error', detail: 'password=hunter2 at Npgsql.Connector' } }));

function setup(api: Handlers, tenant: Observable<unknown> = EMPTY) {
  const calls: Calls = {};
  const fake = new Proxy({}, {
    get: (_, name: string) => name === 'tenant$' ? tenant : (...args: unknown[]) => {
      calls[name] = (calls[name] ?? 0) + 1;
      return (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY;
    },
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => true }, { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => true },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  return calls;
}

type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const errors = (f: Fx) => Array.from(f.nativeElement.querySelectorAll<HTMLElement>('[data-testid="load-error"]'));
const text = (f: Fx) => f.nativeElement.textContent ?? '';

const emptyPage = { items: [], nextCursor: null };
const healthRow = { subjectType: 'service', subjectId: 's1', subjectName: 'shop/orders', environment: 'production', state: 'Critical', stale: false, reasons: [], since: '2026-11-30T10:00:00Z' };

describe('load_error_block (UX audit: error states)', () => {
  it('overview_health_failure_shows_error_not_zero_tiles_or_all_good', async () => {
    setup({ health: failure, allAlerts: () => of(emptyPage) });
    const f = TestBed.createComponent(OverviewPage);
    await flush(f);

    expect(errors(f).length).toBe(1);
    expect(errors(f)[0].textContent).toContain("Couldn't load service health");
    expect(errors(f)[0].textContent).toContain('Internal error');
    expect(text(f)).not.toContain('hunter2');
    expect(errors(f)[0].querySelector('button')!.textContent).toContain('Retry');
    expect(f.nativeElement.querySelector('.jc-tile')).toBeNull();
    expect(text(f)).not.toContain('0 services');
    expect(text(f)).not.toContain('Every evaluated service is healthy');
    // The other panel's read worked, so it renders normally.
    expect(text(f)).toContain('Nothing firing.');
  });

  it('overview_alerts_failure_only_marks_the_alerts_panel', async () => {
    setup({ health: () => of({ items: [healthRow], nextCursor: null }), allAlerts: failure });
    const f = TestBed.createComponent(OverviewPage);
    await flush(f);

    expect(errors(f).length).toBe(1);
    expect(errors(f)[0].textContent).toContain("Couldn't load firing alerts");
    expect(text(f)).not.toContain('Nothing firing');
    expect(f.nativeElement.querySelectorAll('.jc-tile').length).toBe(6);
    expect(text(f)).toContain('shop/orders');
    expect(text(f)).not.toContain('Every evaluated service is healthy');
  });

  it('overview_retry_reads_again_and_recovers', async () => {
    let fail = true;
    const calls = setup({ health: () => fail ? failure() : of({ items: [{ ...healthRow, state: 'Healthy' }], nextCursor: null }), allAlerts: () => of(emptyPage) });
    const f = TestBed.createComponent(OverviewPage);
    await flush(f);
    expect(calls['health']).toBe(1);

    fail = false;
    errors(f)[0].querySelector<HTMLButtonElement>('[data-testid="load-error-retry"]')!.click();
    await flush(f);

    expect(calls['health']).toBe(2);
    expect(errors(f).length).toBe(0);
    expect(f.nativeElement.querySelectorAll('.jc-tile').length).toBe(6);
    expect(text(f)).toContain('Every evaluated service is healthy.');
  });

  it('overview_empty_sentences_only_after_a_successful_empty_load', async () => {
    setup({ health: () => of({ items: [], nextCursor: null }), allAlerts: () => of(emptyPage) });
    const f = TestBed.createComponent(OverviewPage);
    await flush(f);

    expect(errors(f).length).toBe(0);
    expect(text(f)).toContain('Nothing firing.');
    expect(text(f)).toContain('Waiting for first telemetry (about 2 min)');   // no service yet: not six zero cards and "healthy"
    expect(text(f)).not.toContain('Every evaluated service is healthy.');
  });

  it('services_failure_replaces_the_empty_row_and_retry_reloads', async () => {
    let fail = true;
    const calls = setup({ resources: () => fail ? failure() : of({ items: [], nextCursor: null }), health: () => of({ items: [], nextCursor: null }) });
    const f = TestBed.createComponent(ServicesPage);
    await flush(f);
    const first = Object.values(calls).reduce((a, b) => a + b, 0);

    expect(errors(f)[0].textContent).toContain("Couldn't load services");
    expect(text(f)).not.toContain('No services');

    fail = false;
    errors(f)[0].querySelector<HTMLButtonElement>('button')!.click();
    await flush(f);

    expect(Object.values(calls).reduce((a, b) => a + b, 0)).toBeGreaterThan(first);
    expect(errors(f).length).toBe(0);
    expect(text(f)).toContain('No services');
  });

  it('cursor_list_failure_shows_the_block_and_retry_reloads_the_first_page', async () => {
    let fail = true;
    const calls = setup({ alerts: () => fail ? failure() : of(emptyPage) });
    const f = TestBed.createComponent(AlertsPage);
    await flush(f);

    expect(errors(f)[0].textContent).toContain("Couldn't load alerts");
    expect(text(f)).not.toMatch(/No \w+ alerts/);

    fail = false;
    errors(f)[0].querySelector<HTMLButtonElement>('button')!.click();
    await flush(f);

    expect(calls['alerts']).toBe(2);
    expect(errors(f).length).toBe(0);
    expect(text(f)).toMatch(/No firing alerts/);
  });

  it('silences_failure_does_not_claim_every_alert_notifies', async () => {
    setup({ silences: failure });
    const f = TestBed.createComponent(SilencesPage);
    await flush(f);

    expect(errors(f)[0].textContent).toContain("Couldn't load silences");
    expect(text(f)).not.toContain('every matching alert notifies');
  });
});

describe('platform_panel_retry', () => {
  // The panel's one-second tick keeps the app unstable, so whenStable never settles: let the microtasks and the resource run instead.
  const settle = async (f: Fx) => { for (let i = 0; i < 4; i++) { f.detectChanges(); await new Promise(r => setTimeout(r, 10)); } };
  const overview = { status: 'ok', sampledAt: '2026-11-30T10:00:00Z', workers: [{ name: 'discovery', state: 'ok', level: 'ok', utilisation: null, lastPassEndedAt: null }], backlogs: [], ingestion: null, clickHouse: null, disk: null };

  it('first_read_fails_retry_asks_again_and_renders_the_figures', async () => {
    let fail = true;
    const calls = setup({ platformOverview: () => fail ? failure() : of(overview) }, of({ id: 't1', canOperate: true }));
    const f = TestBed.createComponent(PlatformPanel);
    await settle(f);
    expect(calls['platformOverview']).toBe(1);
    expect(errors(f)[0].textContent).toContain("Couldn't load platform status");

    fail = false;
    errors(f)[0].querySelector<HTMLButtonElement>('button')!.click();
    await settle(f);

    expect(calls['platformOverview']).toBe(2);
    expect(errors(f).length).toBe(0);
    expect(text(f)).toContain('Discovery');
  });

  it('retry_that_fails_again_shows_the_error_again', async () => {
    const calls = setup({ platformOverview: failure }, of({ id: 't1', canOperate: true }));
    const f = TestBed.createComponent(PlatformPanel);
    await settle(f);
    errors(f)[0].querySelector<HTMLButtonElement>('button')!.click();
    await settle(f);

    expect(calls['platformOverview']).toBe(2);
    expect(errors(f).length).toBe(1);
  });
});
