// The topology page's pure model (§8.35): lanes and columns for the layout, edge thickness and colour, the
// approximate/estimated/lower-bound markers, the links a node or edge opens, and the limits banner. No React here,
// so all of it is unit-tested.
import { encodeUrlSafeId } from '@/lib/urlSafeId';
import { DASHBOARD_LOCALE } from '@/utils/format';
import type { JobEdgeFilter, TopologyEdge, TopologyGraph, TopologyNode, TopologyNodeKind } from '@/types/topology';

/** Lane key for nodes with no application (feature off, or nothing to attribute it to). */
export const UNATTRIBUTED_LANE = '';

export const MIN_EDGE_WIDTH = 1;
export const MAX_EDGE_WIDTH = 8;

/** Error-rate thresholds, the same as the endpoint list: below 1 % neutral, 1–5 % amber, 5 % and up red. */
export const WARN_RATE = 0.01;
export const BAD_RATE = 0.05;

export type Column = 'entry' | 'middle' | 'outside';

export type ErrorTone = 'none' | 'ok' | 'warn' | 'bad';

export interface Lane {
  key: string;
  label: string;
  nodes: TopologyNode[];
  /** Edges with both ends in this lane. */
  edges: TopologyEdge[];
}

export interface LayoutInput {
  lanes: Lane[];
  /** Edges between lanes; drawn across the bands. */
  crossLaneEdges: TopologyEdge[];
}

/** Entry points on the left, the outside world on the right, everything Warp runs in between. */
export function columnOf(kind: TopologyNodeKind): Column {
  switch (kind) {
    case 'endpoint':
    case 'recurring':
    case 'external':
    case 'broker-source':
      return 'entry';
    case 'adapter':
    case 'webhook':
    case 'broker-target':
      return 'outside';
    default:
      return 'middle';
  }
}

export function laneOf(node: TopologyNode): string {
  return node.application ?? UNATTRIBUTED_LANE;
}

/**
 * Groups the graph into one lane per application (alphabetical, the unattributed lane last). With a single lane the
 * page draws no lane header: there is nothing to tell apart.
 */
export function buildLayoutInput(graph: Pick<TopologyGraph, 'nodes' | 'edges'>, minEdgeCount = 0): LayoutInput {
  const edges = graph.edges.filter((x) => x.count >= minEdgeCount);
  const laneByNode = new Map(graph.nodes.map((x) => [x.id, laneOf(x)]));
  const keys = [...new Set(graph.nodes.map(laneOf))].sort((a, b) => {
    if (a === UNATTRIBUTED_LANE) return 1;
    if (b === UNATTRIBUTED_LANE) return -1;

    return a.localeCompare(b);
  });

  const lanes = keys.map((key) => ({
    key,
    label: key === UNATTRIBUTED_LANE ? 'Unattributed' : key,
    nodes: graph.nodes.filter((x) => laneOf(x) === key),
    edges: edges.filter((x) => laneByNode.get(x.source) === key && laneByNode.get(x.target) === key),
  }));
  const crossLaneEdges = edges.filter((x) => laneByNode.get(x.source) !== laneByNode.get(x.target));

  return { lanes, crossLaneEdges };
}

/** Log-scaled so a 10× busier edge is visibly thicker without the busiest one swallowing the canvas. */
export function edgeWidth(count: number, maxCount: number): number {
  if (maxCount <= 0 || count <= 0) {
    return MIN_EDGE_WIDTH;
  }

  const share = Math.log1p(count) / Math.log1p(maxCount);

  return Math.round((MIN_EDGE_WIDTH + (MAX_EDGE_WIDTH - MIN_EDGE_WIDTH) * Math.min(1, share)) * 10) / 10;
}

export function errorTone(rate: number | null): ErrorTone {
  if (rate === null || Number.isNaN(rate)) return 'none';
  if (rate >= BAD_RATE) return 'bad';
  if (rate >= WARN_RATE) return 'warn';

  return 'ok';
}

/** Stroke colour per tone, as theme tokens so light and dark both work. */
export function toneColor(tone: ErrorTone): string {
  switch (tone) {
    case 'bad':
      return 'var(--destructive)';
    case 'warn':
      return 'oklch(0.77 0.16 70)';
    default:
      return 'var(--muted-foreground)';
  }
}

