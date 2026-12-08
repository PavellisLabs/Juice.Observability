import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import {
  AssessmentClaimDto, AssessmentDto, CORE_CONSOLE_MODULES, InstalledModules, ModuleSlots, OBSERVABILITY_MODULES, ServerCapability, ServerModule, provideJuiceObservability,
} from '@juice-js/observability';
import { AssessmentView } from '../../../projects/juice-js/observability/src/lib/shared/assessment-view';
import { StubPage, settle } from './testing';

const ALERT = '0193f0aa-0000-7000-8000-000000000001';
const TENANT = { items: [{ id: 't1', key: 'k', displayName: 'T' }] };

const claim = (kind: string, text: string, extra: Partial<AssessmentClaimDto> = {}): AssessmentClaimDto => ({ kind, text, evidence: [{ kind: 'alert', id: ALERT }], ...extra });

function assessment(extra: Partial<AssessmentDto> = {}): AssessmentDto {
  return {
    id: 'a1', key: 'k', producer: 'pro-changes.release', producerKind: 'rule', producerVersion: '1', target: 'alert', subjectId: ALERT, at: '2026-12-06T10:00:00Z',
    finding: 'Latency rose after the release', impact: 'Checkout is slower', confidenceLevel: 'medium', confidenceBasis: 'Two signals agree',
    claims: [claim('observed', 'p95 doubled'), claim('hypothesis', 'The cache was cold', { confidence: 0.4, gap: 'No cache metrics' })],
    actions: [claim('recommended', 'Roll back the release')], verification: ['p95 is back under 300 ms'], version: 3, recordedAt: '2026-12-06T10:00:01Z', ...extra,
  };
}

function view(a: AssessmentDto, canConfirm = true) {
  TestBed.configureTestingModule({ providers: [provideRouter([]), provideJuiceObservability({ approvalCount: false })] });
  const fixture = TestBed.createComponent(AssessmentView);
  fixture.componentRef.setInput('assessment', a);
  fixture.componentRef.setInput('canConfirm', canConfirm);
  fixture.detectChanges();
  return { fixture, dom: fixture.nativeElement as HTMLElement };
}

const text = (dom: HTMLElement, id: string) => dom.querySelector(`[data-testid="${id}"]`)?.textContent ?? '';

