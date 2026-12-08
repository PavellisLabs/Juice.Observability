/** A column per step along the edges, left to right; a row per node in its column. */
export const LAYER_GAP = 240;
export const ROW_GAP = 64;

export interface Point { x: number; y: number }

/** Where each node goes, and for an edge that skips columns, the corners of its path (null: a plain connector). */
export interface Layered { nodes: Map<string, Point>; bends: (Point[] | null)[] }

/**
 * A left-to-right layered drawing, as GitHub Actions draws jobs: a node's column is the longest path of edges reaching it, so every edge
 * points right. An edge that skips columns gets a lane in each column it crosses, so it never runs behind a card. Within a column, nodes
 * and lanes are ordered by the mean row of their neighbours (a few sweeps each way), which keeps edges short and crossings few. A cycle is cut
 * at the edge that closes it, for layering only (the edge is still drawn, as a plain connector).
 */
export function layeredPositions(nodes: readonly string[], edges: readonly { source: string; target: string }[]): Layered {
  const known = new Set(nodes);
  const out = new Map(nodes.map(n => [n, [] as string[]]));
  const into = new Map(nodes.map(n => [n, [] as string[]]));
  // The edges that layer the drawing: not one closing a cycle (found depth-first in input order, so the result is stable), a self-call or
  // one to an unknown node.
  const layering = new Set<number>();
  const state = new Map<string, 'open' | 'done'>();
  const visit = (n: string) => {
    state.set(n, 'open');
    edges.forEach((e, i) => {
      if (e.source !== n || !known.has(e.target) || e.source === e.target || state.get(e.target) === 'open') return;
      layering.add(i);
      out.get(n)!.push(e.target);
      into.get(e.target)!.push(n);
      if (!state.has(e.target)) visit(e.target);
    });
    state.set(n, 'done');
  };
  for (const n of nodes) if (!state.has(n)) visit(n);

  // The longest path to each node, in an order where every node comes after its sources.
  const layer = new Map<string, number>();
  const waiting = new Map(nodes.map(n => [n, new Set(into.get(n))]));
  const ready = nodes.filter(n => waiting.get(n)!.size === 0);
  while (ready.length) {
    const n = ready.shift()!;
    layer.set(n, Math.max(0, ...into.get(n)!.map(p => layer.get(p)! + 1)));
    for (const t of out.get(n)!) {
      waiting.get(t)!.delete(n);
      if (waiting.get(t)!.size === 0) ready.push(t);
    }
  }

  // A lane per crossed column for each edge that skips columns, joined in a chain from its source to its target.
  const before = new Map(nodes.map(n => [n, [...into.get(n)!]]));
  const after = new Map(nodes.map(n => [n, [...out.get(n)!]]));
  const lanes = new Map<number, string[]>();
  for (const i of layering) {
    const { source, target } = edges[i];
    const chain: string[] = [];
    for (let l = layer.get(source)! + 1; l < layer.get(target)!; l++) {
      const lane = `\u0000${i}:${l}`;
      layer.set(lane, l);
      chain.push(lane);
    }
    if (!chain.length) continue;
    lanes.set(i, chain);
    const path = [source, ...chain, target];
    for (let k = 0; k < path.length - 1; k++) {
      (after.get(path[k]) ?? after.set(path[k], []).get(path[k])!).push(path[k + 1]);
      (before.get(path[k + 1]) ?? before.set(path[k + 1], []).get(path[k + 1])!).push(path[k]);
    }
  }

  const columns: string[][] = [];
  for (const [n, l] of layer) (columns[l] ??= []).push(n);
  const row = new Map<string, number>();
  const number = () => columns.forEach(c => c.forEach((n, i) => row.set(n, i - (c.length - 1) / 2)));
  number();
  const mean = (ns: string[] | undefined, own: number) => ns?.length ? ns.reduce((s, n) => s + row.get(n)!, 0) / ns.length : own;
  for (let sweep = 0; sweep < 4; sweep++) {
    for (const c of sweep % 2 === 0 ? columns : [...columns].reverse()) {
      const by = new Map(c.map(n => [n, mean((sweep % 2 === 0 ? before : after).get(n), row.get(n)!)]));
      c.sort((a, b) => by.get(a)! - by.get(b)!);
      number();
    }
  }

  const at = (n: string): Point => ({ x: layer.get(n)! * LAYER_GAP, y: row.get(n)! * ROW_GAP });
  // Through each lane: across its column at the lane's row, turning in the gaps between columns, as the plain connectors do.
  const bends = edges.map((e, i) => {
    const chain = lanes.get(i);
    if (!chain) return null;
    const points: Point[] = [];
    let y = at(e.source).y;
    for (const lane of chain) {
      const p = at(lane);
      points.push({ x: p.x - LAYER_GAP / 2, y }, { x: p.x - LAYER_GAP / 2, y: p.y }, { x: p.x + LAYER_GAP / 2, y: p.y });
      y = p.y;
    }
    points.push({ x: at(e.target).x - LAYER_GAP / 2, y: at(e.target).y });
    return points;
  });
  return { nodes: new Map(nodes.map(n => [n, at(n)])), bends };
}

/**
 * A path's corners as cytoscape's <c>segments</c> edge wants them: each as a weight along the line between the two nodes' centres
 * (0 at the source, 1 at the target) and a distance from that line, perpendicular, positive to the right of source → target.
 */
export function segmentsOf(source: Point, target: Point, points: readonly Point[]): { weights: number[]; distances: number[] } {
  const vx = target.x - source.x;
  const vy = target.y - source.y;
  const length = Math.hypot(vx, vy) || 1;
  return {
    weights: points.map(p => ((p.x - source.x) * vx + (p.y - source.y) * vy) / (length * length)),
    distances: points.map(p => (vx * (p.y - source.y) - vy * (p.x - source.x)) / length),
  };
}
