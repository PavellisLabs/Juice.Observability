import type { EdgeStats } from '../../projects/juice-js/observability/src/lib/shared/dependency-graph';
import type { GraphEdge, GraphNode } from '../../projects/juice-js/observability/src/lib/shared/topology-graph';

/** A synthetic topology for the stories: made up, never data from a real system; the same every time (seeded). */
export interface Fixture { nodes: GraphNode[]; edges: GraphEdge[]; stats: Record<string, EdgeStats> }

const HEALTH = ['Healthy', 'Healthy', 'Healthy', 'Healthy', 'Degraded', 'Unhealthy', 'Unknown'];

function random(seed: number) {
  let s = seed;
  return () => (s = (s * 16807) % 2147483647) / 2147483647;
}

class Builder {
  readonly nodes: GraphNode[] = [];
  readonly edges: GraphEdge[] = [];
  constructor(private readonly r = random(7)) {}
  service(name: string, health = 'Healthy') { this.nodes.push({ id: name, type: 'service', name, health }); return name; }
  database(name: string) { this.nodes.push({ id: name, type: 'database', name, health: null }); return name; }
  destination(name: string) { this.nodes.push({ id: name, type: 'messaging-destination', name, health: null }); return name; }
  call(source: string, target: string, label = 'calls', confidence = 'Observed') {
    this.edges.push({ id: `${source}>${target}`, source, target, label, confidence, kind: 'trace' });
  }
  /** Figures for most edges: some failing, some idle, one in seven with none ("no data"), p95 on about half. */
  build(): Fixture {
    const stats: Record<string, EdgeStats> = {};
    for (const e of this.edges) {
      const roll = this.r();
      if (roll < 1 / 7) continue;
      const count = roll < 0.22 ? 0 : Math.round(this.r() * 200000);
      stats[e.id] = { count, errorRate: roll > 0.9 ? 0.08 : roll > 0.8 ? 0.02 : 0, p95Ms: count && this.r() > 0.5 ? Math.round(this.r() * 900) : null };
    }
    return { nodes: this.nodes, edges: this.edges, stats };
  }
  pick<T>(xs: readonly T[]) { return xs[Math.floor(this.r() * xs.length)]; }
  roll() { return this.r(); }
}

export const linear = () => {
  const b = new Builder();
  const names = ['edge-gateway', 'auth', 'catalog', 'pricing', 'inventory'].map(n => b.service(n));
  names.slice(1).forEach((n, i) => b.call(names[i], n));
  b.call('inventory', b.database('inventory-db'), 'uses database');
  return b.build();
};

export const branching = () => {
  const b = new Builder();
  b.service('web');
  for (const n of ['search', 'cart', 'account']) { b.service(n); b.call('web', n); }
  for (const [s, t] of [['search', 'catalog'], ['cart', 'pricing'], ['cart', 'catalog'], ['account', 'profile']]) {
    if (!b.nodes.some(n => n.id === t)) b.service(t);
    b.call(s, t);
  }
  return b.build();
};

export const multipleUpstream = () => {
  const b = new Builder();
  b.service('payments', 'Degraded');
  for (const n of ['checkout', 'subscriptions', 'refunds', 'invoicing', 'marketplace']) { b.service(n); b.call(n, 'payments'); }
  b.call('payments', b.database('payments-db'), 'uses database');
  return b.build();
};

export const multipleDownstream = () => {
  const b = new Builder();
  b.service('orders');
  for (const n of ['stock', 'shipping', 'tax', 'fraud', 'notifications']) { b.service(n); b.call('orders', n); }
  b.call('orders', b.database('orders-db'), 'uses database');
  b.call('orders', b.destination('orders.created'), 'publishes to', 'Inferred');
  return b.build();
};