describe('Assessment view (core 2.1)', () => {
  it('renders finding, evidence links, impact, confidence, hypotheses, actions and verification', () => {
    const { dom } = view(assessment());
    expect(text(dom, 'assessment-finding')).toBe('Latency rose after the release');
    expect(text(dom, 'assessment-impact')).toContain('Checkout is slower');
    expect(text(dom, 'assessment-confidence')).toContain('medium');
    expect(text(dom, 'assessment-confidence')).toContain('Two signals agree');
    expect(dom.querySelector('[data-testid="claim-evidence"] a')?.getAttribute('href')).toBe(`/alerts/${ALERT}`);
    expect(text(dom, 'assessment-hypotheses')).toBe('Hypotheses');
    expect(text(dom, 'assessment-actions')).toContain('Roll back the release');
    expect(text(dom, 'assessment-verification')).toContain('p95 is back under 300 ms');
    expect(dom.textContent).toContain('Not known: No cache metrics');
  });

  it('assessment_view_renders_each_producer_kind_fixture', () => {
    for (const kind of ['rule', 'statistical', 'correlation', 'ai']) {
      TestBed.resetTestingModule();
      const { dom } = view(assessment({ producerKind: kind, producer: `m.${kind}` }));
      expect(dom.textContent).toContain(`m.${kind} (${kind})`);
      expect(text(dom, 'assessment-finding')).toBe('Latency rose after the release');
    }
  });

  it('ai_hypothesis_never_labelled_as_fact', () => {
    const { dom } = view(assessment({ producerKind: 'ai', claims: [claim('hypothesis', 'A noisy neighbour'), claim('correlated', 'Deploys line up with it')] }));
    const rows = [...dom.querySelectorAll('.jc-assessment-claims li')];
    const hypothesis = rows.find(r => r.textContent?.includes('A noisy neighbour'))!;
    expect(hypothesis.querySelector('[data-testid="claim-kind"]')?.textContent).toBe('Hypothesis');
    // it sits under the Hypotheses heading, never in the list of findings
    const lists = [...dom.querySelectorAll('.jc-assessment-claims')];
    expect(lists[0].textContent).not.toContain('A noisy neighbour');
    expect(lists[1].textContent).toContain('A noisy neighbour');
    expect(dom.textContent).toContain('not established facts');
  });

  it('markup_in_text_rendered_as_text', () => {
    const { dom } = view(assessment({ finding: '<img src=x onerror=alert(1)>', impact: '<b>bold</b>', claims: [claim('observed', '<script>x</script>')], verification: ['<i>i</i>'] }));
    expect(dom.querySelector('img, b, script, i')).toBeNull();
    expect(dom.textContent).toContain('<img src=x onerror=alert(1)>');
    expect(dom.textContent).toContain('<script>x</script>');
  });

  it('a ref of a kind with no page is text, and an odd id is never a link', () => {
    const { dom } = view(assessment({ claims: [claim('observed', 'c', { evidence: [{ kind: 'change', id: ALERT }, { kind: 'alert', id: '../x' }] })], actions: [] }));
    expect(dom.querySelectorAll('[data-testid="claim-evidence"] a').length).toBe(0);
    expect(dom.querySelector('[data-testid="claim-evidence"]')?.textContent).toContain('change');
  });

  it('empty_list_renders_nothing: no impact, hypotheses or verification, no empty headings', () => {
    const { dom } = view(assessment({ impact: null, claims: [claim('observed', 'x')], actions: [], verification: [] }));
    expect(dom.querySelector('[data-testid="assessment-impact"]')).toBeNull();
    expect(dom.querySelector('[data-testid="assessment-hypotheses"]')).toBeNull();
    expect(dom.querySelector('[data-testid="assessment-actions"]')).toBeNull();
    expect(dom.querySelector('[data-testid="assessment-verification"]')).toBeNull();
  });

  it('a confirmed claim names who confirmed it; only a conclusion can be confirmed, and only by a user who may', () => {
    const a = assessment({ claims: [claim('confirmed', 'Cold cache', { confirmedBy: 'ana', from: 'hypothesis' }), claim('observed', 'p95'), claim('hypothesis', 'Other')] });
    const { dom } = view(a);
    expect(dom.textContent).toContain('Confirmed by ana, was hypothesis');
    expect(dom.querySelectorAll('[data-testid="claim-confirm"]').length).toBe(1);
    TestBed.resetTestingModule();
    expect(view(a, false).dom.querySelector('[data-testid="claim-confirm"]')).toBeNull();
  });

  it('confirm emits the index in the served list and every button is keyboard reachable with a name', () => {
    const { fixture, dom } = view(assessment());
    const emitted: number[] = [];
    fixture.componentInstance.confirm.subscribe(i => emitted.push(i));
    const button = dom.querySelector<HTMLButtonElement>('[data-testid="claim-confirm"]')!;
    expect(button.tabIndex).toBeGreaterThanOrEqual(0);
    expect(button.getAttribute('aria-label')).toBe('Confirm: The cache was cold');
    button.click();
    expect(emitted).toEqual([1]);
    // headings and a labelled region give a screen reader the structure; colour carries nothing alone (each claim has its kind as text)
    expect(dom.querySelector('section[aria-label]')).not.toBeNull();
    expect(dom.querySelectorAll('[data-testid="claim-kind"]').length).toBe(3);
  });
});

// ─── the slot and the capability ──────────────────────────────────────────────────────────────────────────────────────

const CORE = (capabilities?: ServerCapability[]): ServerModule => ({ name: 'core', displayName: 'core', kind: 'core', console: null, ...(capabilities ? { capabilities } : {}) });
const cap = (state: string, enabled = true, reason: string | null = null): ServerCapability => ({ key: 'core.assessments', enabled, state, reason });

// A lazy import resolves in its own time, slower on a busy CI runner: wait for its request, not a fixed tick count.
async function lazyRequest(http: HttpTestingController, url: string) {
  for (let i = 0; i < 500; i++) {
    const [req] = http.match(url);   // match() takes the request off the pending list, so hand it back
    if (req) return req;
    await settle(1);
  }
  return http.expectOne(url);   // fails with the usual message
}

