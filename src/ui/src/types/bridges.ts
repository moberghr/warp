// Bridge listeners (#441). Mirrors Warp.Core/Models/BridgeListenerModel.cs, serialized camelCase.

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
  received: number;
  duplicates: number;
  unmapped: number;
}
