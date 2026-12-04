import type { TraceJobModel } from '@/types';

// The broker nodes of a trace's job graph (#441): the external queue a received job waited in, between the job that
// sent it (when that job is in this trace) and the job it became; and the target of a send job no job in this trace
// received. Pure, so the graph wiring is testable without React Flow.
export interface BrokerNode {
  id: string;
  kind: string;
  address: string;
  /** Time the message waited at the broker; null for a target leaf or without a sent time. */
  waitMs: number | null;
  /** The job before the queue: the sender, or the send job of a target leaf. Null for a foreign producer. */
  from: string | null;
  /** The job after the queue: the received job. Null for a target leaf. */
  to: string | null;
  /** The envelope the message came through before the queue (an SNS topic): its kind and address. */
  viaKind?: string | null;
  viaAddress?: string | null;
}

export function brokerNodes(jobs: TraceJobModel[]): BrokerNode[] {
  const inTrace = new Set(jobs.map((j) => j.id));
  const received = new Set<string>();
  const nodes: BrokerNode[] = [];

  for (const job of jobs) {
    const source = job.bridgeSource;
    if (!source) continue;
    const from = source.senderJobId && inTrace.has(source.senderJobId) ? source.senderJobId : null;
    if (from) received.add(from);
    nodes.push({
      id: `broker-in-${job.id}`,
      kind: source.kind,
      address: source.address,
      waitMs: source.waitMs,
      from,
      to: job.id,
      viaKind: source.viaKind,
      viaAddress: source.viaAddress,
    });
  }

  for (const job of jobs) {
    const target = job.bridgeTarget;
    if (!target || received.has(job.id)) continue;
    nodes.push({ id: `broker-out-${job.id}`, kind: target.kind, address: target.address, waitMs: null, from: job.id, to: null });
  }

  return nodes;
}
