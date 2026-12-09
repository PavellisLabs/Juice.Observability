import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { EMPTY, Observable, expand, map, reduce, shareReplay, switchMap, take, tap } from 'rxjs';
import { OBSERVABILITY_OPTIONS } from './options';
import {
  AlertDetail, AlertNotifications, Alert, Application, IncidentDetail, IncidentEvent, IncidentSummary, Silence, DependencyEvidence, DependencyStatsPage, DeploymentEnvironment, Related, Timeline, Health, LogRecord, MetricInfo, Operation,
  Page, PlatformOverview, ResourceDetail, ResourceSummary, Rule, RulePreview, SearchHit, Series, ServiceStats, Tenant, TelemetryPage, Topology, Trace, TraceFindings,
  TraceSummary, SignalPack, ModulesResponse, EvidenceSectionsDto, AssessmentDto, BaselineBand, Release, ReleaseComparison, ComparisonWindow, OverviewSummary
} from './models';

/**
 * A random UUID v4 for `Idempotency-Key`. Not `crypto.randomUUID()`: browsers offer it only in a secure context (HTTPS or localhost), so it
 * throws on a Console opened over plain HTTP at the machine's address, as the local stack is. `getRandomValues` works everywhere.
 */
export function idempotencyKey(): string {
  const b = crypto.getRandomValues(new Uint8Array(16));
  b[6] = (b[6] & 0x0f) | 0x40;
  b[8] = (b[8] & 0x3f) | 0x80;
  const hex = Array.from(b, x => x.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

/**
 * The path of a module's own call under the caller's tenant: it must start with `/` and must not climb out of the tenant with a `..` segment (also written `%2e%2e`),
 * so a module can't reach another route by the path it builds. Throws before any request is made.
 */
export function tenantPath(path: string): string {
  if (typeof path !== 'string' || !path.startsWith('/') || path.startsWith('//')) throw new Error(`A tenant path starts with a single "/": ${path}`);
  if (path.split(/[/?#\\]/).some(segment => /^(\.|%2e){2}$/i.test(segment))) throw new Error(`A tenant path may not hold a ".." segment: ${path}`);
  return path;
}

export type Query =Record<string, string | number | boolean | string[] | null | undefined>;

/**
 * The Console's only backend: the Juice API (Console requirements §3). One deployment serves one tenant, the one the
 * signed-in user's token names.
 */
@Injectable({ providedIn: 'root' })
export class ApiService {
  private readonly http = inject(HttpClient);
  private readonly base = `${inject(OBSERVABILITY_OPTIONS).apiBase}/api/v1`;

  /** Set once a page has fetched the caller's tenant: the user is signed in, so background calls (a module library's badge, say) may start. */
  readonly tenantKnown = signal(false);

  /** The caller's tenant, fetched once. */
  readonly tenant$: Observable<Tenant> = this.http.get<Page<Tenant>>(`${this.base}/tenants`).pipe(
    map(page => {
      if (page.items.length === 0) throw new Error('Your account has no access to this deployment.');
      return page.items[0];
    }),
    tap(() => this.tenantKnown.set(true)),
    shareReplay(1),
  );

  /**
   * A read under the caller's tenant: `GET /api/v1/tenants/{tenant}{path}`. The one door a Console module library (a separate package) has to its own
   * endpoints (`/<module>/...`): the tenant is the caller's, never passed in. `null`, `undefined` and empty values are left out of the query.
   */
  tenantGet<T>(path: string, params?: Query): Observable<T> { return this.get<T>(tenantPath(path), params ?? {}); }

  /**
   * A change under the caller's tenant, for a Console module library: `POST /api/v1/tenants/{tenant}{path}` with the caller's bearer token and the tenant resolved
   * exactly as the core's own writes do. Carries an `Idempotency-Key` (a fresh one per call, unless `headers` names one), so a repeated click or a lost response
   * doesn't do it twice; an HTTP error reaches the subscriber as the same `HttpErrorResponse` the core's own writes give (the API's problem details in `error`).
   */
  tenantPost<T>(path: string, body?: unknown, headers: Record<string, string> = {}): Observable<T> {
    return this.send<T>('POST', tenantPath(path), body, { 'Idempotency-Key': idempotencyKey(), ...headers });
  }

  /** A replacing change under the caller's tenant: `PUT /api/v1/tenants/{tenant}{path}`, as {@link tenantPost} (no idempotency key: a PUT repeats safely; pass `If-Match` in `headers` when the endpoint needs it). */
  tenantPut<T>(path: string, body?: unknown, headers: Record<string, string> = {}): Observable<T> { return this.send<T>('PUT', tenantPath(path), body, headers); }

  /** A removal under the caller's tenant: `DELETE /api/v1/tenants/{tenant}{path}`, as {@link tenantPut}. */
  tenantDelete<T = void>(path: string, headers: Record<string, string> = {}): Observable<T> { return this.send<T>('DELETE', tenantPath(path), undefined, headers); }

  private get<T>(path: string, query: Query = {}): Observable<T> {
    let params = new HttpParams();
    for (const [key, value] of Object.entries(query)) {
      if (value === null || value === undefined || value === '') continue;
      for (const item of Array.isArray(value) ? value : [value]) params = params.append(key, String(item));
    }
    return this.tenant$.pipe(switchMap(t => this.http.get<T>(`${this.base}/tenants/${t.id}${path}`, { params })));
  }

  /**
   * A change. `Idempotency-Key` on what can be retried, so a repeated click or a lost response doesn't do it twice. It goes to the tenant current when it is sent, once:
   * a tenant emitted later does not cancel it and send it again to the new one (a read follows the tenant; a write must not).
   */
  private send<T>(method: 'POST' | 'PUT' | 'DELETE', path: string, body?: unknown, headers: Record<string, string> = {}): Observable<T> {
    return this.tenant$.pipe(take(1), switchMap(t => this.http.request<T>(method, `${this.base}/tenants/${t.id}${path}`, { body, headers })));
  }
  private once<T>(path: string, body: unknown): Observable<T> { return this.send<T>('POST', path, body, { 'Idempotency-Key': idempotencyKey() }); }

  /** Every page of a cursor-paged list (bounded: at most `maxPages` requests). */
  private all<T>(path: string, query: Query = {}, maxPages = 25): Observable<Page<T>> {
    let pages = 0;
    return this.get<Page<T>>(path, { ...query, limit: 200 }).pipe(
      expand(page => page.nextCursor && ++pages < maxPages ? this.get<Page<T>>(path, { ...query, limit: 200, cursor: page.nextCursor }) : EMPTY),
      reduce((all, page) => ({ items: [...all.items, ...page.items], nextCursor: page.nextCursor }), { items: [] as T[], nextCursor: null as string | null }),
    );
  }

  environments() { return this.get<Page<DeploymentEnvironment>>('/environments'); }
  applications() { return this.get<Page<Application>>('/applications', { limit: 200 }); }
  /** With `retired`, retired services too (the API leaves them out by default). */
  resources(type?: string, retired = false) { return this.all<ResourceSummary>('/resources', { type, retired: retired ? 'true' : null }); }
  /** Forgets a retired service and what discovery and health keep about it (admin). */
  forgetService(id: string) { return this.send<void>('DELETE', `/resources/${id}`); }
  resource(id: string) { return this.get<ResourceDetail>(`/resources/${id}`); }
  health(query: Query) { return this.all<Health>('/health', query); }
  topology(environment?: string | null) { return this.get<Topology>('/topology', { environment }); }
  /** The Overview's alerts per hour, open incidents and 30-day uptime (an API before 2.2 answers 404). */
  overview(environment?: string | null) { return this.get<OverviewSummary>('/overview', { environment }); }

  rules() { return this.get<Page<Rule>>('/rules', { limit: 200 }); }
  /** The deployment's signal packs: not a tenant's, so not under it. */
  signalPacks() { return this.http.get<SignalPack[]>(`${this.base}/signal-packs`); }
  createRule(definition: unknown) { return this.send<Rule>('POST', '/rules', definition); }
  /** A dry evaluation of a draft over the last 24 hours: writes nothing. */
  previewRule(definition: unknown) { return this.send<RulePreview>('POST', '/rules/preview', definition); }
  /** With the rule's etag, so a change made since it was read isn't overwritten. */
  updateRule(key: string, definition: unknown, etag: string) { return this.send<Rule>('PUT', `/rules/${key}`, definition, { 'If-Match': `"${etag}"` }); }

  /** The assessments of one subject (alert, service or incident), newest first. */
  assessments(target: string, subjectId: string) { return this.get<Page<AssessmentDto>>('/assessments', { target, subjectId, limit: 20 }); }
  /** A person's confirmation of one claim, by its index in the served list: `version` is the one read, sent as `If-Match` (412 when the assessment changed since). */
  confirmClaim(id: string, index: number, version: number) { return this.tenantPost<AssessmentDto>(`/assessments/${id}/claims/${index}/confirm`, null, { 'If-Match': `"${version}"` }); }

  silences(query: Query = {}) { return this.get<Page<Silence>>('/silences', { limit: 200, ...query }); }
  createSilence(body: unknown) { return this.once<Silence>('/silences', body); }
  cancelSilence(id: string) { return this.send<void>('DELETE', `/silences/${id}`); }

  incidents(query: Query = {}) { return this.get<Page<IncidentSummary>>('/incidents', { limit: 100, ...query }); }
  incident(id: string) { return this.get<IncidentDetail>(`/incidents/${id}`); }
  createIncident(body: unknown) { return this.once<IncidentSummary>('/incidents', body); }
  moveIncident(id: string, to: string, comment: string) { return this.once<IncidentSummary>(`/incidents/${id}/transitions`, { to, comment }); }
  addIncidentNote(id: string, text: string) { return this.once<IncidentEvent>(`/incidents/${id}/notes`, { text }); }
  removeIncidentAlert(id: string, alertId: string) { return this.send<void>('DELETE', `/incidents/${id}/alerts/${alertId}`); }
  /** The platform panel (operators and admins of this deployment; a viewer gets 403). Not under a tenant: the platform's own. */
  platformOverview(): Observable<PlatformOverview> { return this.tenant$.pipe(switchMap(() => this.http.get<PlatformOverview>(`${this.base}/platform/overview`))); }


  alertNotifications(id: string) { return this.get<AlertNotifications>(`/alerts/${id}/notifications`); }

  /** One page of alerts, newest first; pass the previous page's `nextCursor` as `cursor` for the next. */
  alerts(query: Query) { return this.get<Page<Alert>>('/alerts', { limit: 100, ...query }); }
  /** Every alert matching the query (bounded, like the other complete lists). */
  allAlerts(query: Query) { return this.all<Alert>('/alerts', query); }
  alert(id: string) { return this.get<AlertDetail>(`/alerts/${id}`); }
  acknowledge(id: string, comment: string): Observable<Alert> {
    return this.once<Alert>(`/alerts/${id}/acknowledgement`, { comment });
  }

  traces(query: Query) { return this.get<TelemetryPage<TraceSummary>>('/telemetry/traces', query); }
  trace(traceId: string) { return this.get<Trace>(`/telemetry/traces/${traceId}`); }
  /** `window`: where to look for a trace only its logs carry (not sampled); the API's default is the last 24 h. */
  traceFindings(traceId: string, window?: { from: string; to: string } | null) { return this.get<TraceFindings>(`/telemetry/traces/${traceId}/findings`, window ?? {}); }
  logs(query: Query) { return this.get<TelemetryPage<LogRecord>>('/telemetry/logs', query); }
  operations(query: Query) { return this.get<TelemetryPage<Operation>>('/telemetry/operations', query); }
  metrics(query: Query) { return this.get<TelemetryPage<MetricInfo>>('/telemetry/metrics', query); }
  series(query: Query) { return this.get<Series>('/telemetry/metrics/series', query); }
  serviceStats(query: Query) { return this.get<ServiceStats>('/telemetry/service-stats', query); }
  timeline(query: Query) { return this.get<Timeline>('/timeline', query); }
  /** The normal ranges of a service in an environment (`serviceId`, `environment`) or of a host (`resourceId`), one per baseline rule. */
  baselines(query: Query) { return this.get<{ items: BaselineBand[] }>('/baselines', query); }
  /** A service's releases in a window (at most 30 days, the newest 200). */
  releases(query: Query) { return this.get<{ items: Release[]; truncated: boolean }>('/releases', query); }
  release(id: string) { return this.get<Release>(`/releases/${id}`); }
  releaseComparison(id: string, window: ComparisonWindow) { return this.get<ReleaseComparison>(`/releases/${id}/comparison`, { window }); }
  /** The modules the deployment runs and their Console manifests (any platform role; not tenant-scoped). */
  modules() { return this.http.get<ModulesResponse>(`${this.base}/modules`); }
  /** What contributors add to an alert page (core 2.0 M3, E9). */
  alertEvidence(id: string) { return this.get<EvidenceSectionsDto>(`/alerts/${id}/evidence-sections`); }
  /** What contributors add to a service page, over the window; `environmentId` narrows it to one environment. */
  serviceEvidence(id: string, query: Query = {}) { return this.get<EvidenceSectionsDto>(`/resources/${id}/evidence-sections`, query); }
  relatedToAlert(id: string) { return this.get<Related>(`/alerts/${id}/related`); }
  dependencyStats(query: Query) { return this.get<DependencyStatsPage>('/telemetry/dependencies', query); }
  dependency(id: string, query: Query) { return this.get<DependencyEvidence>(`/telemetry/dependencies/${id}`, query); }
  search(q: string) { return this.get<TelemetryPage<SearchHit>>('/search', { q }); }
}