/** `≥` when rows were dropped (sampling, retention, a cap) so the count is a floor; `≈` when it was scaled up. */
export function countMarker(item: Pick<TopologyEdge, 'estimated' | 'lowerBound'>): '' | '≈' | '≥' {
  if (item.lowerBound) return '≥';
  if (item.estimated) return '≈';

  return '';
}

export function formatCount(count: number): string {
  if (count >= 1_000_000) return `${(count / 1_000_000).toFixed(1)}M`;
  if (count >= 10_000) return `${Math.round(count / 1000)}k`;
  if (count >= 1_000) return `${(count / 1000).toFixed(1)}k`;

  return String(count);
}

export function formatRate(rate: number | null): string {
  if (rate === null) return '–';
  if (rate === 0) return '0%';
  if (rate < 0.001) return '<0.1%';

  return `${(rate * 100).toFixed(rate < 0.1 ? 1 : 0)}%`;
}

export function formatMs(ms: number | null): string {
  if (ms === null) return '–';
  if (ms >= 60_000) return `${(ms / 60_000).toFixed(1)} min`;
  if (ms >= 1000) return `${(ms / 1000).toFixed(1)} s`;

  return `${Math.round(ms)} ms`;
}

/** Mirrors TopologyPostProcess.EdgeKey: two job types can be linked by two kinds of edge (published, continuation). */
export function edgeKey(edge: Pick<TopologyEdge, 'source' | 'target' | 'kind'>): string {
  return `${edge.source}->${edge.target}:${edge.kind}`;
}

/** The page a node opens, or null where there is none (the synthetic external entry). */
export function nodeLink(node: TopologyNode, graph: Pick<TopologyGraph, 'edges' | 'nodes'>): string | null {
  switch (node.kind) {
    case 'endpoint':
      return `/endpoints/${encodeURIComponent(encodeUrlSafeId(node.fullName))}`;
    case 'adapter':
      return `/adapters/${encodeURIComponent(node.adapter ?? node.fullName)}`;
    case 'webhook':
      return `/webhooks/group/type/${encodeURIComponent(node.fullName)}`;
    case 'recurring':
      return `/recurring/${encodeUrlSafeId(node.fullName)}`;
    case 'broker-source':
    case 'broker-target':
      return node.queueId ? `/bridges/${encodeURIComponent(node.queueId)}` : '/bridges';
    case 'message':
      return '/messages/enqueued';
    case 'batch':
      return '/batches/processing';
    case 'job': {
      if (node.fullName === '{other}') return null;
      // A handler routed from several message types has no single job list; its edges open each one.
      if (node.identifiedBy === 'handler' && graph.edges.filter((x) => x.target === node.id && x.kind === 'routed').length > 1) return null;
      const target = jobTarget(node, graph);

      return jobListUrl(target.type, { ...target.filter, anyVersion: 'true' });
    }
    default:
      return null;
  }
}

/**
 * The page an edge opens: for an edge into a job, the job list narrowed to exactly that pair (and the covered
 * window); for a call or webhook, the adapter or webhook page; null for an edge into a message or batch.
 */
export function edgeLink(edge: TopologyEdge, graph: Pick<TopologyGraph, 'nodes' | 'edges' | 'coveredFrom' | 'to'>): string | null {
  const byId = new Map(graph.nodes.map((x) => [x.id, x]));
  const source = byId.get(edge.source);
  const target = byId.get(edge.target);
  if (!target) return null;

  if (edge.kind === 'call' || edge.kind === 'webhook') {
    return nodeLink(target, graph);
  }

  if (target.kind !== 'job' || target.fullName === '{other}' || source?.fullName === '{other}') {
    return null;
  }

  // A routed edge names its own message type: a handler can handle several, and its node only picks one.
  const { type, filter } = edge.kind === 'routed' && source
    ? { type: source.fullName, filter: { handler: target.fullName } }
    : jobTarget(target, graph);
  // Node names carry no assembly version; the job rows do, so the list matches any version.
  const window: JobEdgeFilter = { from: graph.coveredFrom, to: graph.to, anyVersion: 'true' };
  const pair: JobEdgeFilter = {};
  if (source && (edge.kind === 'published' || edge.kind === 'continuation')) {
    const byHandler = source.identifiedBy === 'handler';
    if (edge.kind === 'published') {
      if (byHandler) pair.spawnedByHandler = source.fullName;
      else pair.spawnedByType = source.fullName;
    } else if (byHandler) {
      pair.parentHandler = source.fullName;
    } else {
      pair.parentType = source.fullName;
    }
  } else if (source && edge.kind === 'routed') {
    pair.parentKind = 'Message';
    pair.parentType = source.fullName;
  } else if (source && edge.kind === 'batch') {
    // A batch's name is free text, and an unnamed batch stores none: its children are matched by a nameless batch parent.
    pair.parentKind = 'Batch';
    if (source.fullName === '') pair.parentUnnamed = 'true';
    else pair.parentType = source.fullName;
  }

  return jobListUrl(type, { ...filter, ...window, ...pair });
}

