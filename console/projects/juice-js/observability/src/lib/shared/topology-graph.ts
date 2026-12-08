/** What the dependency graph draws: the topology's nodes and both kinds of edge, as plain data (no cytoscape). */
export interface GraphNode { id: string; type: string; name: string; health: string | null }
export interface GraphEdge { id: string; source: string; target: string; label: string; confidence: string; kind: 'trace' | 'integration' | 'via' }
/** What to show: services in these health states, these node types folded into their users, and in focus only the chain within a depth. */
export interface GraphFilter {
  health: ReadonlySet<string>;
  collapse: ReadonlySet<string>;
  focus: string | null;
  depth: number;
  /** A node never folded (the selection), so what is selected is always drawn. */
  keep?: string | null;
}
/** A folded node, on the card of a node it has an edge with: by what relation, and how many other drawn nodes have one too. */
export interface Folded { node: GraphNode; relation: string; shared: number }
export interface GraphView {
  nodes: GraphNode[];
  edges: GraphEdge[];
  /** By drawn node, the folded nodes it has an edge with (either way). */
  folded: Map<string, Folded[]>;
  foldedCount: number;
  /** Services hidden by the health filter, and the edges that went with them. */
  hiddenNodes: number;
  hiddenEdges: number;
}

/** A health state as a mark and a word, so it never rests on colour alone. Critical and Offline count as failing. */
export const HEALTH_MARKS: Record<string, { mark: string; word: string; level: 'ok' | 'warn' | 'bad' | 'none' }> = {
  Healthy: { mark: '✓', word: 'Healthy', level: 'ok' },
  Degraded: { mark: '!', word: 'Degraded', level: 'warn' },
  Unhealthy: { mark: '✕', word: 'Failing', level: 'bad' },
  Critical: { mark: '✕', word: 'Critical', level: 'bad' },
  Offline: { mark: '✕', word: 'Offline', level: 'bad' },
  Unknown: { mark: '?', word: 'Unknown', level: 'none' },
};

/** The kinds of node, as the legend and the collapse controls name them. */
export const NODE_TYPES: { type: string; mark: string; word: string; one: string }[] = [
  { type: 'service', mark: '■', word: 'Services', one: 'service' },
  { type: 'database', mark: '◆', word: 'Databases', one: 'database' },
  { type: 'messaging-destination', mark: '⬣', word: 'Destinations', one: 'destination' },
];
export const typeOf = (type: string) => NODE_TYPES.find(t => t.type === type) ?? { type, mark: '●', word: type, one: type };
export const healthOf = (health: string | null) => HEALTH_MARKS[health ?? 'Unknown'] ?? HEALTH_MARKS['Unknown'];

/**
 * Every node reachable from the start along the edges (downstream) or against them (upstream), with its distance in edges; the start
 * itself excluded. Breadth first, so the distance is the shortest one; a depth bounds it.
 */
export function reachable(start: string, edges: readonly { source: string; target: string }[], direction: 'up' | 'down', depth = Infinity): Map<string, number> {
  const next = new Map<string, string[]>();
  for (const e of edges) {
    const [from, to] = direction === 'down' ? [e.source, e.target] : [e.target, e.source];
    (next.get(from) ?? next.set(from, []).get(from)!).push(to);
  }
  const seen = new Map<string, number>();
  let frontier = [start];
  for (let d = 1; d <= depth && frontier.length; d++) {
    const found: string[] = [];
    for (const n of frontier) {
      for (const m of next.get(n) ?? []) {
        if (m !== start && !seen.has(m)) { seen.set(m, d); found.push(m); }
      }
    }
    frontier = found;
  }
  return seen;
}

/** Whether an edge lies on a path through the selected node: between upstream nodes towards it, or from it on through downstream ones. */
export function onChain(source: string, target: string, selected: string, chain: { up: ReadonlyMap<string, number>; down: ReadonlyMap<string, number> }): boolean {
  return (chain.up.has(source) && (target === selected || chain.up.has(target)))
    || ((source === selected || chain.down.has(source)) && chain.down.has(target));
}