function slots(modules: readonly ServerModule[], kind: 'alert' | 'service' | 'incident' | 'overview' = 'alert') {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([{ path: '**', component: StubPage }]), provideHttpClient(), provideHttpClientTesting(), provideJuiceObservability({ approvalCount: false }),
      { provide: OBSERVABILITY_MODULES, useValue: [...CORE_CONSOLE_MODULES] },
      { provide: InstalledModules, useValue: { modules: signal(modules), names: signal(new Set(modules.map(m => m.name))) } },
    ],
  });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(ModuleSlots);
  fixture.componentRef.setInput('kind', kind);
  fixture.componentRef.setInput('subjectId', ALERT);
  fixture.detectChanges();
  return { http, fixture, dom: fixture.nativeElement as HTMLElement };
}

describe('Assessment slot and its capability (core 2.1)', () => {
  it('slot_hidden_unless_enabled_and_available / free_core_makes_no_assessment_request', async () => {
    for (const modules of [[CORE()], [CORE([cap('unavailable', false, 'config')])], [CORE([])]]) {
      TestBed.resetTestingModule();
      const { http, fixture, dom } = slots(modules);
      await settle(4);
      fixture.detectChanges();
      expect(dom.querySelector('[data-slot]')).toBeNull();
      // not even the tenant: the component was never created
      http.expectNone(() => true);
    }
  });

  it('old_server_without_capabilities_renders_as_before: a slot with no capability needs none', async () => {
    TestBed.resetTestingModule();
    const { http, dom } = slots([CORE()], 'overview');
    await settle(4);
    expect(dom.querySelector('[data-slot]')).toBeNull();
    http.expectNone(() => true);
  });

  it('degraded_shows_one_quiet_line and makes no request', async () => {
    const { http, fixture, dom } = slots([CORE([cap('degraded', true, 'dependency')])]);
    await settle(4);
    fixture.detectChanges();
    const note = dom.querySelectorAll('[data-testid="slot-note"]');
    expect(note.length).toBe(1);
    expect(note[0].textContent).toBe('assessments is degraded (dependency).');
    http.expectNone(() => true);
  });

  it('shows the assessments of the page subject when the capability is available, and empty_list_renders_nothing', async () => {
    const { http, fixture, dom } = slots([CORE([cap('available')])]);
    (await lazyRequest(http, '/api/v1/tenants')).flush(TENANT);
    await settle(4);
    http.expectOne(r => r.url === '/api/v1/tenants/t1/assessments' && r.params.get('target') === 'alert' && r.params.get('subjectId') === ALERT).flush({ items: [], nextCursor: null });
    await settle(4);
    fixture.detectChanges();
    expect(dom.querySelector('jc-assessment-view')).toBeNull();
    http.verify();
  });

  it('confirm_sends_if_match_and_reloads_on_412', async () => {
    const { http, fixture, dom } = slots([CORE([cap('available')])]);
    (await lazyRequest(http, '/api/v1/tenants')).flush(TENANT);
    await settle(4);
    const list = () => http.expectOne(r => r.url === '/api/v1/tenants/t1/assessments');
    list().flush({ items: [assessment()], nextCursor: null });
    await settle(4);
    fixture.detectChanges();
    dom.querySelector<HTMLButtonElement>('[data-testid="claim-confirm"]')!.click();
    await settle(4);
    const post = http.expectOne('/api/v1/tenants/t1/assessments/a1/claims/1/confirm');
    expect(post.request.method).toBe('POST');
    expect(post.request.headers.get('If-Match')).toBe('"3"');
    expect(post.request.headers.get('Idempotency-Key')).toBeTruthy();
    post.flush({ title: 'Assessment changed' }, { status: 412, statusText: 'Precondition Failed' });
    await settle(4);
    // it reads the list again and says why
    list().flush({ items: [assessment({ version: 4 })], nextCursor: null });
    await settle(4);
    fixture.detectChanges();
    expect(dom.querySelector('[data-testid="assessment-notice"]')?.textContent).toContain('changed');
    http.verify();
  });
});
