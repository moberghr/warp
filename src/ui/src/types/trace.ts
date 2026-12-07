// Unified trace view (§8.28) — everything for a trace id, unioned from the rows Warp already persists.
// Mirrors Warp.Core/Models/TraceOverviewModel.cs, serialized camelCase.

/** `broker`: a bridge's external queue or topic (#441), drawn from the jobs' own metadata. */
export type TraceSpanSource = 'client' | 'endpoint' | 'job' | 'adapter' | 'broker';

export interface TraceSpan {
  source: TraceSpanSource;
  id: string;
  /** For a broker span: its address (queue URL, topic ARN). */
  name: string;
  startTime: string;
  durationMs: number | null;
  status: string;
  isError: boolean;
  parentId: string | null;
  /** For a broker span: the broker's kind (e.g. "sqs"). */
  brokerKind?: string | null;
  /** For a received job's broker span: the envelope it came through before the queue (e.g. "sns"). */
  brokerViaKind?: string | null;
  /** For a received job's broker span: the envelope's address (the topic ARN). */
  brokerViaAddress?: string | null;
}

export interface TraceOverview {
  traceId: string;
  spans: TraceSpan[];
  jobCount: number;
  endpointCount: number;
  adapterCount: number;
  clientCount: number;
  /** Broker spans: queues a received job waited in, and targets of send jobs. Absent from older servers. */
  brokerCount?: number;
  errorCount: number;
  isTruncated: boolean;
}
