import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, switchMap } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { OBSERVABILITY_OPTIONS } from '../../core/options';

/** A browser application: its browser service in one environment, over the window. Vitals are p75 (ms; CLS unitless), API p95 in ms. */
export interface BrowserApp { namespace: string; service: string; environment: string; pageViews: number; lcp: number | null; inp: number | null; cls: number | null; errors: number; apiP95: number | null; }
export interface BrowserPage { route: string; overflow: boolean; views: number; load: number | null; lcp: number | null; inp: number | null; cls: number | null; errors: number; }
export interface VitalPoint { at: string; lcp: number | null; inp: number | null; cls: number | null; }
export interface VitalSplit { vital: string; good: number; needsImprovement: number; poor: number; }
export interface VitalBreakdown { dimension: string; value: string; count: number; lcp: number | null; inp: number | null; cls: number | null; }
export interface BrowserVitals { series: VitalPoint[]; split: VitalSplit[]; breakdown: VitalBreakdown[]; }
export interface ApiHost { host: string; count: number; errors: number; p50: number | null; p95: number | null; }
export interface ApiTemplate { host: string; method: string; template: string; count: number; errors: number; p50: number | null; p95: number | null; }
export interface ErrorGroup { group: string; type: string; message: string; kind: string; count: number; routes: string[]; lastSeen: string; }
export interface ErrorSample { group: string; type: string; message: string; kind: string; stack: string; route: string; browser: string; device: string; at: string; }
/** A raw read: its rows, or `narrow` with none when the range holds too much to read (ask again over a shorter one). */
export interface RawPage<T> { items: T[]; narrow: boolean; }

/** The app a Browser page reads: `namespace/service`, or the service alone. */
export type AppQuery = { app: string; environment: string; from: string; to: string };

/** The Browser views' reads (RUM-4), under `/api/v1/tenants/{id}/rum`. All text in the answers came from browsers: only ever interpolated. */
@Injectable({ providedIn: 'root' })
export class BrowserApi {
  private readonly http = inject(HttpClient);
  private readonly tenant = inject(ApiService).tenant$;
  private readonly base = `${inject(OBSERVABILITY_OPTIONS).apiBase}/api/v1`;

  apps(q: { environment: string; from: string; to: string }): Observable<{ items: BrowserApp[] }> { return this.get('/apps', q); }
  pages(q: AppQuery): Observable<{ items: BrowserPage[] }> { return this.get('/pages', q); }
  vitals(q: AppQuery & { route?: string }): Observable<BrowserVitals> { return this.get('/vitals', q); }
  api(q: AppQuery): Observable<{ items: ApiHost[] }> { return this.get('/api', q); }
  templates(q: AppQuery & { host: string }): Observable<RawPage<ApiTemplate>> { return this.get('/api/templates', q); }
  pageApi(q: AppQuery & { route: string }): Observable<RawPage<ApiTemplate>> { return this.get('/pages/api', q); }
  errors(q: AppQuery): Observable<RawPage<ErrorGroup>> { return this.get('/errors', q); }
  error(group: string, q: AppQuery): Observable<{ item: ErrorSample | null; narrow: boolean }> { return this.get(`/errors/${encodeURIComponent(group)}`, q); }

  private get<T>(path: string, q: { app?: string } & Record<string, string | undefined>): Observable<T> {
    const { app, ...rest } = q;
    let params = new HttpParams();
    if (app) {
      const slash = app.lastIndexOf('/');
      params = params.set('service', app.slice(slash + 1));
      if (slash > 0) params = params.set('namespace', app.slice(0, slash));
    }
    for (const [key, value] of Object.entries(rest)) if (value) params = params.set(key, value);
    return this.tenant.pipe(switchMap(t => this.http.get<T>(`${this.base}/tenants/${t.id}/rum${path}`, { params })));
  }
}

/** An app's key, as its link and the rules name it. */
export function appKey(a: { namespace: string; service: string }): string { return a.namespace ? `${a.namespace}/${a.service}` : a.service; }
