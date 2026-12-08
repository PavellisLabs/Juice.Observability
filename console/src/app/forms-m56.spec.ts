import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of, throwError } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { SilencesPage } from '../../projects/juice-js/observability/src/lib/pages/silences.page';
import { AGENT_REQUEST_FIELDS, SILENCE_FIELDS, ruleFieldErrors } from '../../projects/juice-js/observability/src/lib/shared/form-errors';

const problem = (status: number, title: string, detail: string) => ({ status, error: { title, detail } });

function setup(api: Record<string, (...args: never[]) => Observable<unknown>>) {
  const calls: Record<string, unknown[][]> = {};
  const fake = new Proxy({}, {
    get: (_, name: string) => (...args: unknown[]) => {
      (calls[name] ??= []).push(args);
      return (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY;
    },
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => true },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  return calls;
}

type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const q = (f: Fx, testid: string) => f.nativeElement.querySelector(`[data-testid="${testid}"]`) as HTMLElement;
const click = (f: Fx, id: string) => q(f, id).click();
const type = async (f: Fx, name: string, value: string) => {
  const input = f.nativeElement.querySelector(`input[name="${name}"]`) as HTMLInputElement;
  input.value = value;
  input.dispatchEvent(new Event('input'));
  await flush(f);
};
const fieldErrors = (f: Fx) => Array.from(f.nativeElement.querySelectorAll('[data-testid="rule-field-error"]')) as HTMLElement[];
const marked = (f: Fx) => fieldErrors(f).map(e => e.dataset['field']).sort();
const under = (f: Fx, field: string) => fieldErrors(f).filter(e => e.dataset['field'] === field && e.closest('.jc-field'));

const list = (items: unknown[]) => () => of({ items, nextCursor: null });

describe('field maps (M56)', () => {
  it('a path at $.reason is placed under the Why field of the agent request form (the shared map the agents library builds on); endsAt under hours', () => {
    expect(ruleFieldErrors(problem(400, 'Invalid request', 'Bad value at $.reason.'), AGENT_REQUEST_FIELDS).fields).toEqual({ requestReason: ['Why: check this value.'] });
    expect(Object.keys(ruleFieldErrors(problem(422, 'x', 'Bad at $.endsAt.'), SILENCE_FIELDS).fields)).toEqual(['hours']);
    // The rule form's map is still the default.
    expect(Object.keys(ruleFieldErrors(problem(400, 'x', 'Bad at $.threshold.')).fields)).toEqual(['threshold']);
  });
});

describe('silences form (M56)', () => {
  async function open(extra: Record<string, (...args: never[]) => Observable<unknown>> = {}) {
    const calls = setup({ silences: list([]), ...extra });
    const fixture = TestBed.createComponent(SilencesPage);
    await flush(fixture);
  // The New form is behind its header button (page composition): open it, as a user would.
  if (!fixture.nativeElement.querySelector('[data-testid="silence-form"]')) { (fixture.nativeElement.querySelector('[data-testid="silence-new"]') as HTMLElement | null)?.click(); await flush(fixture); }
    return { fixture, calls };
  }

  it('an empty Why and hours are marked in one submit and nothing is sent', async () => {
    const { fixture, calls } = await open({ createSilence: () => EMPTY });
    expect(fixture.nativeElement.querySelector('form.jc-form.jc-form-grid')).not.toBeNull();
    await type(fixture, 'hours', '');
    click(fixture, 'silence-save');
    await flush(fixture);
    expect(marked(fixture)).toEqual(['comment', 'hours']);
    expect(calls['createSilence']).toBeUndefined();
    const why = q(fixture, 'silence-comment');
    expect(why.getAttribute('aria-invalid')).toBe('true');
    expect(why.getAttribute('aria-describedby')).toBe('err-comment');
    await type(fixture, 'comment', 'deploy');
    expect(marked(fixture)).toEqual(['hours']);
  });

  it('a 400 naming $.comment and $.endsAt shows under Why and For (hours); a 403, 412 and 0 are one sentence', async () => {
    let error: unknown = problem(400, 'Invalid request', 'Bad at $.comment and $.endsAt.');
    const { fixture } = await open({ createSilence: () => throwError(() => error) });
    await type(fixture, 'comment', 'deploy');
    click(fixture, 'silence-save');
    await flush(fixture);
    expect(marked(fixture)).toEqual(['comment', 'hours']);
    expect(under(fixture, 'hours')).toHaveLength(1);
    expect(q(fixture, 'silence-error')).toBeNull();

    for (const status of [403, 412, 0]) {
      error = problem(status, 'Nope', 'Bad at $.comment.');
      click(fixture, 'silence-save');
      await flush(fixture);
      expect(marked(fixture)).toEqual([]);
      expect(q(fixture, 'silence-error').textContent!.trim()).not.toBe('');
    }
  });
});
