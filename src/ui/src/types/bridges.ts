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
  lastReceiveAt: string | null;
  lastErrorAt: string | null;
  received: number;
  duplicates: number;
  unmapped: number;
}
