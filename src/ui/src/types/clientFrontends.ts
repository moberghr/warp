// Setup of browser frontends (§8.27) — mirrors Warp.Core.Models.ClientFrontendModels.

// ClientIngestRejection — numeric on the wire (§8.11), matching Warp.Core.ClientObservability.ClientIngestRejection.
export const ClientIngestRejection = {
  OriginNotAllowed: 1,
  OriginMissing: 2,
  UnknownKey: 3,
  InvalidName: 4,
  TooManyNames: 5,
  RateLimited: 6,
  TooLarge: 7,
  Malformed: 8,
} as const;

export interface ClientRejection {
  reason: number;
  /** What the requests claimed; `{none}` without an Origin, `{other}` beyond the cap on distinct origins. */
  origin: string;
  count: number;
  /** The start of the last hour with a refused request. */
  lastHour: string;
  isAllowedNow: boolean;
}

export interface ClientFrontendSetup {
  /** Where the answering process maps the ingest endpoint; null when it does not. */
  ingestPath: string | null;
  /** The last 24 hours. */
  rejections: ClientRejection[];
}
