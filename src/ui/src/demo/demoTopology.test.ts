import { describe, expect, it } from 'vitest';
import { demoTopology } from './data/topology';

describe('demo topology fixture', () => {
  const graph = demoTopology({ range: '1h' });
  const ids = new Set(graph.nodes.map((x) => x.id));

  it('only has edges between nodes it contains', () => {
    for (const edge of graph.edges) {
      expect(ids.has(edge.source)).toBe(true);
      expect(ids.has(edge.target)).toBe(true);
    }
  });

  it('shows every marker the page draws', () => {
    expect(graph.edges.some((x) => !x.exact)).toBe(true);
    expect(graph.edges.some((x) => x.estimated)).toBe(true);
    expect(graph.edges.some((x) => x.lowerBound)).toBe(true);
    expect(graph.nodes.some((x) => x.kind === 'webhook' && x.attempts !== null)).toBe(true);
    expect(graph.nodes.some((x) => x.badges?.circuitOpen)).toBe(true);
    expect(graph.applications.length).toBeGreaterThan(1);
  });

  it('keeps the application lane plus one hop', () => {
    const cut = demoTopology({ range: '1h', application: 'orders-api' });
    expect(cut.nodes.every((x) => x.application === 'orders-api' || cut.edges.some((e) => e.source === x.id || e.target === x.id))).toBe(true);
    expect(cut.nodes.some((x) => x.id.startsWith('adapter:'))).toBe(false);
  });

  it('returns a previous window with a new edge when comparing', () => {
    const compared = demoTopology({ range: '1h', compare: 'previous' });
    expect(compared.compare).not.toBeNull();
    expect(compared.edges.some((x) => !(`${x.source}->${x.target}:${x.kind}` in compared.compare!.edges))).toBe(true);
  });
});