/**
 * What the graph draws. In focus, only the focused node's chain within the depth. Services outside the chosen health states are hidden
 * with their edges (and counted). A database or destination of a collapsed type is folded: it is named on the card of every drawn node it
 * has an edge with (a shared database on each of its users), and a path through it (producer → destination → consumer) becomes one edge
 * "via" it, so no relationship is lost and none is made up. The selection is never folded.
 */
export function visible(nodes: readonly GraphNode[], edges: readonly GraphEdge[], filter: GraphFilter): GraphView {
  const chain = filter.focus
    ? new Set([filter.focus, ...reachable(filter.focus, edges, 'up', filter.depth).keys(), ...reachable(filter.focus, edges, 'down', filter.depth).keys()])
    : null;
  const inChain = nodes.filter(n => !chain || chain.has(n.id));
  const healthy = inChain.filter(n => n.type !== 'service' || n.id === filter.keep || filter.health.has(n.health ?? 'Unknown'));
  const folds = (n: GraphNode) => filter.collapse.has(n.type) && n.id !== filter.keep;
  const shown = healthy.filter(n => !folds(n));
  const ids = new Set(shown.map(n => n.id));
  const foldedIds = new Set(healthy.filter(folds).map(n => n.id));
  const byId = new Map(nodes.map(n => [n.id, n]));

  // Each folded node's drawn neighbours, either way, and the relation of the first edge with each.
  const neighbours = new Map<string, Map<string, string>>();
  for (const e of edges) {
    for (const [f, other] of [[e.target, e.source], [e.source, e.target]]) {
      if (foldedIds.has(f) && ids.has(other)) {
        const m = neighbours.get(f) ?? neighbours.set(f, new Map()).get(f)!;
        if (!m.has(other)) m.set(other, e.label);
      }
    }
  }
  const folded = new Map<string, Folded[]>();
  for (const [f, m] of neighbours) {
    for (const [other, relation] of m) (folded.get(other) ?? folded.set(other, []).get(other)!).push({ node: byId.get(f)!, relation, shared: m.size - 1 });
  }

  // A path from a drawn node through folded ones to a drawn node: one edge, "via" the folded nodes on it.
  const out = new Map<string, GraphEdge[]>();
  for (const e of edges) (out.get(e.source) ?? out.set(e.source, []).get(e.source)!).push(e);
  const via = new Map<string, { source: string; target: string; through: Set<string>; inferred: boolean }>();
  for (const a of ids) {
    const stack = (out.get(a) ?? []).filter(e => foldedIds.has(e.target)).map(e => ({ at: e.target, through: [e.target], inferred: e.confidence.toLowerCase() !== 'observed' }));
    const seen = new Set<string>();
    while (stack.length) {
      const { at, through, inferred } = stack.pop()!;
      if (seen.has(at)) continue;
      seen.add(at);
      for (const e of out.get(at) ?? []) {
        const weak = inferred || e.confidence.toLowerCase() !== 'observed';
        if (foldedIds.has(e.target)) stack.push({ at: e.target, through: [...through, e.target], inferred: weak });
        else if (ids.has(e.target) && e.target !== a) {
          const key = `via:${a}>${e.target}`;
          const v = via.get(key) ?? via.set(key, { source: a, target: e.target, through: new Set(), inferred: false }).get(key)!;
          through.forEach(t => v.through.add(t));
          v.inferred ||= weak;
        }
      }
    }
  }
  const inChainIds = new Set(inChain.map(n => n.id));
  const present = new Set(healthy.map(n => n.id));
  const chainEdges = edges.filter(e => inChainIds.has(e.source) && inChainIds.has(e.target));
  return {
    nodes: shown,
    edges: [
      ...edges.filter(e => ids.has(e.source) && ids.has(e.target)),
      ...[...via].map(([id, v]) => ({ id, source: v.source, target: v.target, kind: 'via' as const, confidence: v.inferred ? 'Inferred' : 'Observed',
        label: `via ${[...v.through].map(t => `${typeOf(byId.get(t)!.type).mark} ${byId.get(t)!.name}`).join(', ')}` })),
    ],
    folded,
    foldedCount: foldedIds.size,
    hiddenNodes: inChain.length - healthy.length,
    hiddenEdges: chainEdges.filter(e => !present.has(e.source) || !present.has(e.target)).length,
  };
}

