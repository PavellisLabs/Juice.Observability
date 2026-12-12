/** A column per step along the edges, left to right; a row per node in its column. */
export const LAYER_GAP = 240;
export const ROW_GAP = 64;

export interface Point { x: number; y: number }

/**
 * Where each node goes; for each edge (in input order) the corners of its path when it skips columns or points back (null: a plain
 * connector), and whether it points back (closes a cycle, or calls itself). The size is from the first node's centre to the last's.
 */
export interface Layered { nodes: Map<string, Point>; bends: (Point[] | null)[]; back: boolean[]; width: number; height: number; columns: number }

type Edge = { source: string; target: string; id?: string };
const order = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);

/**
 * A left-to-right layered drawing, as GitHub Actions draws jobs (Sugiyama: cycle cut, longest-path layers, barycentre ordering).
 * - Deterministic: nodes and edges are sorted by Id first, so the same topology gives the same drawing in whatever order it arrives.
 * - Cycles: a depth-first search from each node in Id order marks an edge to a node still on its path as a back edge. Back edges are left
 *   out of the layering only: every edge is still in the result, drawn from its own source to its own target, back over the top of its
 *   part in a return lane of its own (as a BPMN loop back), so it crosses no card. A self-call is left to the renderer (a loop).
 * - A node's column is the longest path of (forward) edges reaching it, so every forward edge points right. One that skips columns gets
 *   a lane in each column it crosses, so it never runs behind a card. Within a column, nodes and lanes are ordered by the mean row of
 *   their neighbours (four sweeps), which keeps edges short and crossings few.
 * - Each connected part is laid out alone and the parts are stacked top to bottom, largest first; lone nodes share a grid at the end.
 */
export function layeredPositions(nodes: readonly string[], edges: readonly Edge[]): Layered {
  const ids = [...new Set(nodes)].sort(order);
  const known = new Set(ids);
  const sorted = edges.map((_, i) => i).filter(i => known.has(edges[i].source) && known.has(edges[i].target))
    .sort((a, b) => order(edges[a].source, edges[b].source) || order(edges[a].target, edges[b].target) || order(edges[a].id ?? '', edges[b].id ?? '') || a - b);

  // The connected parts.
  const root = new Map(ids.map(n => [n, n]));
  const find = (n: string): string => (root.get(n) === n ? n : (root.set(n, find(root.get(n)!)), root.get(n)!));
  for (const i of sorted) root.set(find(edges[i].source), find(edges[i].target));
  const parts = new Map<string, string[]>();
  for (const n of ids) (parts.get(find(n)) ?? parts.set(find(n), []).get(find(n))!).push(n);
  const groups = [...parts.values()].sort((a, b) => b.length - a.length || order(a[0], b[0]));

  const positions = new Map<string, Point>();
  const bends: (Point[] | null)[] = edges.map(() => null);
  const back = edges.map(e => e.source === e.target);
  let top = 0;
  let columns = 1;
  const lone = groups.filter(g => g.length === 1).flat();
  for (const group of groups.filter(g => g.length > 1)) {
    const inGroup = new Set(group);
    const part = layoutPart(group, sorted.filter(i => inGroup.has(edges[i].source)), edges, bends, back);
    const ys = [...part.values()].map(p => p.y).concat(sorted.filter(i => inGroup.has(edges[i].source)).flatMap(i => bends[i]?.map(p => p.y) ?? []));
    const shift = top - Math.min(...ys);
    for (const [n, p] of part) positions.set(n, { x: p.x, y: p.y + shift });
    for (const i of sorted) if (inGroup.has(edges[i].source)) bends[i] = bends[i]?.map(p => ({ x: p.x, y: p.y + shift })) ?? null;
    columns = Math.max(columns, ...[...part.values()].map(p => p.x / LAYER_GAP + 1));
    top += Math.max(...ys) - Math.min(...ys) + ROW_GAP * 1.5;
  }
  // Lone nodes (no edge drawn to them here): a grid as wide as the widest part, at least four.
  const across = Math.max(columns, 4);
  lone.forEach((n, k) => positions.set(n, { x: (k % across) * LAYER_GAP, y: top + Math.floor(k / across) * ROW_GAP }));
  const all = [...positions.values()];
  return {
    nodes: new Map(nodes.filter(n => positions.has(n)).map(n => [n, positions.get(n)!])),
    bends, back,
    width: all.length ? Math.max(...all.map(p => p.x)) - Math.min(...all.map(p => p.x)) : 0,
    height: all.length ? Math.max(...all.map(p => p.y)) - Math.min(...all.map(p => p.y)) : 0,
    columns: all.length ? Math.round((Math.max(...all.map(p => p.x)) - Math.min(...all.map(p => p.x))) / LAYER_GAP) + 1 : 0,
  };
}

