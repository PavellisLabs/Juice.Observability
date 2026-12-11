import { LAYER_GAP, ROW_GAP, layeredPositions, segmentsOf } from '../../projects/juice-js/observability/src/lib/shared/layered-layout';

const column = (p: Map<string, { x: number; y: number }>, n: string) => p.get(n)!.x / LAYER_GAP;

describe('the dependency graph\'s layered layout', () => {
  it('puts every node right of what calls it, at its longest path', () => {
    const { nodes } = layeredPositions(['db', 'api', 'web', 'queue'], [
      { source: 'web', target: 'api' }, { source: 'api', target: 'db' }, { source: 'web', target: 'db' }, { source: 'api', target: 'queue' },
    ]);
    expect(['web', 'api', 'db', 'queue'].map(n => column(nodes, n))).toEqual([0, 1, 2, 2]);
  });

  it('spreads a column\'s nodes into rows, none on top of another', () => {
    const { nodes } = layeredPositions(['a', 'b', 'c', 'd'], [{ source: 'a', target: 'b' }, { source: 'a', target: 'c' }, { source: 'a', target: 'd' }]);
    expect(new Set(['b', 'c', 'd'].map(n => nodes.get(n)!.y)).size).toBe(3);
    expect(new Set(['b', 'c', 'd'].map(n => nodes.get(n)!.x)).size).toBe(1);
  });

  it('keeps each chain on its own row (no crossing)', () => {
    const { nodes } = layeredPositions(['a1', 'b1', 'b2', 'a2'], [{ source: 'a1', target: 'a2' }, { source: 'b1', target: 'b2' }]);
    expect(nodes.get('a1')!.y).toBe(nodes.get('a2')!.y);
    expect(nodes.get('b1')!.y).toBe(nodes.get('b2')!.y);
  });

  it('routes an edge that skips a column through a lane no card is in', () => {
    const edges = [{ source: 'web', target: 'api' }, { source: 'api', target: 'db' }, { source: 'web', target: 'db' }];
    const { nodes, bends } = layeredPositions(['web', 'api', 'db'], edges);
    expect(bends[0]).toBeNull();
    expect(bends[1]).toBeNull();
    const lane = bends[2]!;
    // Across the api column at a row of its own, and every corner in a gap between columns or on the lane.
    const across = lane.filter(p => p.x === nodes.get('api')!.x + LAYER_GAP / 2)[0];
    expect(Math.abs(across.y - nodes.get('api')!.y)).toBeGreaterThanOrEqual(ROW_GAP);
    expect(lane.every(p => (p.x / LAYER_GAP) % 1 === 0.5)).toBe(true);
  });

  it('lays out a cycle, a self-call and an edge to an unknown node without failing; the edge closing the cycle returns over the top', () => {
    const { nodes, bends, back } = layeredPositions(['a', 'b'], [{ source: 'a', target: 'b' }, { source: 'b', target: 'a' }, { source: 'a', target: 'a' }, { source: 'a', target: 'x' }]);
    expect([column(nodes, 'a'), column(nodes, 'b')]).toEqual([0, 1]);
    expect(back).toEqual([false, true, true, false]);
    // The forward edge plain; the back edge over the top of both cards (a lane above every card's top edge); the self-call a renderer loop.
    expect([bends[0], bends[2], bends[3]]).toEqual([null, null, null]);
    const lane = bends[1]!;
    // Out of b's right, up in the gap after it, back along a lane above both cards, down in the gap before a, into a's left.
    expect(lane.map(p => Math.sign(p.x - nodes.get('b')!.x))).toEqual([1, 1, -1, -1]);
    expect(lane.slice(1, 3).every(p => p.y < Math.min(nodes.get('a')!.y, nodes.get('b')!.y) - 22)).toBe(true);
    expect([lane[0].y, lane[3].y]).toEqual([nodes.get('b')!.y, nodes.get('a')!.y]);
    expect(lane[3].x).toBeLessThan(nodes.get('a')!.x - LAYER_GAP / 2);
  });

  /** Every edge: forward ones point right (column grows), back ones left, and between them they are all there, in input order. */
  const directions = (nodes: Map<string, { x: number; y: number }>, edges: { source: string; target: string }[], back: boolean[]) =>
    edges.map((e, i) => (back[i] ? column(nodes, e.target) <= column(nodes, e.source) : column(nodes, e.target) > column(nodes, e.source)));

  it('cuts overlapping cycles at one edge each, keeping every edge and every other one pointing right', () => {
    // a → b → c → a and b → d → b share b; c → e leaves the cycles.
    const edges = [{ source: 'a', target: 'b' }, { source: 'b', target: 'c' }, { source: 'c', target: 'a' }, { source: 'b', target: 'd' },
      { source: 'd', target: 'b' }, { source: 'c', target: 'e' }];
    const { nodes, back } = layeredPositions(['a', 'b', 'c', 'd', 'e'], edges);
    expect(back.length).toBe(edges.length);
    expect(back.filter(Boolean).length).toBe(2);
    expect(back[2] && back[4]).toBe(true);
    expect(directions(nodes, edges, back).every(Boolean)).toBe(true);
  });

  it('places a node reached by paths of different lengths at the longest, and lanes the shorter ones', () => {
    const edges = [{ source: 's', target: 'a' }, { source: 'a', target: 'b' }, { source: 'b', target: 't' }, { source: 's', target: 't' }, { source: 'a', target: 't' }];
    const { nodes, bends } = layeredPositions(['s', 'a', 'b', 't'], edges);
    expect(column(nodes, 't')).toBe(3);
    expect(bends[3]!.length).toBe(2 * 3 + 1);
    expect(bends[4]!.length).toBe(3 + 1);
  });

  it('routes an edge across many columns clear of every card', () => {
    const chain = Array.from({ length: 8 }, (_, i) => `n${i}`);
    const edges = [...chain.slice(1).map((n, i) => ({ source: chain[i], target: n })), { source: 'n0', target: 'n7' }];
    const { nodes, bends } = layeredPositions(chain, edges);
    const lane = bends[edges.length - 1]!;
    // Its runs across a column (the corners turn only in the gaps) pass a row away from that column's card.
    const runs = lane.slice(1).map((q, k) => [lane[k], q]).filter(([p, q]) => p.y === q.y && p.x !== q.x);
    for (const n of chain.slice(1, 7)) {
      const card = nodes.get(n)!;
      const over = runs.filter(([p, q]) => Math.min(p.x, q.x) < card.x && card.x < Math.max(p.x, q.x));
      expect(over.length).toBe(1);
      expect(Math.abs(over[0][0].y - card.y)).toBeGreaterThanOrEqual(ROW_GAP);
    }
    expect(lane.every(p => (p.x / LAYER_GAP) % 1 === 0.5)).toBe(true);
  });

  it('stacks disconnected parts top to bottom, largest first, lone nodes last, none overlapping', () => {
    const { nodes } = layeredPositions(['x1', 'x2', 'a', 'b', 'c', 'lone'], [{ source: 'a', target: 'b' }, { source: 'b', target: 'c' }, { source: 'x1', target: 'x2' }]);
    expect(nodes.get('a')!.y).toBeLessThan(nodes.get('x1')!.y);
    expect(nodes.get('x1')!.y).toBeLessThan(nodes.get('lone')!.y);
    const seen = new Set([...nodes.values()].map(p => `${p.x},${p.y}`));
    expect(seen.size).toBe(nodes.size);
  });

  it('draws the same topology the same way in whatever order it arrives', () => {
    const ids = Array.from({ length: 30 }, (_, i) => `s${String(i).padStart(2, '0')}`);
    const edges = ids.flatMap((n, i) => [ids[(i * 7 + 3) % 30], ids[(i * 11 + 5) % 30]].filter(t => t !== n).map(t => ({ id: `${n}>${t}`, source: n, target: t })));
    const shuffle = <T>(xs: T[], seed: number) => xs.map((x, i) => ({ x, k: (i * seed) % 97 })).sort((a, b) => a.k - b.k).map(v => v.x);
    const one = layeredPositions(ids, edges);
    const other = layeredPositions(shuffle(ids, 31), shuffle(edges, 53));
    for (const n of ids) expect(other.nodes.get(n)).toEqual(one.nodes.get(n));
    const byId = (l: typeof one, es: typeof edges) => new Map(es.map((e, i) => [e.id, [l.bends[i], l.back[i]]]));
    expect(byId(other, shuffle(edges, 53))).toEqual(byId(one, edges));
  });

  it('lays out a 400-node graph without overlaps, in time no worse than quadratic', () => {
    const graph = (size: number) => {
      const ids = Array.from({ length: size }, (_, i) => `n${i}`);
      return { ids, edges: ids.flatMap((n, i) => [1, 2, 3].map(k => ids[(i * k * 13 + k * 7) % size]).filter(t => t !== n).map(t => ({ source: n, target: t }))) };
    };
    const [small, large] = [graph(100), graph(400)];
    // Not a wall-clock bound, which a parallel run exceeds (#367): the 400-node layout against sixteen 100-node ones, timed side by side, so
    // both samples are as long and a loaded CPU slows them alike. Quadratic (each long edge gets a bend per layer it crosses) is about 1×;
    // under 3× leaves room for noise and still fails a cubic step (4×).
    const timed = (run: () => void) => { const started = performance.now(); run(); return performance.now() - started; };
    const best = { small: Infinity, large: Infinity };
    for (let round = 0; round < 3; round++) {
      best.small = Math.min(best.small, timed(() => { for (let k = 0; k < 16; k++) layeredPositions(small.ids, small.edges); }));
      best.large = Math.min(best.large, timed(() => layeredPositions(large.ids, large.edges)));
    }
    expect(best.large / best.small).toBeLessThan(3);
    const { nodes } = layeredPositions(large.ids, large.edges);
    expect(new Set([...nodes.values()].map(p => `${p.x},${p.y}`)).size).toBe(400);
  });

  it('gives a corner as cytoscape\'s weight along the line and distance from it', () => {
    const { weights, distances } = segmentsOf({ x: 0, y: 0 }, { x: 100, y: 0 }, [{ x: 50, y: 20 }, { x: 25, y: -10 }]);
    expect(weights).toEqual([0.5, 0.25]);
    expect(distances).toEqual([20, -10]);
  });
});