/** Builds the job-list URL; the filter rides the query string. */
export function jobListUrl(type: string, filter: JobEdgeFilter = {}): string {
  const query = new URLSearchParams();
  for (const [key, value] of Object.entries(filter)) {
    if (value) query.set(key, value);
  }
  const suffix = query.toString();

  return `/jobs/by-type/${encodeURIComponent(type)}${suffix ? `?${suffix}` : ''}`;
}

/** Reads the edge filters back from the job list's query string. */
export function parseJobEdgeFilter(params: URLSearchParams): JobEdgeFilter | undefined {
  const keys: (keyof JobEdgeFilter)[] = ['from', 'to', 'handler', 'spawnedByType', 'spawnedByHandler', 'parentType', 'parentHandler', 'parentKind', 'parentUnnamed', 'anyVersion'];
  const filter: JobEdgeFilter = {};
  let any = false;
  for (const key of keys) {
    const value = params.get(key);
    if (value) {
      filter[key] = value;
      any = true;
    }
  }

  return any ? filter : undefined;
}

/** One line per limit that applies to this graph, for the banner under the controls. */
export function limitsOf(graph: TopologyGraph): string[] {
  const limits: string[] = [];
  const retentionHours = Math.round(graph.retentionSeconds / 3600);
  if (graph.retentionClamped) {
    limits.push(`Window clamped to job retention: completed jobs are kept for ${retentionHours} h.`);
  }
  if (graph.truncated) {
    const minutes = Math.max(1, Math.round((Date.parse(graph.to) - Date.parse(graph.coveredFrom)) / 60_000));
    limits.push(`Row cap reached (${graph.maxJobRows.toLocaleString(DASHBOARD_LOCALE)} jobs): showing the last ${minutes} min of the window.`);
  }
  if (graph.adapterRowsTruncated) {
    limits.push('Outbound-call row cap reached: call counts are lower bounds (≥).');
  }
  if (graph.nodes.some((x) => x.estimated) || graph.edges.some((x) => x.estimated)) {
    limits.push('Some call counts are scaled up from sampled rows (≈).');
  }
  if (graph.nodes.some((x) => x.lowerBound) || graph.edges.some((x) => x.lowerBound)) {
    limits.push('Some counts are lower bounds (≥): sampling or retention dropped rows inside the window.');
  }
  if (graph.nodes.some((x) => x.successesNotRecorded)) {
    limits.push('Some adapters record failures only: their successful calls are not drawn.');
  }
  if (graph.edges.some((x) => !x.exact)) {
    limits.push('Dashed edges are approximate: an outbound call is attributed to the job running at that moment in its trace.');
  }
  if (graph.foldedNodes > 0) {
    limits.push(`${graph.foldedNodes} low-traffic job types folded into {other} to keep the graph readable.`);
  }
  if (graph.compare?.truncated) {
    limits.push('The previous window also hit the row cap: compare the newest part only.');
  }

  return limits;
}

/** Relative change against the previous window; null when there is nothing to compare with. */
export function delta(current: number, previous: number | undefined): number | null {
  if (previous === undefined || previous === 0) return null;

  return (current - previous) / previous;
}


// A job node's list: a type node lists its type; a handler node lists the message type it was routed from,
// narrowed to that handler.
function jobTarget(node: TopologyNode, graph: Pick<TopologyGraph, 'edges' | 'nodes'>): { type: string; filter: JobEdgeFilter } {
  if (node.identifiedBy !== 'handler') {
    return { type: node.fullName, filter: {} };
  }

  const routed = graph.edges.find((x) => x.target === node.id && x.kind === 'routed');
  const message = routed ? graph.nodes.find((x) => x.id === routed.source) : undefined;

  return { type: message?.fullName ?? node.fullName, filter: { handler: node.fullName } };
}
