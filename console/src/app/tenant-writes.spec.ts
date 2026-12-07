import { HttpErrorResponse, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Subject } from 'rxjs';
import { ApiService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { IncidentAssignmentApi } from '../../projects/juice-js/observability/src/lib/core/incident-assignment-api';
import { IntegrationsApi } from '../../projects/juice-js/observability/src/lib/core/integrations-api';

const TENANT = '0193f0aa-0000-7000-8000-0000000000a1';

/** The public tenant writes a module library uses (A4): the tenant the core resolved, the idempotency key, the headers and the errors, as the core's own writes have them. */
describe('ApiService tenant writes', () => {
  let http: HttpTestingController;
  let api: ApiService;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: 'https://obs.test', basePath: '/', notificationsLink: null } }],
    });
    http = TestBed.inject(HttpTestingController);
    api = TestBed.inject(ApiService);
  });

  /** Answers the one tenant lookup the writes wait for. */
  const signedIn = () => http.expectOne('https://obs.test/api/v1/tenants').flush({ items: [{ id: TENANT }], nextCursor: null });

  it('tenantPost posts under the caller\'s tenant with an Idempotency-Key and the body', () => {
    let result: unknown;
    api.tenantPost<{ ok: boolean }>('/correlation/merge', { a: 1 }).subscribe(r => (result = r));
    signedIn();
    const req = http.expectOne(`https://obs.test/api/v1/tenants/${TENANT}/correlation/merge`);
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({ a: 1 });
    expect(req.request.headers.get('Idempotency-Key')).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
    req.flush({ ok: true });
    expect(result).toEqual({ ok: true });
  });

  it('tenantPost keeps a key the caller names, and a new key for each call', () => {
    api.tenantPost('/x', {}, { 'Idempotency-Key': 'mine', 'X-Other': '1' }).subscribe();
    api.tenantPost('/y', {}).subscribe();
    api.tenantPost('/z', {}).subscribe();
    signedIn();
    const named = http.expectOne(`https://obs.test/api/v1/tenants/${TENANT}/x`);
    expect([named.request.headers.get('Idempotency-Key'), named.request.headers.get('X-Other')]).toEqual(['mine', '1']);
    const first = http.expectOne(`https://obs.test/api/v1/tenants/${TENANT}/y`).request.headers.get('Idempotency-Key');
    const second = http.expectOne(`https://obs.test/api/v1/tenants/${TENANT}/z`).request.headers.get('Idempotency-Key');
    expect(first).not.toEqual(second);
  });

  it('tenantPut and tenantDelete send under the tenant, with the headers given', () => {
    api.tenantPut('/things/a', { n: 2 }, { 'If-Match': '"v1"' }).subscribe();
    api.tenantDelete('/things/b').subscribe();
    signedIn();
    const put = http.expectOne(`https://obs.test/api/v1/tenants/${TENANT}/things/a`);
    expect([put.request.method, put.request.body, put.request.headers.get('If-Match'), put.request.headers.has('Idempotency-Key')]).toEqual(['PUT', { n: 2 }, '"v1"', false]);
    const del = http.expectOne(`https://obs.test/api/v1/tenants/${TENANT}/things/b`);
    expect(del.request.method).toBe('DELETE');
  });

  it('an error reaches the subscriber as the HttpErrorResponse the core\'s own writes give', () => {
    let error: unknown;
    api.tenantPost('/correlation/merge', {}).subscribe({ error: e => (error = e) });
    signedIn();
    http.expectOne(`https://obs.test/api/v1/tenants/${TENANT}/correlation/merge`).flush({ title: 'Conflict', status: 409 }, { status: 409, statusText: 'Conflict' });
    expect(error).toBeInstanceOf(HttpErrorResponse);
    expect((error as HttpErrorResponse).status).toBe(409);
    expect((error as HttpErrorResponse).error.title).toBe('Conflict');
  });

  it('refuses a path that does not start with "/" or holds a ".." segment, before any request', () => {
    const bad = ['x', '', 'correlation/merge', '//evil', '/a/../b', '/..', '/a/%2E%2e/b', '/a/..?x=1', '/a\\..\\b'];
    for (const path of bad) {
      expect(() => api.tenantGet(path), path).toThrow();
      expect(() => api.tenantPost(path, {}), path).toThrow();
      expect(() => api.tenantPut(path, {}), path).toThrow();
      expect(() => api.tenantDelete(path), path).toThrow();
    }
    http.expectNone('https://obs.test/api/v1/tenants');
    http.verify();
  });

  it('accepts a path with dots that is not a ".." segment', () => {
    api.tenantGet('/things/a..b/v1.2').subscribe();
    signedIn();
    http.expectOne(`https://obs.test/api/v1/tenants/${TENANT}/things/a..b/v1.2`).flush({});
  });

  it('a user with no tenant gets the core\'s own error, and nothing is sent', () => {
    let error: unknown;
    api.tenantPut('/x', {}).subscribe({ error: e => (error = e) });
    http.expectOne('https://obs.test/api/v1/tenants').flush({ items: [], nextCursor: null });
    expect((error as Error).message).toBe('Your account has no access to this deployment.');
    http.verify();
  });

  it('a write goes once to the tenant current when it was sent: a tenant emitted later neither cancels nor repeats it', () => {
    const tenant = new Subject<{ id: string }>();
    (api as unknown as { tenant$: unknown }).tenant$ = tenant.asObservable();
    api.tenantPut('/rules/r', { a: 1 }).subscribe();
    tenant.next({ id: 't1' });
    const first = http.expectOne('https://obs.test/api/v1/tenants/t1/rules/r');
    tenant.next({ id: 't2' });   // a switch while the write is in flight
    http.expectNone('https://obs.test/api/v1/tenants/t2/rules/r');
    expect(first.cancelled).toBe(false);
    first.flush({});
    http.verify();
  });
});

