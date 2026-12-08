import {
  GraphEdge, GraphNode, countByType, edgeFigures, fitName, impact, reachable, visible, windowText,
} from '../../projects/juice-js/observability/src/lib/shared/topology-graph';

const service = (id: string, health: string | null = 'Healthy'): GraphNode => ({ id, type: 'service', name: id, health });
const db = (id: string): GraphNode => ({ id, type: 'database', name: id, health: null });
const edge = (source: string, target: string, label = 'calls'): GraphEdge => ({ id: `${source}>${target}`, source, target, label, confidence: 'Observed', kind: 'trace' });
const all = new Set(['Healthy', 'Degraded', 'Unhealthy', 'Critical', 'Offline', 'Unknown']);
const none = new Set<string>();

// web → api → orders → orders-db; billing → orders-db (shared); api → billing.
const nodes = [service('web'), service('api'), service('orders', 'Unhealthy'), service('billing', 'Degraded'), db('orders-db')];
const edges = [edge('web', 'api'), edge('api', 'orders'), edge('orders', 'orders-db', 'queries'), edge('billing', 'orders-db', 'queries'), edge('api', 'billing')];

describe('the dependency graph\'s data', () => {
  it('reaches upstream and downstream with the shortest distance, within a depth', () => {
    expect([...reachable('api', edges, 'down')]).toEqual([['orders', 1], ['billing', 1], ['orders-db', 2]]);
    expect([...reachable('orders-db', edges, 'up', 2)]).toEqual([['orders', 1], ['billing', 1], ['api', 2]]);
    expect(reachable('a', [edge('a', 'b'), edge('b', 'a')], 'down')).toEqual(new Map([['b', 1]]));
  });

  it('draws everything by default, every edge kept', () => {
    const v = visible(nodes, edges, { health: all, collapse: none, focus: null, depth: Infinity });
    expect(v.nodes.length).toBe(5);
    expect(v.edges).toEqual(edges);
    expect([v.foldedCount, v.hiddenNodes, v.hiddenEdges]).toEqual([0, 0, 0]);
  });

  it('folds a shared database onto every service using it, without changing or inventing an edge', () => {
    const v = visible(nodes, edges, { health: all, collapse: new Set(['database']), focus: null, depth: Infinity });
    expect(v.nodes.map(n => n.id)).not.toContain('orders-db');
    expect(v.edges).toEqual(edges.filter(e => e.target !== 'orders-db'));
    expect(v.foldedCount).toBe(1);
    expect(v.folded.get('orders')).toEqual([{ node: db('orders-db'), relation: 'queries', shared: 1 }]);
    expect(v.folded.get('billing')).toEqual([{ node: db('orders-db'), relation: 'queries', shared: 1 }]);
  });

  it('folds a destination between producer and consumer into one edge via it, named on both cards; never the selection', () => {
    const queue: GraphNode = { id: 'q', type: 'messaging-destination', name: 'orders.queue', health: null };
    const through = [...edges, edge('orders', 'q', 'publishes to'), { ...edge('q', 'billing', 'consumed by'), confidence: 'Inferred' }];
    const v = visible([...nodes, queue], through, { health: all, collapse: new Set(['messaging-destination']), focus: null, depth: Infinity });
    const via = v.edges.filter(e => e.kind === 'via');
    expect(via).toEqual([{ id: 'via:orders>billing', source: 'orders', target: 'billing', kind: 'via', confidence: 'Inferred', label: 'via ⬣ orders.queue' }]);
    expect(v.edges.filter(e => e.kind !== 'via')).toEqual(edges);
    expect(v.folded.get('orders')![0]).toEqual({ node: queue, relation: 'publishes to', shared: 1 });
    expect(v.folded.get('billing')![0]).toEqual({ node: queue, relation: 'consumed by', shared: 1 });
    expect(visible(nodes, edges, { health: all, collapse: new Set(['database']), focus: null, depth: Infinity, keep: 'orders-db' }).nodes.map(n => n.id)).toContain('orders-db');
  });

  it('hides services by health with their edges, and counts them', () => {
    const v = visible(nodes, edges, { health: new Set(['Healthy']), collapse: none, focus: null, depth: Infinity });
    expect(v.nodes.map(n => n.id)).toEqual(['web', 'api', 'orders-db']);
    expect([v.hiddenNodes, v.hiddenEdges]).toEqual([2, 4]);
  });

  it('in focus, draws the chain within the depth', () => {
    const one = visible(nodes, edges, { health: all, collapse: none, focus: 'api', depth: 1 });
    expect(one.nodes.map(n => n.id).sort()).toEqual(['api', 'billing', 'orders', 'web']);
    const every = visible(nodes, edges, { health: all, collapse: none, focus: 'api', depth: Infinity });
    expect(every.nodes.length).toBe(5);
  });

  it('tells upstream (could be affected) from downstream (could be the cause), directly and in all', () => {
    const r = impact('orders', nodes, edges);
    expect(r.up.direct.map(n => n.id)).toEqual(['api']);
    expect(r.up.all.map(n => n.id)).toEqual(['api', 'web']);
    expect(r.down.direct.map(n => n.id)).toEqual(['orders-db']);
    expect(countByType(r.down.all)).toBe('1 database');
    expect(countByType(impact('web', nodes, edges).down.all)).toBe('3 services, 1 database');
    expect(countByType([])).toBe('none');
  });

  it('tells no figures from no calls, shows 0% errors as a figure, and p95 only where there is one', () => {
    expect(edgeFigures(undefined, 3600)).toBe('no data');
    expect(edgeFigures({ count: 0, errorRate: 0 }, 3600)).toBe('0 calls');
    expect(edgeFigures({ count: 36000, errorRate: 0 }, 3600)).toBe('10/s · 0.0% err');
    expect(edgeFigures({ count: 360, errorRate: 0.004, p95Ms: 1250 }, 3600)).toBe('0.1/s · 0.40% err · p95 1.3 s');
    expect(edgeFigures({ count: 3, errorRate: 1, p95Ms: null }, 3600)).toBe('3 calls · 100.0% err');
  });

  it('names the window and fits a long name keeping its end', () => {
    expect([windowText(900), windowText(3600), windowText(86400 * 7), windowText(5400)]).toEqual(['15 min', '1 h', '7 d', '1.5 h']);
    expect(fitName('orders.payments.eu-west-1.prod.queue', 20)).toBe('orders.pay…rod.queue');
    expect(fitName('short')).toBe('short');
  });
});
