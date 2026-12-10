import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, of } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import { ApiService, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { Span } from '../../projects/juice-js/observability/src/lib/core/models';
import { TracePage } from '../../projects/juice-js/observability/src/lib/pages/trace.page';
import { foldedTransports, isMessagingSpan, linkableId } from '../../projects/juice-js/observability/src/lib/shared/message-card';

// Operations kinds slice C (spec operations-kinds §3 Console): a selected messaging span says what the message was, how it was handled and
// how it ended; RabbitMQ.Client's duplicate deliver span folds into the Juice process span of the same message.

const at = (ms: number) => new Date(Date.parse('2026-12-10T10:00:00.000Z') + ms).toISOString();
const span = (spanId: string, parentSpanId: string | null, over: Partial<Span> = {}): Span => ({
  spanId, parentSpanId, serviceId: 's1', service: 'shop', environment: null, instance: null, host: null, name: spanId, kind: 'Internal', startedAt: at(0),
  durationMs: 12, status: 'Ok', statusMessage: null, scope: null, scopeVersion: null, attributes: {}, events: [], links: [], target: null, instanceId: null, ...over,
});
const deliver = (over: Partial<Span> = {}) => span('t', 'r', { name: 'deliver orders', kind: 'Consumer', scope: 'RabbitMQ.Client.Subscriber', attributes: { 'messaging.message.id': 'm1' }, ...over });
const process = (attributes: Record<string, string> = {}, over: Partial<Span> = {}) => span('p', 't', {
  name: 'process orders', kind: 'Consumer', scope: 'Juice', startedAt: at(1), durationMs: 40,
  attributes: { 'messaging.message.id': 'm1', 'juice.message_type': 'OrderPlaced', 'messaging.destination.name': 'orders', 'juice.delivery.attempt': '2',
    'juice.delivery.redelivered': 'true', 'juice.dispatch.result': 'Handled', 'juice.delivery.retry_count': '1', 'juice.correlation_id': 'c-9', 'juice.causation_id': 'm0', ...attributes },
  ...over,
});
const handler = span('h', 'p', { name: 'handle OrderPlacedHandler', startedAt: at(2), durationMs: 30, attributes: { 'juice.handler': 'OrderPlacedHandler' } });
const root = span('r', null, { name: 'GET /checkout', kind: 'Server' });

function open(spans: Span[], selected: string, findings?: unknown) {
  const fake = new Proxy({ tenant$: EMPTY, tenantKnown: () => false } as Record<string, unknown>, {
    get: (t, name: string) => name in t ? t[name] : name === 'trace' ? (id: string) => of({ traceId: id, truncated: false, spans })
      : name === 'traceFindings' && findings ? () => of(findings) : () => EMPTY,
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({ providers: [provideRouter([{ path: '**', children: [] }]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
    { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }] });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const f = TestBed.createComponent(TracePage);
  f.componentRef.setInput('traceId', 'aa'.repeat(16));
  f.componentRef.setInput('span', selected);
  return { f, navigate, el: f.nativeElement as HTMLElement };
}
const flush = async (f: { detectChanges(): void; whenStable(): Promise<unknown> }) => { for (let i = 0; i < 3; i++) { f.detectChanges(); await f.whenStable(); } };
const card = (el: HTMLElement) => el.querySelector<HTMLElement>('[data-testid="message-card"]');
const facts = (el: HTMLElement) => Object.fromEntries([...card(el)!.querySelectorAll('dt')].map(dt => [dt.textContent!.trim(), (dt.nextElementSibling as HTMLElement).textContent!.replace(/\s+/g, ' ').trim()]));
const href = (el: HTMLElement, id: string) => decodeURIComponent(el.querySelector(`[data-testid="${id}"]`)?.getAttribute('href') ?? '');

describe('message card', () => {
  it('shows the type, id, destination, attempt, handlers, outcome, retries and duration', async () => {
    const { f, el } = open([root, deliver(), process(), handler], 'p');
    await flush(f);
    expect(facts(el)).toMatchObject({
      Type: 'OrderPlaced', 'Message ID': 'm1', Destination: 'orders', Attempt: '2 · redelivered', Handlers: 'OrderPlacedHandler Ok · 30 ms',
      Outcome: 'Handled', Retries: '1', Duration: '40 ms',
    });
    expect(href(el, 'message-correlation')).toContain('attr=juice.correlation_id=c-9');
  });

  it('leaves out what an older span doesn\'t carry, and takes the outcome from the status', async () => {
    const old = span('p', 'r', { name: 'process orders', kind: 'Consumer', scope: 'Juice', status: 'Error', attributes: { 'messaging.message.id': 'm1' } });
    const { f, el } = open([root, old], 'p');
    await flush(f);
    expect(Object.keys(facts(el))).toEqual(['Message ID', 'Outcome', 'Duration']);
    expect(facts(el)['Outcome']).toBe('Error');
  });

  it('takes the destination from the outbox deliver span\'s send child', async () => {
    const outbox = span('o', 'r', { name: 'deliver orders-key', scope: 'Juice', attributes: { 'juice.component': 'outbox', 'juice.delivery.outcome': 'Delivered', 'messaging.message.id': 'm2' } });
    const send = span('s', 'o', { name: 'send orders.exchange', kind: 'Producer' });
    const { f, el } = open([root, outbox, send], 'o');
    await flush(f);
    expect(facts(el)).toMatchObject({ Destination: 'orders.exchange', Outcome: 'Delivered' });
  });

  it('links the causing message only when it is another message', async () => {
    const { f, el } = open([root, deliver(), process(), handler], 'p');
    await flush(f);
    expect(href(el, 'message-causation')).toContain('attr=messaging.message.id=m0');
    const same = open([root, deliver(), process({ 'juice.causation_id': 'm1' })], 'p');
    await flush(same.f);
    expect(same.el.querySelector('[data-testid="message-causation"]')).toBeNull();
  });

  it('shows an id with a comma, a control character or over 256 characters without linking it', async () => {
    expect([undefined, '', 'a,b', 'a\nb', 'x'.repeat(257)].map(linkableId)).toEqual([false, false, false, false, false]);
    expect(linkableId('x'.repeat(256))).toBe(true);
    const { f, el } = open([root, deliver(), process({ 'juice.correlation_id': 'a,b' })], 'p');
    await flush(f);
    expect(el.querySelector('[data-testid="message-correlation"]')).toBeNull();
    expect(facts(el)['Correlation']).toBe('a,b');
  });

  it('searches over the span\'s start ±12 h, no later than now', async () => {
    const { f, el } = open([root, deliver(), process()], 'p');
    await flush(f);
    const q = new URLSearchParams(el.querySelector('[data-testid="message-correlation"]')!.getAttribute('href')!.split('?')[1]);
    expect(q.get('from')).toBe(new Date(Date.parse(at(1)) - 12 * 3_600_000).toISOString());
    expect(Date.parse(q.get('to')!)).toBeLessThanOrEqual(Math.min(Date.now(), Date.parse(at(1)) + 12 * 3_600_000));
  });
});

describe('the trace page\'s scroll regions', () => {
  it('the waterfall and the span detail are named, marked and focusable, so a keyboard can scroll them', async () => {
    const { f, el } = open([root, deliver(), process(), handler], 'p');
    await flush(f);
    const regions = ['.jc-waterfall', '.jc-span-detail'].map(s => el.querySelector<HTMLElement>(s)!);
    expect(regions.map(r => [r.getAttribute('aria-label'), r.dataset['juiceScroll'], r.tabIndex])).toEqual([['Spans', 'y', 0], ['Span process orders', 'y', 0]]);
  });

  it('are no tab stops at 900 px or less, where the page stacks them and scrolls as a whole', async () => {
    window.matchMedia = (() => ({ matches: false, addEventListener: () => {}, removeEventListener: () => {} })) as unknown as typeof window.matchMedia;
    const { f, el } = open([root, deliver(), process()], 'p');
    await flush(f);
    expect(['.jc-waterfall', '.jc-span-detail'].map(s => el.querySelector(s)!.getAttribute('tabindex'))).toEqual([null, null]);
    delete (window as Partial<Window>).matchMedia;
  });
});

describe('the transport\'s duplicate span', () => {
  it('is hidden in the waterfall, its child lifted to its parent, and opened from the card', async () => {
    const { f, el, navigate } = open([root, deliver(), process(), handler], 'p');
    await flush(f);
    expect([...el.querySelectorAll<HTMLElement>('.jc-wf-row')].map(r => r.dataset['spanId'])).toEqual(['r', 'p', 'h']);
    expect([...el.querySelectorAll<HTMLElement>('.jc-wf-row')].map(r => r.getAttribute('aria-level'))).toEqual(['1', '2', '3']);
    expect(facts(el)['Received by']).toBe('RabbitMQ.Client.Subscriber · deliver orders');
    el.querySelector<HTMLElement>('[data-testid="message-transport"]')!.click();
    expect(navigate).toHaveBeenLastCalledWith([], expect.objectContaining({ queryParams: { span: 't' } }));
  });

  it('opened, it marks its process span\'s row, starts at its top with the focus on its heading, and leads back by "Processed by"', async () => {
    const { f, el, navigate } = open([root, deliver(), process(), handler], 'p');
    navigate.mockRestore();
    await flush(f);
    const detail = el.querySelector<HTMLElement>('.jc-span-detail')!;
    detail.scrollTop = 200;
    el.querySelector<HTMLElement>('[data-testid="message-transport"]')!.click();
    f.componentRef.setInput('span', 't');
    await flush(f);
    expect(el.querySelector('.jc-wf-row.jc-selected')!.getAttribute('data-span-id')).toBe('p');
    expect(document.activeElement?.getAttribute('data-testid')).toBe('span-detail-title');
    expect(document.activeElement?.textContent).toContain('deliver orders');
    expect(el.querySelector<HTMLElement>('.jc-span-detail')!.scrollTop).toBe(0);
    expect(facts(el)['Processed by']).toBe('process orders');
  });

  it('gives way to its process span in the findings: name, status and duration all from that span', async () => {
    // The API describes the stored root, the delivery: an Ok 100 ms "deliver orders" over a failed 40 ms process span.
    const summary = { rootService: 'shop', rootName: 'deliver orders', status: 'Ok', durationMs: 100, usualMs: 60, usualScope: 'route', spans: 3, services: 1, logs: 0 };
    const { f, el } = open([deliver({ parentSpanId: null }), process({}, { status: 'Error' }), handler], 'p', { traceId: 'aa'.repeat(16), summary, findings: [] });
    await flush(f);
    expect(el.querySelector('[data-testid="findings-summary"]')!.textContent!.trim()).toBe('shop process orders · Error · 40 ms · 3 spans in 1 service');
  });

  it('gives way to its process span in the trace\'s title', async () => {
    const { f, el } = open([deliver({ parentSpanId: null }), process(), handler], 'p');
    await flush(f);
    expect(el.querySelector('h1')!.textContent).toContain('shop · process orders');
  });

  it('is never folded when it failed, has other children, or carries another message', () => {
    expect([...foldedTransports([root, deliver(), process()]).keys()]).toEqual(['t']);
    expect(foldedTransports([root, deliver({ status: 'Error' }), process()]).size).toBe(0);
    expect(foldedTransports([root, deliver(), process(), span('x', 't')]).size).toBe(0);
    expect(foldedTransports([root, deliver(), process({ 'messaging.message.id': 'other' })]).size).toBe(0);
    expect(foldedTransports([root, deliver({ attributes: { 'messaging.message.id': '' } }), process({ 'messaging.message.id': '' })]).size).toBe(0);
  });

  it('without its Juice processing in this trace, links to the processing trace by message id', async () => {
    const { f, el } = open([root, deliver()], 't');
    await flush(f);
    expect(isMessagingSpan(deliver())).toBe(true);
    expect(href(el, 'message-processing')).toContain('attr=messaging.message.id=m1');
    const folded = open([root, deliver(), process()], 't');
    await flush(folded.f);
    expect(folded.el.querySelector('[data-testid="message-processing"]')).toBeNull();
  });
});
