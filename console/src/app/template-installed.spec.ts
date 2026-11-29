import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { BehaviorSubject, EMPTY, Observable, of } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { RulesPage } from '../../projects/juice-js/observability/src/lib/pages/rules.page';

// Core 2.0 M4: a rule whose template nothing on the site runs (the API's templateInstalled is false) says so, and offers no preview.
const page = <T>(items: T[]) => of({ items, nextCursor: null });
const rule = {
  key: 'burn', name: 'Burn', template: 'SloBurn', severity: 'Critical', enabled: true, managedBy: 'api', etag: 'e1',
  definition: { threshold: 14.4, schedule: '00:00:30', window: '01:00:00', forDuration: '00:00:00', recoveryDuration: '00:00:00', cooldown: '00:10:00', minimumSamples: 1 },
};

type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const id = (f: Fx, testid: string) => f.nativeElement.querySelector(`[data-testid="${testid}"]`) as HTMLElement | null;

async function open(row: object, operate = true) {
  const api: Record<string, (...args: never[]) => Observable<unknown>> = {
    rules: () => page([row]), allAlerts: () => page([]), signalPacks: () => of([]), metrics: () => of({ truncated: false, items: [] }),
  };
  const fake = new Proxy({}, {
    get: (_, name: string) => name === 'tenant$' ? new BehaviorSubject({ id: 't1' }) : (...args: unknown[]) => (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY,
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => true },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => operate },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  const f = TestBed.createComponent(RulesPage);
  await flush(f);
  id(f, `rule-edit-${(row as { key: string }).key}`)!.click();
  await flush(f);
  return f;
}

describe('a rule whose template is not installed', () => {
  it('says so and has no preview button', async () => {
    const f = await open({ ...rule, templateInstalled: false });
    expect(id(f, 'rule-template-not-installed')).not.toBeNull();
    expect(id(f, 'rule-template-not-installed')!.textContent).toContain('SloBurn');
    expect(id(f, 'rule-preview')).toBeNull();
  });

  it('an installed template (or an older API that does not say) shows no note and previews', async () => {
    for (const row of [{ ...rule, templateInstalled: true }, rule]) {
      const f = await open(row);
      expect(id(f, 'rule-template-not-installed')).toBeNull();
      expect(id(f, 'rule-preview')).not.toBeNull();
    }
  });
});
