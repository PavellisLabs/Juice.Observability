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

  it('lays out a cycle, a self-call and an edge to an unknown node without failing, and draws them plainly', () => {
    const { nodes, bends } = layeredPositions(['a', 'b'], [{ source: 'a', target: 'b' }, { source: 'b', target: 'a' }, { source: 'a', target: 'a' }, { source: 'a', target: 'x' }]);
    expect([column(nodes, 'a'), column(nodes, 'b')]).toEqual([0, 1]);
    expect(bends).toEqual([null, null, null, null]);
  });

  it('gives a corner as cytoscape\'s weight along the line and distance from it', () => {
    const { weights, distances } = segmentsOf({ x: 0, y: 0 }, { x: 100, y: 0 }, [{ x: 50, y: 20 }, { x: 25, y: -10 }]);
    expect(weights).toEqual([0.5, 0.25]);
    expect(distances).toEqual([20, -10]);
  });
});
