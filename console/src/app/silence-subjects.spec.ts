import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { SilencesPage } from '../../projects/juice-js/observability/src/lib/pages/silences.page';
import { IntegrationPage } from '../../projects/juice-js/observability/src/lib/pages/integration.page';
import { IntegrationsApi } from '../../projects/juice-js/observability/src/lib/core/integrations-api';
import { integrationSubjectKey, parseSubjectKeys, silenceInstanceQuery } from '../../projects/juice-js/observability/src/lib/core/silence-subjects';

const INSTANCE = '0192f3a5-4b7c-7d3e-8a1b-2c3d4e5f6071';
const KEY = 'integration:0192f3a54b7c7d3e8a1b2c3d4e5f6071';

type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };

function setup(api: Record<string, (...args: never[]) => Observable<unknown>>, extra: unknown[] = []) {
  const calls: Record<string, unknown[][]> = {};
  const fake = new Proxy({}, {
    get: (_, name: string) => name === 'tenant$' ? of({ id: 't1' }) : (...args: unknown[]) => {
      (calls[name] ??= []).push(args);
      return (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY;
    },
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => true },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }, ...extra.map(e => e as never)],
  });
  return calls;
}

describe('Silences by subject key (H1 C)', () => {
  it('helpers: the key drops dashes and case, the query names the integration health rule, typed keys are split and de-duplicated', () => {
    expect(integrationSubjectKey(INSTANCE.toUpperCase())).toBe(KEY);
    expect(integrationSubjectKey(KEY.slice('integration:'.length))).toBe(KEY);
    expect(silenceInstanceQuery(INSTANCE)).toEqual({ rule: 'integration-health', subject: KEY });
    expect(parseSubjectKeys(' host:a, host:b\nhost:a  ,, ')).toEqual(['host:a', 'host:b']);
    expect(parseSubjectKeys('')).toEqual([]);
  });

  it('prefilled_from_integration_page: the form opens with the rule and the instance key, and sends them as typed', async () => {
    const calls = setup({ silences: () => of({ items: [], nextCursor: null }), createSilence: () => of({}) });
    const fixture = TestBed.createComponent(SilencesPage);
    fixture.componentRef.setInput('rule', 'integration-health');
    fixture.componentRef.setInput('subject', KEY);
    await flush(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect((el.querySelector('input[name="rules"]') as HTMLInputElement).value).toBe('integration-health');
    expect((el.querySelector('[data-testid="silence-subjects"]') as HTMLInputElement).value).toBe(KEY);

    const comment = el.querySelector('[data-testid="silence-comment"]') as HTMLInputElement;
    comment.value = 'replacing the instance';
    comment.dispatchEvent(new Event('input'));
    await flush(fixture);
    (el.querySelector('[data-testid="silence-save"]') as HTMLButtonElement).click();
    await flush(fixture);

    const body = calls['createSilence'][0][0] as { ruleKeys: string[]; subjectKeys: string[]; allAlerts: boolean };
    expect(body.ruleKeys).toEqual(['integration-health']);
    expect(body.subjectKeys).toEqual([KEY]);
    expect(body.allAlerts).toBe(false);
  });

  it('subject_keys_rendered_as_text: a key is shown by interpolation, never as markup', async () => {
    const evil = 'service:<img src=x onerror=alert(1)>';
    const silence = { id: 's1', kind: 'Silence', comment: 'c', ruleKeys: [], service: null, environment: null, host: null, maximumSeverity: null, allAlerts: false,
      startsAt: '2026-11-29T00:00:00Z', endsAt: '2099-01-01T00:00:00Z', repeatWeekly: false, active: true, createdBy: 'erin', createdAt: '2026-11-29T00:00:00Z',
      cancelledAt: null, cancelledBy: null, held: 0, subjectKeys: [KEY, evil] };
    setup({ silences: () => of({ items: [silence, { ...silence, id: 's2', subjectKeys: undefined, host: 'db-1' }], nextCursor: null }) });
    const fixture = TestBed.createComponent(SilencesPage);
    await flush(fixture);
    const table = (fixture.nativeElement as HTMLElement).querySelector('[data-testid="silences"]') as HTMLElement;
    expect(table.textContent).toContain(KEY);
    expect(table.textContent).toContain(evil);
    expect(table.querySelector('img')).toBeNull();
    // A silence from before subject keys still lists.
    expect(table.textContent).toContain('db-1');
  });

  it('the integration page links to the silences form with the instance prefilled', async () => {
    const instance = { id: INSTANCE, name: 'jobs', pluginKey: 'sample.jobs', pluginName: 'Jobs', state: 'Enabled', stateReason: null, intervalSeconds: 300, configVersion: 1,
      createdBy: 'a', createdAt: '2026-11-29T00:00:00Z', updatedBy: 'a', updatedAt: '2026-11-29T00:00:00Z', secretRefs: {}, config: {}, lastValidation: null, destinations: [],
      health: { runtime: 'ok', connectivity: 'ok', authentication: 'ok', collection: 'ok', freshness: 'ok', freshnessSeconds: 1, consecutiveFailures: 0, lastFailure: null, lastFailureDetail: null } };
    setup({}, [{ provide: IntegrationsApi, useValue: { instance: () => of(instance), plugins: () => of([]) } }]);
    const fixture = TestBed.createComponent(IntegrationPage);
    fixture.componentRef.setInput('id', INSTANCE);
    await flush(fixture);
    const link = (fixture.nativeElement as HTMLElement).querySelector('[data-testid="integration-silence"]') as HTMLAnchorElement;
    expect(link).not.toBeNull();
    const href = decodeURIComponent(link.getAttribute('href') ?? '');
    expect(href).toContain('/silences');
    expect(href).toContain('rule=integration-health');
    expect(href).toContain(`subject=${KEY}`);
  });
});