/**
 * What the graph says about a node: who calls it (upstream: affected if it fails, as far as the graph can tell) and what it calls
 * (downstream: where a problem it shows could come from), directly and in all. Reachability only, never measured impact.
 */
export function impact(id: string, nodes: readonly GraphNode[], edges: readonly GraphEdge[]) {
  const byId = new Map(nodes.map(n => [n.id, n]));
  const side = (direction: 'up' | 'down') => {
    const all = [...reachable(id, edges, direction)].map(([n, d]) => ({ node: byId.get(n)!, distance: d })).filter(x => x.node)
      .sort((a, b) => a.distance - b.distance || a.node.name.localeCompare(b.node.name));
    return { direct: all.filter(x => x.distance === 1).map(x => x.node), all: all.map(x => x.node) };
  };
  return { up: side('up'), down: side('down') };
}

/** Counts by kind, as words: "3 services, 1 database". */
export function countByType(nodes: readonly GraphNode[]): string {
  return NODE_TYPES.map(t => ({ t, n: nodes.filter(x => x.type === t.type).length })).filter(x => x.n)
    .map(x => `${x.n} ${x.n === 1 ? x.t.one : x.t.word.toLowerCase()}`).join(', ') || 'none';
}

/** The nodes whose name contains the query, case ignored; none for a blank query. */
export function matching(nodes: readonly GraphNode[], query: string): GraphNode[] {
  const q = query.trim().toLowerCase();
  return q ? nodes.filter(n => n.name.toLowerCase().includes(q)) : [];
}

/** A name cut to fit a card, keeping its end (a destination's or host's distinguishing part is often last). */
export function fitName(name: string, max = 26): string {
  return name.length <= max ? name : `${name.slice(0, Math.ceil((max - 1) / 2))}…${name.slice(name.length - Math.floor((max - 1) / 2))}`;
}

/** A window's length as words: "15 min", "1 h", "7 d". */
export function windowText(seconds: number): string {
  if (seconds >= 86400 && seconds % 86400 === 0) return `${seconds / 86400} d`;
  if (seconds >= 3600 && seconds % 3600 === 0) return `${seconds / 3600} h`;
  return seconds >= 3600 ? `${(seconds / 3600).toFixed(1)} h` : `${Math.max(1, Math.round(seconds / 60))} min`;
}

/**
 * An edge's figures in the window, as short text. "no data": there are no figures for it (none returned, or an integration's edge);
 * "0 calls": there are, and it had none. The error rate is shown with the calls (0% is a figure); p95 only where the figures carry one.
 */
export function edgeFigures(stats: { count: number; errorRate: number; p95Ms?: number | null } | undefined, windowSeconds: number): string {
  if (!stats) return 'no data';
  if (stats.count === 0) return '0 calls';
  const rate = stats.count / Math.max(windowSeconds, 1);
  const parts = [rate >= 10 ? `${Math.round(rate)}/s` : rate >= 0.1 ? `${rate.toFixed(1)}/s` : `${stats.count} calls`,
    `${(stats.errorRate * 100).toFixed(stats.errorRate > 0 && stats.errorRate < 0.01 ? 2 : 1)}% err`];
  if (stats.p95Ms != null) parts.push(`p95 ${stats.p95Ms >= 1000 ? `${(stats.p95Ms / 1000).toFixed(1)} s` : `${Math.round(stats.p95Ms)} ms`}`);
  return parts.join(' · ');
}
