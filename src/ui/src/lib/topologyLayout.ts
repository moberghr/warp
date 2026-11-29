// Lane layout for the topology page (§8.35). The whole graph is ranked left to right once with dagre (already a
// dependency via the trace page), cross-lane edges included, so a column means the same step in every lane; entry
// points are pinned to the first column and the outside world to the last, and the lanes are stacked vertically.
// Pure: positions in, positions out.
import dagre from '@dagrejs/dagre';
import { columnOf, type LayoutInput } from '@/lib/topologyModel';

export const NODE_WIDTH = 220;
export const NODE_HEIGHT = 84;
export const COLUMN_GAP = 90;
export const ROW_GAP = 28;
export const LANE_HEADER = 36;
export const LANE_PADDING = 24;
export const LANE_GAP = 24;

export interface PositionedNode {
  id: string;
  x: number;
  y: number;
}

export interface LaneBand {
  key: string;
  label: string;
  y: number;
  height: number;
}

export interface TopologyLayout {
  nodes: PositionedNode[];
  lanes: LaneBand[];
  width: number;
  /** Whether lane bands are drawn: not when everything sits in one lane. */
  showLanes: boolean;
}

export function layoutTopology(input: LayoutInput): TopologyLayout {
  const columnWidth = NODE_WIDTH + COLUMN_GAP;
  const showLanes = input.lanes.length > 1;
  const header = showLanes ? LANE_HEADER : 0;

  const allNodes = input.lanes.flatMap((x) => x.nodes);
  const { ranks, order } = rankGraph(
    allNodes.map((x) => x.id),
    [...input.lanes.flatMap((x) => x.edges), ...input.crossLaneEdges],
    allNodes.filter((x) => columnOf(x.kind) === 'middle').map((x) => x.id),
  );
  const middleColumns = Math.max(1, ranks.size === 0 ? 0 : Math.max(...ranks.values()) + 1);
  const outsideColumn = 1 + middleColumns;

  const nodes: PositionedNode[] = [];
  const lanes: LaneBand[] = [];
  let top = 0;
  const columnOfNode = (id: string, kind: Parameters<typeof columnOf>[0]) => {
    const column = columnOf(kind);

    return column === 'entry' ? 0 : column === 'outside' ? outsideColumn : 1 + (ranks.get(id) ?? 0);
  };

  input.lanes.forEach((lane) => {
    const columnById = new Map(lane.nodes.map((x) => [x.id, columnOfNode(x.id, x.kind)]));
    const rowY = laneRows(lane.nodes.map((x) => x.id), lane.edges, columnById, order);

    let bottom = 0;
    for (const node of lane.nodes) {
      const y = rowY.get(node.id) ?? 0;
      nodes.push({ id: node.id, x: columnById.get(node.id)! * columnWidth, y: top + header + LANE_PADDING + y });
      bottom = Math.max(bottom, y + NODE_HEIGHT);
    }

    const height = header + 2 * LANE_PADDING + Math.max(NODE_HEIGHT, bottom);
    lanes.push({ key: lane.key, label: lane.label, y: top, height });
    top += height + LANE_GAP;
  });

  return { nodes, lanes, width: (outsideColumn + 1) * columnWidth - COLUMN_GAP, showLanes };
}

// Vertical positions within one lane. A second dagre pass over the lane where an edge that skips columns gets a
// matching minimum length, so dagre reserves a row for it in every column it passes and no node sits on its path
// (otherwise a long edge reads as leaving the node it runs through). Within a column the rows keep dagre's order and
// are pushed apart where they would overlap. Positions are relative to the lane's top.
function laneRows(ids: string[], edges: { source: string; target: string }[], columnById: Map<string, number>, order: Map<string, number>): Map<string, number> {
  const graph = new dagre.graphlib.Graph();
  graph.setGraph({ rankdir: 'LR', nodesep: ROW_GAP, ranksep: COLUMN_GAP });
  graph.setDefaultEdgeLabel(() => ({}));
  for (const id of ids) {
    graph.setNode(id, { width: NODE_WIDTH, height: NODE_HEIGHT });
  }
  for (const edge of edges) {
    const span = (columnById.get(edge.target) ?? 0) - (columnById.get(edge.source) ?? 0);
    if (span > 0) {
      graph.setEdge(edge.source, edge.target, { minlen: span });
    }
  }
  dagre.layout(graph);

  const byColumn = new Map<number, string[]>();
  for (const id of ids) {
    const column = columnById.get(id) ?? 0;
    byColumn.set(column, [...(byColumn.get(column) ?? []), id]);
  }

  const y = new Map<string, number>();
  for (const column of byColumn.values()) {
    column.sort((a, b) => graph.node(a).y - graph.node(b).y || (order.get(a) ?? 0) - (order.get(b) ?? 0) || a.localeCompare(b));
    let next = Number.NEGATIVE_INFINITY;
    for (const id of column) {
      const top = Math.max(graph.node(id).y - NODE_HEIGHT / 2, next);
      y.set(id, top);
      next = top + NODE_HEIGHT + ROW_GAP;
    }
  }

  const minTop = Math.min(...y.values());
  for (const [id, value] of y) {
    y.set(id, value - minTop);
  }

  return y;
}

// The column of each middle node, from dagre's left-to-right ranking of the whole graph (entry and outside nodes take
// part so the ranks follow the real flow, then are pinned to their own columns), compacted to 0..n-1; and each node's
// vertical position, which orders the rows of a column.
function rankGraph(allIds: string[], edges: { source: string; target: string }[], middleIds: string[]): { ranks: Map<string, number>; order: Map<string, number> } {
  const ranks = new Map<string, number>();
  const order = new Map<string, number>();
  if (allIds.length === 0) {
    return { ranks, order };
  }

  const graph = new dagre.graphlib.Graph();
  graph.setGraph({ rankdir: 'LR', nodesep: ROW_GAP, ranksep: COLUMN_GAP });
  graph.setDefaultEdgeLabel(() => ({}));
  for (const id of allIds) {
    graph.setNode(id, { width: NODE_WIDTH, height: NODE_HEIGHT });
  }
  for (const edge of edges) {
    if (edge.source !== edge.target) {
      graph.setEdge(edge.source, edge.target);
    }
  }
  dagre.layout(graph);

  const xs = [...new Set(middleIds.map((id) => graph.node(id).x))].sort((a, b) => a - b);
  for (const id of middleIds) {
    ranks.set(id, xs.indexOf(graph.node(id).x));
  }
  for (const id of allIds) {
    order.set(id, graph.node(id).y);
  }

  return { ranks, order };
}
