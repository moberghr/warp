import type { State } from '@/types';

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

/** The latest depth a listener read from the broker (approximate). */
export interface BridgeQueueDepth {
  messages: number;
  inFlight: number | null;
  /** Null when the broker does not report it (SQS does not, without CloudWatch). */
  oldestMessageAgeMs: number | null;
  measuredAt: string;
}

export interface BridgeQueue {
  id: string;
  kind: string;
  address: string;
  listeners: BridgeListener[];
  sentTo: boolean;
  stats: BridgeQueueStats;
  /** Null when no listener polls it or the broker cannot tell; absent from older servers. */
  depth?: BridgeQueueDepth | null;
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

/** One message a listener received, from the inbox row written with its job. Identity and timing only. */
export interface BridgeReceivedMessage {
  receivedAt: string;
  typeName: string | null;
  jobId: string | null;
  /** The job's current state; null once its row is gone. */
  jobState: State | null;
  /** The job's type as stored (assembly-qualified); null once its row is gone. */
  jobType: string | null;
  /** Received minus the broker's sent time. */
  waitMs: number | null;
  messageId: string | null;
}

/** Newest first; `next` is the cursor for the older page, null at the end. */
export interface BridgeReceivedPage {
  items: BridgeReceivedMessage[];
  next: string | null;
}

/** One message a bridge sent (successful sends only), from the sent-list row written off the send job. */
export interface BridgeSentMessage {
  sentAt: string;
  typeName: string | null;
  jobId: string;
  jobState: State | null;
  jobType: string | null;
  /** How long the send took. */
  sendMs: number | null;
  messageId: string | null;
}

export interface BridgeSentPage {
  items: BridgeSentMessage[];
  next: string | null;
}
