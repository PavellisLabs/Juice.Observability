import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { BehaviorSubject, EMPTY, Observable, of, throwError } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { ExternalRefDto, ExternalRefMappingDto, IntegrationsApi } from '../../projects/juice-js/observability/src/lib/core/integrations-api';
import { Topology } from '../../projects/juice-js/observability/src/lib/core/models';
import { ExternalRefPage, InstanceReferences, badRequestText, capValues, mappingBasisText, subjectRoute } from '../../projects/juice-js/observability/src/lib/pages/external-ref.page';
import { ResourcePage } from '../../projects/juice-js/observability/src/lib/pages/resource.page';
import { INTEGRATION_EDGE_STYLE, TopologyPage, integrationEdgeElements } from '../../projects/juice-js/observability/src/lib/pages/topology.page';

type Api = Record<string, (...args: never[]) => Observable<unknown>>;
type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };

const MARKUP = '<img src=x onerror="window.pwned=1"><b>bold</b><script>window.pwned=2</script>';

const MAPPING = (extra: Partial<ExternalRefMappingDto> = {}): ExternalRefMappingDto => ({
  id: 'm1', subjectType: 'service', subjectId: 's1', subjectName: 'checkout', basis: 'identifier', confidence: 1, evidence: 'same name',
  createdBy: 'sample.jobs', firstSeen: '2026-11-28T00:00:00Z', lastSeen: '2026-11-29T10:00:00Z', supersededAt: null, ...extra,
});

const REF = (extra: Partial<ExternalRefDto> = {}): ExternalRefDto => ({
  id: 'r1', instanceId: 'i1', instanceName: 'Jobs', kind: 'sample.job', externalId: 'nightly-1', displayName: 'Nightly export', attributes: { schedule: '0 2 * * *' },
  firstSeen: '2026-11-28T00:00:00Z', lastSeen: '2026-11-29T10:00:00Z', staleAt: '2026-12-06T10:00:00Z', stale: false, mappings: [MAPPING()], etag: 'e1', ...extra,
});

const role = { admin: true };
let tenant = new BehaviorSubject({ id: 't1' });

/** Fakes both clients: whatever a test doesn't give returns nothing, and every call is recorded. */
function setup(integrations: Api, core: Api = {}, admin = true) {
  role.admin = admin;
  tenant = new BehaviorSubject({ id: 't1' });
  const calls: Record<string, unknown[][]> = {};
  const fake = (api: Api) => new Proxy({}, {
    get: (_, name: string) => (...args: unknown[]) => {
      (calls[name] ??= []).push(args);
      return (api[name] as ((...a: unknown[]) => Observable<unknown>) | undefined)?.(...args) ?? EMPTY;
    },
  });
  const coreFake = fake(core);
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: IntegrationsApi, useValue: fake(integrations) },
      { provide: ApiService, useValue: new Proxy({}, { get: (_, n) => (n === 'tenant$' ? tenant : (coreFake as Record<string, unknown>)[n as string]) }) },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => role.admin },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  return calls;
}

const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); await f.whenStable(); f.detectChanges(); };
const q = (f: Fx, testid: string) => f.nativeElement.querySelector(`[data-testid="${testid}"]`) as HTMLElement | null;
const all = (f: Fx, testid: string) => Array.from(f.nativeElement.querySelectorAll(`[data-testid="${testid}"]`)) as HTMLElement[];
const text = (f: Fx) => (f.nativeElement.textContent ?? '').replace(/\s+/g, ' ');

async function openRef(ref: ExternalRefDto, integrations: Api = {}, core: Api = {}, admin = true) {
  const calls = setup({ externalRef: () => of(ref), ...integrations }, core, admin);
  const fixture = TestBed.createComponent(ExternalRefPage);
  fixture.componentRef.setInput('id', ref.instanceId);
  fixture.componentRef.setInput('ref', ref.id);
  await flush(fixture);
  return { fixture, calls };
}

