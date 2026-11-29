import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { BehaviorSubject, EMPTY, Observable, of, throwError } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { DestinationsDto, IntegrationsApi } from '../../projects/juice-js/observability/src/lib/core/integrations-api';
import { InstanceDestinations, destinationBody, destinationErrors } from '../../projects/juice-js/observability/src/lib/pages/integration.page';

type Api = Record<string, (...args: never[]) => Observable<unknown>>;
type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };

const MARKUP = '<img src=x onerror="window.pwned=1"><b>bold</b><script>window.pwned=2</script>';

const LIST = (extra: Partial<DestinationsDto> = {}): DestinationsDto => ({
  destinations: [{ host: 'api.example.com', port: 443, internal: false, allowHttp: false }, { host: '10.1.2.3', port: 8080, internal: true, allowHttp: true }],
  etag: '"3"', ...extra,
});

const role = { admin: true };

function setup(api: Api, admin = true) {
  role.admin = admin;
  const tenant = new BehaviorSubject({ id: 't1' });
  const calls: Record<string, unknown[][]> = {};
  const fake = new Proxy({}, {
    get: (_, name: string) => (...args: unknown[]) => {
      (calls[name] ??= []).push(args);
      return (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY;
    },
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: IntegrationsApi, useValue: fake },
      { provide: ApiService, useValue: new Proxy({}, { get: (_, n) => (n === 'tenant$' ? tenant : () => EMPTY) }) },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => role.admin },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  return calls;
}

const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const q = (f: Fx, testid: string) => f.nativeElement.querySelector(`[data-testid="${testid}"]`) as HTMLElement | null;
const all = (f: Fx, testid: string) => Array.from(f.nativeElement.querySelectorAll(`[data-testid="${testid}"]`)) as HTMLElement[];

async function open(api: Api, admin = true) {
  const calls = setup(api, admin);
  const fixture = TestBed.createComponent(InstanceDestinations);
  fixture.componentRef.setInput('instanceId', 'i1');
  fixture.componentRef.setInput('tag', '"3"');
  await flush(fixture);
  return { fixture, calls };
}

const type = (el: HTMLElement, value: string) => { (el as HTMLInputElement).value = value; el.dispatchEvent(new Event('input')); };

describe('integration destinations (I3)', () => {
  it('destinations_panel_admin_edit_viewer_read_412_reload', async () => {
    // A viewer reads the list and gets no edit control.
    const viewer = await open({ destinations: () => of(LIST()) }, false);
    expect(all(viewer.fixture, 'destination-row').length).toBe(2);
    expect(q(viewer.fixture, 'destinations-edit')).toBeNull();
    expect(q(viewer.fixture, 'destinations-readonly')).not.toBeNull();

    // An admin edits: adds a row, saves the whole list with the etag it read.
    const put = (id: string, body: unknown, etag: string) => of(LIST({ etag: '"4"' }));
    const { fixture, calls } = await open({ destinations: () => of(LIST()), putDestinations: put as never });
    q(fixture, 'destinations-edit')!.click();
    await flush(fixture);
    q(fixture, 'destination-add')!.click();
    await flush(fixture);
    const rows = all(fixture, 'destination-edit-row');
    expect(rows.length).toBe(3);
    type(rows[2].querySelector('[data-testid="destination-host-input"]') as HTMLElement, 'Hooks.Example.com');
    type(rows[2].querySelector('[data-testid="destination-port-input"]') as HTMLElement, '');
    await flush(fixture);
    q(fixture, 'destinations-save')!.click();
    await flush(fixture);
    expect(calls['putDestinations'].length).toBe(1);
    const [id, sent, etag] = calls['putDestinations'][0] as [string, unknown[], string];
    expect(id).toBe('i1');
    expect(etag).toBe('"3"');
    expect(sent).toEqual([
      { host: 'api.example.com', port: 443, internal: false, allowHttp: false }, { host: '10.1.2.3', port: 8080, internal: true, allowHttp: true },
      { host: 'Hooks.Example.com', port: 443, internal: false, allowHttp: false },
    ]);
    // Saved: the editor closes.
    expect(q(fixture, 'destination-edit-row')).toBeNull();

    // A 412 says to reload, saves nothing more, and reload reads the list again and closes the editor.
    const stale = await open({ destinations: () => of(LIST()), putDestinations: () => throwError(() => ({ status: 412 })) });
    q(stale.fixture, 'destinations-edit')!.click();
    await flush(stale.fixture);
    q(stale.fixture, 'destinations-save')!.click();
    await flush(stale.fixture);
    expect(q(stale.fixture, 'destinations-stale')).not.toBeNull();
    const reads = stale.calls['destinations'].length;
    q(stale.fixture, 'destinations-reload')!.click();
    await flush(stale.fixture);
    expect(q(stale.fixture, 'destinations-stale')).toBeNull();
    expect(q(stale.fixture, 'destination-edit-row')).toBeNull();
    expect(stale.calls['destinations'].length).toBeGreaterThan(reads);

    // A 400 shows the server's words for the row.
    const bad = await open({
      destinations: () => of(LIST()),
      putDestinations: () => throwError(() => ({ status: 400, error: { errors: { 'destinations[1].host': ['wildcards are not allowed: list each host'] } } })),
    });
    q(bad.fixture, 'destinations-edit')!.click();
    await flush(bad.fixture);
    q(bad.fixture, 'destinations-save')!.click();
    await flush(bad.fixture);
    expect(q(bad.fixture, 'destinations-save-error')!.textContent).toContain('destinations[1].host: wildcards are not allowed');
    expect(all(bad.fixture, 'destination-edit-row').length).toBe(2);
  });

  it('host_text_rendered_by_interpolation', async () => {
    const hostile = LIST({ destinations: [{ host: MARKUP, port: 443, internal: false, allowHttp: false }] });
    const { fixture } = await open({ destinations: () => of(hostile) });
    expect(q(fixture, 'destination-host')!.textContent).toBe(MARKUP);
    expect(fixture.nativeElement.querySelector('img, script, b')).toBeNull();
    // And in the editor, as a value.
    q(fixture, 'destinations-edit')!.click();
    await flush(fixture);
    expect((q(fixture, 'destination-host-input') as HTMLInputElement).value).toBe(MARKUP);
    expect(fixture.nativeElement.querySelector('img, script, b')).toBeNull();
    expect((window as unknown as { pwned?: number }).pwned).toBeUndefined();
  });

  it('request_body_defaults_port_and_keeps_http_to_internal', () => {
    expect(destinationBody([{ host: ' a.example.com ', port: '', internal: false, allowHttp: true }, { host: 'b', port: '8443', internal: true, allowHttp: true }, { host: 'c', port: 'x', internal: false, allowHttp: false }]))
      .toEqual([{ host: 'a.example.com', port: 443, internal: false, allowHttp: false }, { host: 'b', port: 8443, internal: true, allowHttp: true }, { host: 'c', port: 0, internal: false, allowHttp: false }]);
    expect(destinationErrors({ error: { errors: { 'destinations[0].port': ['is 1 to 65535'] } } })).toEqual(['destinations[0].port: is 1 to 65535']);
  });
});
