import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of, throwError } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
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

describe('load_error_block (UX audit: error states)', () => {
  // The Overview's own error states are in overview-page.spec.ts.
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