/** Services in tiers calling the next tiers, a database per few services (some shared), destinations between producers and consumers. */
export function layered(services: number, seed = 11, options: { tiers?: number; fanout?: number; cycles?: number } = {}) {
  const b = new Builder(random(seed));
  const tiers = options.tiers ?? Math.max(3, Math.round(Math.sqrt(services) / 1.5));
  const names = Array.from({ length: services }, (_, i) => b.service(`svc-${String(i).padStart(3, '0')}`, b.pick(HEALTH)));
  const tierOf = (i: number) => Math.floor((i * tiers) / services);
  for (let i = 0; i < services; i++) {
    const later = names.filter((_, j) => tierOf(j) > tierOf(i) && tierOf(j) <= tierOf(i) + 2);
    for (let k = 0; k < Math.min(later.length, 1 + Math.floor(b.roll() * (options.fanout ?? 2))); k++) {
      const t = b.pick(later);
      if (!b.edges.some(e => e.source === names[i] && e.target === t)) b.call(names[i], t);
    }
  }
  for (let d = 0; d < Math.ceil(services / 4); d++) {
    const db = b.database(`db-${d}`);
    for (let u = 0; u < 1 + Math.floor(b.roll() * 3); u++) {
      const s = b.pick(names);
      if (!b.edges.some(e => e.source === s && e.target === db)) b.call(s, db, 'uses database');
    }
  }
  for (let q = 0; q < Math.ceil(services / 10); q++) {
    const dest = b.destination(`events.topic-${q}`);
    b.call(b.pick(names), dest, 'publishes to', 'Inferred');
    b.call(dest, b.pick(names), 'consumed by', 'Inferred');
  }
  for (let c = 0; c < (options.cycles ?? 0); c++) b.call(names[services - 1 - c * 3], names[c * 5], 'calls back');
  return b.build();
}

export const cyclic = () => {
  const b = new Builder();
  for (const n of ['api', 'orders', 'billing', 'ledger', 'audit']) b.service(n);
  b.call('api', 'orders'); b.call('orders', 'billing'); b.call('billing', 'orders', 'calls back');
  b.call('billing', 'ledger'); b.call('ledger', 'api', 'notifies'); b.call('ledger', 'ledger', 'retries');
  b.call('orders', 'audit'); b.call('audit', 'orders', 'calls back');
  return b.build();
};

export const mixedHealth = () => {
  const b = new Builder();
  const states = ['Healthy', 'Degraded', 'Unhealthy', 'Critical', 'Offline', 'Unknown'];
  b.service('frontend');
  states.forEach(s => { b.service(`${s.toLowerCase()}-svc`, s); b.call('frontend', `${s.toLowerCase()}-svc`); });
  return b.build();
};

export const longNames = () => {
  const b = new Builder();
  b.service('customer-identity-and-access-management-gateway');
  b.service('payment-orchestration-service-with-a-very-long-name', 'Degraded');
  b.call('customer-identity-and-access-management-gateway', 'payment-orchestration-service-with-a-very-long-name');
  b.call('payment-orchestration-service-with-a-very-long-name', b.destination('172.16.200.226/Workflow/payment.settlement.requested.v2'), 'publishes to', 'Inferred');
  b.call('payment-orchestration-service-with-a-very-long-name', b.database('postgresql://payments-primary.eu-west-1.internal:5432/payments'), 'uses database');
  return b.build();
};

/** Several services sharing one database, one sharing a queue: what folding must keep right. */
export const sharedDatabase = () => {
  const b = new Builder();
  const db = b.database('shared-orders-db');
  for (const n of ['orders', 'billing', 'reports', 'support']) { b.service(n); b.call(n, db, 'uses database'); }
  b.service('gateway'); b.call('gateway', 'orders'); b.call('gateway', 'support');
  const q = b.destination('orders.paid');
  b.call('billing', q, 'publishes to', 'Inferred'); b.call(q, 'reports', 'consumed by', 'Inferred');
  return b.build();
};

/** A long chain: many columns. */
export const deep = () => {
  const b = new Builder();
  const names = Array.from({ length: 24 }, (_, i) => b.service(`step-${String(i).padStart(2, '0')}`));
  names.slice(1).forEach((n, i) => b.call(names[i], n));
  b.call(names[0], names[12], 'calls directly');
  return b.build();
};

/** One gateway calling many services: a tall column. */
export const wide = () => {
  const b = new Builder();
  b.service('gateway');
  for (let i = 0; i < 40; i++) { const n = b.service(`feature-${String(i).padStart(2, '0')}`, b.pick(HEALTH)); b.call('gateway', n); }
  return b.build();
};

export const empty = (): Fixture => ({ nodes: [], edges: [], stats: {} });