/** One connected part (its nodes sorted, its edges by sorted index): positions centred on row 0; fills in the part's bends and back edges. */
function layoutPart(nodes: string[], edgeIndices: number[], edges: readonly Edge[], bends: (Point[] | null)[], back: boolean[]): Map<string, Point> {
  const next = new Map(nodes.map(n => [n, [] as number[]]));
  for (const i of edgeIndices) next.get(edges[i].source)!.push(i);
  const out = new Map(nodes.map(n => [n, [] as string[]]));
  const into = new Map(nodes.map(n => [n, [] as string[]]));
  const layering: number[] = [];
  const state = new Map<string, 'open' | 'done'>();
  // Iterative depth-first search (a deep chain would overflow the call stack): an edge to a node still open closes a cycle.
  for (const startNode of nodes) {
    if (state.has(startNode)) continue;
    state.set(startNode, 'open');
    const stack: { n: string; k: number }[] = [{ n: startNode, k: 0 }];
    while (stack.length) {
      const top = stack[stack.length - 1];
      const list = next.get(top.n)!;
      if (top.k === list.length) { state.set(top.n, 'done'); stack.pop(); continue; }
      const i = list[top.k++];
      const t = edges[i].target;
      if (t === top.n || state.get(t) === 'open') { back[i] = true; continue; }
      layering.push(i);
      out.get(top.n)!.push(t);
      into.get(t)!.push(top.n);
      if (!state.has(t)) { state.set(t, 'open'); stack.push({ n: t, k: 0 }); }
    }
  }

  // The longest path to each node, in an order where every node comes after its sources.
  const layer = new Map<string, number>();
  const waiting = new Map(nodes.map(n => [n, into.get(n)!.length]));
  const ready = nodes.filter(n => waiting.get(n) === 0);
  for (let r = 0; r < ready.length; r++) {
    const n = ready[r];
    layer.set(n, Math.max(0, ...into.get(n)!.map(p => layer.get(p)! + 1)));
    for (const t of out.get(n)!) {
      waiting.set(t, waiting.get(t)! - 1);
      if (waiting.get(t) === 0) ready.push(t);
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
  const number = (c: string[]) => c.forEach((n, i) => row.set(n, i - (c.length - 1) / 2));
  columns.forEach(number);
  const mean = (ns: string[] | undefined, own: number) => ns?.length ? ns.reduce((s, n) => s + row.get(n)!, 0) / ns.length : own;
  for (let sweep = 0; sweep < 4; sweep++) {
    for (const c of sweep % 2 === 0 ? columns : [...columns].reverse()) {
      const by = new Map(c.map(n => [n, mean((sweep % 2 === 0 ? before : after).get(n), row.get(n)!)]));
      c.sort((a, b) => by.get(a)! - by.get(b)!);
      number(c);
    }
  }

  const at = (n: string): Point => ({ x: layer.get(n)! * LAYER_GAP, y: row.get(n)! * ROW_GAP });
  // Through each lane: across its column at the lane's row, turning in the gaps between columns, as the plain connectors do.
  for (const [i, chain] of lanes) {
    const points: Point[] = [];
    let y = at(edges[i].source).y;
    for (const lane of chain) {
      const p = at(lane);
      points.push({ x: p.x - LAYER_GAP / 2, y }, { x: p.x - LAYER_GAP / 2, y: p.y }, { x: p.x + LAYER_GAP / 2, y: p.y });
      y = p.y;
    }
    points.push({ x: at(edges[i].target).x - LAYER_GAP / 2, y: at(edges[i].target).y });
    bends[i] = points;
  }
  // Back over the top: out of the source's right into the gap, up it to a return lane above the part (one per edge, 10 px apart), left
  // along it, down the gap before the target and into its left, as a forward edge enters. Climbs and drops stay in the gaps.
  const top = Math.min(...nodes.map(n => at(n).y)) - ROW_GAP / 2 - 8;
  edgeIndices.filter(i => back[i] && edges[i].source !== edges[i].target).forEach((i, k) => {
    const [s, t] = [at(edges[i].source), at(edges[i].target)];
    const [y, out, into] = [top - k * 10, s.x + LAYER_GAP / 2 + 12 + k * 6, t.x - LAYER_GAP / 2 - 12 - k * 6];
    bends[i] = [{ x: out, y: s.y }, { x: out, y }, { x: into, y }, { x: into, y: t.y }];
  });
  return new Map(nodes.map(n => [n, at(n)]));
}

/** The same drawing with its columns `k` times as far apart (cards keep their size): corners and lanes stay in the gaps. */
export function spreadColumns(layout: Layered, k: number): Layered {
  const spread = (p: Point): Point => ({ x: p.x * k, y: p.y });
  return { ...layout, nodes: new Map([...layout.nodes].map(([id, p]) => [id, spread(p)])), bends: layout.bends.map(b => b?.map(spread) ?? null),
    width: layout.width * k };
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
