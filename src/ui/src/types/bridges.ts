// Bridge queues (#441). Mirrors Warp.Core/Models/BridgeQueueModels.cs and BridgeListenerModel.cs, serialized camelCase.

export type BridgeListenerState = 'running' | 'failing' | 'stopped';

export interface BridgeListener {
  name: string;
  /** The broker's own kind string, e.g. "sqs". */
  kind: string;
  address: string;
  queue: string | null;
  state: BridgeListenerState;
  /** Servers running the listener now. */
  instances: number;
  /** When a server last started or re-registered it (hourly while running); null when only the serving process knows it. */
  lastSeenAt?: string | null;
  lastReceiveAt: string | null;
  lastErrorAt: string | null;
}

export interface BridgeQueueStats {
  received: number;
  duplicates: number;
  unmapped: number;
  receiveFailures: number;
  sent: number;
  sendFailures: number;
  waitP50Ms: number | null;
  waitP95Ms: number | null;
  sendP50Ms: number | null;
  sendP95Ms: number | null;
}

export interface BridgeQueue {
  id: string;
  kind: string;
  address: string;
  listeners: BridgeListener[];
  sentTo: boolean;
  stats: BridgeQueueStats;
}

/** One time bucket; `minutes` is its length (5-minute, hourly or daily tier). */
export interface BridgeQueuePoint {
  start: string;
  minutes: number;
  received: number;
  duplicates: number;
  unmapped: number;
  receiveFailures: number;
  sent: number;
  sendFailures: number;
}

export interface BridgeWarpQueueWait {
  queue: string;
  claimed: number;
  waitP50Ms: number | null;
  waitP95Ms: number | null;
}

export interface BridgeQueueDetail {
  queue: BridgeQueue;
  from: string;
  to: string;
  points: BridgeQueuePoint[];
  warpQueues: BridgeWarpQueueWait[];
}