const TOPOLOGY = (extra: Partial<Topology> = {}): Topology => ({
  environment: null, truncated: false,
  nodes: [{ id: 'a', type: 'service', displayName: 'checkout', health: 'Healthy' }, { id: 'b', type: 'service', displayName: 'payments', health: 'Healthy' }],
  edges: [{ id: 'trace-1', source: 'a', target: 'b', relation: 'calls', confidence: 'Observed', evidenceSource: 'traces', spanCount: 5,
    firstSeen: '2026-11-28T00:00:00Z', lastSeen: '2026-11-29T10:00:00Z' }],
  ...extra,
});
const INTEGRATION_EDGE = { id: 'ie-1', source: 'a', target: 'b', relation: 'PublishesTo', confidence: 'declared' as const, evidenceSource: 'integration:abc',
  instanceId: 'i1', integration: 'Jobs', evidence: 'reads the job config', firstSeen: '2026-11-28T00:00:00Z', lastSeen: '2026-11-29T10:00:00Z' };

async function openTopology(topology: Topology, edge?: string) {
  const calls = setup({}, {
    topology: () => of(topology), dependencyStats: () => of({ items: [], truncated: false }),
    dependency: () => of({ count: 3, errorRate: 0, p95Ms: 10, errorTraces: ['t-aaaa'], slowestTraces: [], lastSeen: null }),
  });
  const fixture = TestBed.createComponent(TopologyPage);
  if (edge) fixture.componentRef.setInput('edge', edge);
  await flush(fixture);
  return { fixture, calls };
}