/** Every write of the library goes once, to the tenant current when it was sent. Reads (not covered here) keep following the tenant. */
describe('a tenant emitted mid-write neither cancels nor resends it', () => {
  let http: HttpTestingController;
  let tenant: Subject<{ id: string }>;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: 'https://obs.test', basePath: '/', notificationsLink: null } }],
    });
    http = TestBed.inject(HttpTestingController);
    tenant = new Subject<{ id: string }>();
    (TestBed.inject(ApiService) as unknown as { tenant$: unknown }).tenant$ = tenant.asObservable();
  });

  /** `start` subscribes the write; t1 is current, t2 is emitted while the request is in flight. */
  function check(start: () => { subscribe(): unknown }, method: string, path: string) {
    start().subscribe();
    tenant.next({ id: 't1' });
    const first = http.expectOne(`https://obs.test/api/v1/tenants/t1${path}`);
    expect(first.request.method).toBe(method);
    tenant.next({ id: 't2' });
    http.expectNone(`https://obs.test/api/v1/tenants/t2${path}`);
    expect(first.cancelled).toBe(false);
    first.flush({});
    http.verify();
  }

  const integrations = () => TestBed.inject(IntegrationsApi);

  it('acknowledge', () => check(() => TestBed.inject(ApiService).acknowledge('a1', 'seen'), 'POST', '/alerts/a1/acknowledgement'));
  it('assign', () => {
    const api = TestBed.inject(IncidentAssignmentApi);
    (api as unknown as { tenant: unknown }).tenant = tenant.asObservable();
    check(() => api.assign('i1', 'me'), 'PUT', '/incidents/i1/assignee');
  });

  const cases: [string, (api: IntegrationsApi) => { subscribe(): unknown }, string, string][] = [
    ['declareMapping', a => a.declareMapping('r1', 'Service' as never, 's1', null, 'v1'), 'PUT', '/integrations/external-refs/r1/mappings/declared/Service'],
    ['removeMapping', a => a.removeMapping('r1', 'Service' as never), 'DELETE', '/integrations/external-refs/r1/mappings/declared/Service'],
    ['putDestinations', a => a.putDestinations('i1', [], 'v1'), 'PUT', '/integrations/instances/i1/destinations'],
    ['create', a => a.create({} as never), 'POST', '/integrations/instances'],
    ['update', a => a.update('i1', {} as never, 'v1'), 'PUT', '/integrations/instances/i1'],
    ['delete', a => a.delete('i1', 'v1'), 'DELETE', '/integrations/instances/i1'],
    ['validate', a => a.validate('i1'), 'POST', '/integrations/instances/i1/validate'],
    ['enable', a => a.enable('i1'), 'POST', '/integrations/instances/i1/enable'],
    ['disable', a => a.disable('i1'), 'POST', '/integrations/instances/i1/disable'],
  ];
  for (const [name, call, method, path] of cases) {
    it(`integrations ${name}`, () => {
      const api = integrations();
      (api as unknown as { tenant: unknown }).tenant = tenant.asObservable();
      check(() => call(api), method, path);
    });
  }
});
