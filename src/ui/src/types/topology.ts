// Mirrors Warp.Core/Models/TopologyModel.cs (§8.35), serialized camelCase.

/** `broker-source`: a queue a bridge listener receives from; `broker-target`: where a bridge send goes (#441). */
export type TopologyNodeKind = 'endpoint' | 'recurring' | 'external' | 'message' | 'batch' | 'job' | 'adapter' | 'webhook' | 'broker-source' | 'broker-target';

export type TopologyEdgeKind =
  | 'published'
  | 'routed'
  | 'batch'
  | 'continuation'
  | 'recurring'
  | 'endpoint'
  | 'external'
  | 'call'
  | 'webhook'
  | 'sent'
  | 'received';

export interface TopologyBadges {
  slo: string | null;
  circuitOpen: boolean;
  openIssues: number;
  backlog: number | null;
}

export interface TopologyNode {
  id: string;
  kind: TopologyNodeKind;
  name: string;
  fullName: string;
  application: string | null;
  /** Adapter nodes: the adapter's name (it may contain dots, so it is never split from the operation). */
  adapter: string | null;
  /** Broker nodes: the queue's id on the Bridges page; absent from older servers. */
  queueId?: string | null;
  otherApplications: string[];
  identifiedBy: 'type' | 'handler' | null;
  queues: string[];
  badges: TopologyBadges | null;
  count: number;
  errors: number;
  errorRate: number | null;
  /** The denominator of errorRate: completed + failed jobs, calls, or settled deliveries. */
  finished: number;
  p50Ms: number | null;
  p95Ms: number | null;
  inFlight: number;
  statsSource: 'rows';
  estimated: boolean;
  lowerBound: boolean;
  successesNotRecorded: boolean;
  attempts: number | null;
  statuses: Record<string, number> | null;
}

export interface TopologyEdge {
  source: string;
  target: string;
  kind: TopologyEdgeKind;
  count: number;
  errors: number;
  errorRate: number | null;
  finished: number;
  p50Ms: number | null;
  p95Ms: number | null;
  queueWaitP50Ms: number | null;
  queueWaitP95Ms: number | null;
  inFlight: number;
  exact: boolean;
  estimated: boolean;
  lowerBound: boolean;
  attempts: number | null;
}

export interface TopologySnapshot {
  count: number;
  errorRate: number | null;
  p95Ms: number | null;
}

export interface TopologyCompare {
  from: string;
  to: string;
  truncated: boolean;
  nodes: Record<string, TopologySnapshot>;
  edges: Record<string, TopologySnapshot>;
}

export interface TopologyGraph {
  from: string;
  to: string;
  coveredFrom: string;
  retentionClamped: boolean;
  truncated: boolean;
  adapterRowsTruncated: boolean;
  maxJobRows: number;
  retentionSeconds: number;
  application: string | null;
  applications: string[];
  foldedNodes: number;
  nodes: TopologyNode[];
  edges: TopologyEdge[];
  compare: TopologyCompare | null;
}

export type TopologyRange = '15m' | '1h' | '6h' | '24h';

export interface TopologyQuery {
  range: TopologyRange;
  application?: string;
  compare?: boolean;
}

/** The optional edge filters of GET jobs/by-type (JobListFilter). */
export interface JobEdgeFilter {
  from?: string;
  to?: string;
  handler?: string;
  spawnedByType?: string;
  spawnedByHandler?: string;
  parentType?: string;
  parentHandler?: string;
  /** 'Message' or 'Batch'. */
  parentKind?: string;
  /** 'true': the parent has no Type (a batch published without a name). */
  parentUnnamed?: string;
  /** 'true': match type and handler names in any assembly version (node names carry none). */
  anyVersion?: string;
}