describe('integration references (I2)', () => {
  it('renders_markup_in_kind_name_attributes_evidence_as_text', async () => {
    const bad = REF({
      kind: `k${MARKUP}`, displayName: `n${MARKUP}`, externalId: `x${MARKUP}`, attributes: { [`a${MARKUP}`]: `v${MARKUP}` },
      mappings: [MAPPING({ basis: 'inferred', confidence: 0.5, evidence: `e${MARKUP}`, subjectName: `s${MARKUP}` }), MAPPING({ id: 'm2', evidence: `d${MARKUP}`, createdBy: `c${MARKUP}` })],
    });
    const { fixture } = await openRef(bad);
    expect(q(fixture, 'ref-name')!.textContent).toBe(`n${MARKUP}`);
    expect(q(fixture, 'ref-kind')!.textContent).toBe(`k${MARKUP}`);
    expect(text(fixture)).toContain(`v${MARKUP}`);
    expect(text(fixture)).toContain(`e${MARKUP}`);
    expect(text(fixture)).toContain(`d${MARKUP}`);
    expect(fixture.nativeElement.querySelector('img, script, b')).toBeNull();

    // The list on the instance page too.
    setup({ externalRefs: () => of({ items: [bad], nextCursor: null }) });
    const list = TestBed.createComponent(InstanceReferences);
    list.componentRef.setInput('instanceId', 'i1');
    await flush(list);
    expect(q(list, 'ref-link')!.textContent).toBe(`n${MARKUP}`);
    expect(q(list, 'ref-kind')!.textContent).toBe(`k${MARKUP}`);
    expect(list.nativeElement.querySelector('img, script, b')).toBeNull();
    expect((window as unknown as { pwned?: number }).pwned).toBeUndefined();
  });

  it('inferred_mapping_always_shows_confidence', async () => {
    const inferred = MAPPING({ id: 'm9', basis: 'inferred', confidence: 0.62, evidence: 'name looks alike' });
    expect(mappingBasisText(inferred)).toBe('inferred, confidence 62 %: name looks alike');
    expect(mappingBasisText({ ...inferred, evidence: '' })).toBe('inferred, confidence 62 %');
    expect(mappingBasisText(MAPPING({ basis: 'rule' }))).toBe('rule');

    const { fixture } = await openRef(REF({ mappings: [inferred, MAPPING({ id: 'm2', basis: 'rule', supersededAt: '2026-11-29T00:00:00Z' })] }));
    const rows = all(fixture, 'mapping-row');
    expect(rows.length).toBe(2);
    expect(rows[0].querySelector('[data-testid="mapping-basis"]')!.textContent).toBe('inferred, confidence 62 %: name looks alike');
    // A superseded mapping is greyed and says so; a live one isn't.
    expect(rows[0].getAttribute('data-superseded')).toBeNull();
    expect(rows[1].getAttribute('data-superseded')).toBe('true');
    expect(rows[1].classList).toContain('jc-superseded');
    expect(rows[1].querySelector('[data-testid="mapping-superseded"]')).not.toBeNull();
  });

  it('declared_edge_drawn_dotted_and_labelled', async () => {
    const topology = TOPOLOGY({ integration: { edges: [INTEGRATION_EDGE], truncated: false } });
    const nodeIds = new Set(topology.nodes.map(n => n.id));
    const [element] = integrationEdgeElements(topology, nodeIds);
    expect(element.data).toMatchObject({ id: 'ie-1', source: 'a', target: 'b', kind: 'integration', confidence: 'declared' });
    expect(element.data.label).toContain('Jobs');
    expect(INTEGRATION_EDGE_STYLE['line-style']).toBe('dotted');
    // An edge whose endpoint isn't a node is not drawn.
    expect(integrationEdgeElements(topology, new Set(['a']))).toEqual([]);

    const { fixture, calls } = await openTopology(topology, 'ie-1');
    expect(q(fixture, 'legend-integration')!.textContent).toContain('declared by integration');
    const panel = q(fixture, 'integration-edge')!;
    expect(panel.textContent).toContain('checkout → payments');
    expect(q(fixture, 'integration-edge-name')!.textContent).toBe('Jobs');
    expect(q(fixture, 'integration-edge-evidence')!.textContent).toBe('reads the job config');
    expect(q(fixture, 'integration-edge-instance')!.getAttribute('href')).toContain('integrations/i1');
    expect(panel.querySelector('jc-confidence')!.textContent).toContain('declared');
    // No trace links, and the trace evidence is never asked for.
    expect(panel.querySelector('a[href*="traces"]')).toBeNull();
    expect(calls['dependency']).toBeUndefined();
  });

  it('no_integration_member_topology_unchanged', async () => {
    const topology = TOPOLOGY();
    expect('integration' in topology).toBe(false);
    expect(integrationEdgeElements(topology, new Set(['a', 'b']))).toEqual([]);
    expect(integrationEdgeElements(undefined, new Set())).toEqual([]);

    const { fixture, calls } = await openTopology(topology, 'trace-1');
    expect(q(fixture, 'legend-integration')).toBeNull();
    expect(q(fixture, 'integration-edge')).toBeNull();
    // A trace edge still shows its evidence and its traces.
    expect(calls['dependency']?.[0]?.[0]).toBe('trace-1');
    expect(fixture.nativeElement.querySelector('a[href*="traces"]')).not.toBeNull();
  });

  it('non_admin_no_mapping_controls', async () => {
    const { fixture } = await openRef(REF(), {}, {}, false);
    expect(q(fixture, 'mapping-admin')).toBeNull();
    expect(q(fixture, 'declared-add')).toBeNull();
    expect(q(fixture, 'declared-remove')).toBeNull();
    expect(q(fixture, 'mapping-readonly')!.textContent!.trim()).toBe('Read-only: declaring a mapping needs the admin role.');
    // Everything else is still shown to a viewer.
    expect(all(fixture, 'mapping-row').length).toBe(1);
    expect(q(fixture, 'ref-attributes')!.textContent).toContain('0 2 * * *');
  });

  it('admin_declares_with_if_match_and_removes', async () => {
    const declared = REF({ mappings: [MAPPING({ id: 'd1', basis: 'declared', subjectId: 's9', subjectName: 'billing', evidence: 'declared' })] });
    const { fixture, calls } = await openRef(REF(), {
      declareMapping: () => of(declared), removeMapping: () => of(undefined),
    }, { resources: () => of({ items: [
      { id: 's9', type: 'service', key: 'billing', displayName: 'billing', retiredAt: null },
      { id: 's8', type: 'service', key: 'old', displayName: 'old', retiredAt: '2026-01-01T00:00:00Z' },
      { id: 'h1', type: 'host', key: 'host-1', displayName: 'host-1', retiredAt: null }], nextCursor: null }) });
    q(fixture, 'declared-add')!.click();
    await flush(fixture);
    // Only live services are offered for a service mapping.
    expect(all(fixture, 'subject-option').map(o => o.textContent)).toEqual([expect.stringContaining('billing')]);
    q(fixture, 'subject-choose')!.click();
    await flush(fixture);
    q(fixture, 'declare-save')!.click();
    await flush(fixture);
    expect(calls['declareMapping'][0]).toEqual(['r1', 'service', 's9', null, 'e1']);
    expect(calls['externalRef'].length).toBe(2);
  });

  it('admin_removes_declared_mapping', async () => {
    const withDeclared = REF({ mappings: [MAPPING({ id: 'd1', basis: 'declared', subjectId: 's9', subjectName: 'billing' })] });
    const { fixture, calls } = await openRef(withDeclared, { removeMapping: () => of(undefined) });
    expect(q(fixture, 'declared-subject')!.textContent).toBe('billing');
    q(fixture, 'declared-remove')!.click();
    await flush(fixture);
    expect(calls['removeMapping'][0]).toEqual(['r1', 'service']);
    expect(calls['externalRef'].length).toBe(2);
  });

  it('a_403_on_declare_names_the_admin_role_only', async () => {
    const { fixture } = await openRef(REF(), { declareMapping: () => throwError(() => ({ status: 403 })) },
      { resources: () => of({ items: [{ id: 's9', type: 'service', key: 'billing', displayName: 'billing', retiredAt: null }], nextCursor: null }) });
    q(fixture, 'declared-add')!.click();
    await flush(fixture);
    q(fixture, 'subject-choose')!.click();
    await flush(fixture);
    q(fixture, 'declare-save')!.click();
    await flush(fixture);
    expect(q(fixture, 'mapping-action-error')!.textContent!.trim()).toBe('Declaring a mapping needs the admin role.');
  });

  it('stale_etag_412_reload', async () => {
    const { fixture, calls } = await openRef(REF(), { declareMapping: () => throwError(() => ({ status: 412 })) },
      { resources: () => of({ items: [{ id: 's9', type: 'service', key: 'billing', displayName: 'billing', retiredAt: null }], nextCursor: null }) });
    q(fixture, 'declared-add')!.click();
    await flush(fixture);
    q(fixture, 'subject-choose')!.click();
    await flush(fixture);
    q(fixture, 'declare-save')!.click();
    await flush(fixture);
    expect(q(fixture, 'stale-reload')).not.toBeNull();
    expect(calls['externalRef'].length).toBe(1);
    q(fixture, 'stale-reload-button')!.click();
    await flush(fixture);
    expect(calls['externalRef'].length).toBe(2);
    expect(q(fixture, 'stale-reload')).toBeNull();
  });

  it('bad_request_shows_the_servers_field_error_and_the_not_here_message_only_for_a_missing_subject', async () => {
    const problem = (errors: Record<string, string[]>) => ({ status: 400, error: { title: 'Invalid request', errors } });
    expect(badRequestText(problem({ subjectId: ['is not a service of this deployment'] }))).toBe('That subject isn’t in this deployment.');
    expect(badRequestText(problem({ note: ['must be at most 256 characters'] }))).toBe('note: must be at most 256 characters');
    expect(badRequestText({ status: 400, error: { title: 'Invalid request' } })).toBe('Invalid request');

    const { fixture } = await openRef(REF(), { declareMapping: () => throwError(() => problem({ note: ['must be at most 256 characters'] })) },
      { resources: () => of({ items: [{ id: 's9', type: 'service', key: 'billing', displayName: 'billing', retiredAt: null }], nextCursor: null }) });
    q(fixture, 'declared-add')!.click();
    await flush(fixture);
    q(fixture, 'subject-choose')!.click();
    await flush(fixture);
    q(fixture, 'declare-save')!.click();
    await flush(fixture);
    expect(q(fixture, 'mapping-action-error')!.textContent).toContain('note: must be at most 256 characters');
    expect(q(fixture, 'mapping-action-error')!.textContent).not.toContain('tenant');
  });

  it('resource_page_requests_evidence_sections', async () => {
    const calls = setup({}, {
      resource: () => of({ id: 'res1', type: 'database', key: 'orders-db', displayName: 'orders-db', firstSeen: '2026-11-28T00:00:00Z', lastSeen: '2026-11-29T10:00:00Z',
        namespace: null, name: null, applicationId: null, attributes: {}, instances: [], instancesTruncated: false, health: [], links: [], retiredAt: null, signalPacks: null }),
      topology: () => of(TOPOLOGY()), environments: () => of({ items: [], nextCursor: null }),
      serviceEvidence: () => of({ items: [{ key: 'integrations.resource-refs', module: 'integrations', title: 'Integration references', state: 'ok', truncated: false, note: null,
        items: [{ label: 'sample.job · Nightly export', value: 'identifier' }] }] }),
    });
    const fixture = TestBed.createComponent(ResourcePage);
    fixture.componentRef.setInput('id', 'res1');
    await flush(fixture);
    expect(calls['serviceEvidence']?.[0]?.[0]).toBe('res1');
  });
});

describe('mapping subjects (I2)', () => {
  it('links_service_and_resource_subjects_only', () => {
    const m = (subjectType: string) => ({ subjectType, subjectId: 'x' });
    expect(subjectRoute(m('service'))).toEqual(['services', 'x']);
    expect(subjectRoute(m('resource'))).toEqual(['resources', 'x']);
    for (const t of ['serviceInstance', 'environment', 'application']) expect(subjectRoute(m(t))).toBeNull();
  });
});

describe('review fixes (I2)', () => {
  it('role_lost_after_picker_opens_sends_no_put_or_delete', async () => {
    const withDeclared = REF({ mappings: [MAPPING({ id: 'd1', basis: 'declared', subjectId: 's9', subjectName: 'billing' })] });
    const { fixture, calls } = await openRef(withDeclared, { declareMapping: () => of(withDeclared), removeMapping: () => of(undefined) },

      { resources: () => of({ items: [{ id: 's8', type: 'service', key: 'x', displayName: 'x', retiredAt: null }], nextCursor: null }) });
    q(fixture, 'declared-change')!.click();
    await flush(fixture);
    q(fixture, 'subject-choose')!.click();
    await flush(fixture);
    role.admin = false;
    q(fixture, 'declare-save')!.click();
    q(fixture, 'declared-remove')!.click();
    await flush(fixture);
    expect(calls['declareMapping']).toBeUndefined();
    expect(calls['removeMapping']).toBeUndefined();
  });

  it('long_attribute_values_are_capped_at_200', () => {
    const capped = capValues({ a: 'x'.repeat(500), b: 'short' });
    expect(capped['a']).toBe('x'.repeat(200) + '…');
    expect(capped['b']).toBe('short');
  });

  it('legend_hidden_when_every_integration_edge_loses_an_endpoint', async () => {
    const topology = TOPOLOGY({ integration: { edges: [{ ...INTEGRATION_EDGE, target: 'gone' }], truncated: false } });
    const { fixture } = await openTopology(topology);
    expect(q(fixture, 'legend-integration')).toBeNull();
  });
});
