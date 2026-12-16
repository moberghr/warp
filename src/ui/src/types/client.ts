// DTOs for client (browser) observability (§8.27). Mirror Warp.Core/Services/IClientEventQueryService.cs,
// serialized camelCase.

// ClientEventType enum — numeric on the wire (§8.11, starts at 1).
export const ClientEventType = {
  Error: 1,
  Vital: 2,
  Log: 3,
  Event: 4,
  Request: 5,
} as const;
export type ClientEventType = (typeof ClientEventType)[keyof typeof ClientEventType];

export interface ClientNameCount {
  name: string;
  count: number;
}

export interface ClientVitalStat {
  name: string;
  sampleCount: number;
  avgValue: number;
  /** The p75 value — Google's Core Web Vitals percentile. */
  p75Value: number;
}

export interface ClientHistoryPoint {
  hour: string;
  errors: number;
  logs: number;
  events: number;
  vitals: number;
  requests: number;
}

export interface ClientObservabilitySummary {
  application: string | null;
  errorCount: number;
  logCount: number;
  eventCount: number;
  vitalCount: number;
  /** Not part of errorRate. */
  requestCount: number;
  errorRate: number;
  topErrors: ClientNameCount[];
  topEvents: ClientNameCount[];
  vitals: ClientVitalStat[];
  history: ClientHistoryPoint[];
}

export interface ClientEventItem {
  id: string;
  application: string | null;
  type: ClientEventType;
  name: string | null;
  level: string | null;
  message: string | null;
  value: number | null;
  url: string | null;
  traceId: string | null;
  sessionId: string | null;
  timestamp: string;
}

export interface ClientEventPage {
  items: ClientEventItem[];
  total: number;
}

export interface ClientEventDetail extends ClientEventItem {
  stack: string | null;
  release: string | null;
  userAgent: string | null;
  remoteIp: string | null;
  properties: string | null;
  breadcrumbs: string | null;
  receivedAt: string;
}

/** One row on the unified session timeline — a client event (kind 'client') or a server endpoint call (kind 'endpoint'), joined by trace id. */
export interface ClientSessionEntry {
  kind: 'client' | 'endpoint';
  timestamp: string;
  traceId: string | null;
  eventId: string | null;
  type: ClientEventType | null;
  name: string | null;
  level: string | null;
  message: string | null;
  value: number | null;
  url: string | null;
  method: string | null;
  route: string | null;
  statusCode: number | null;
  durationMs: number | null;
  outcome: string | null;
}

export interface ClientSession {
  sessionId: string;
  application: string | null;
  /** The most recent 500 client events and 500 server calls, merged in time order. */
  entries: ClientSessionEntry[];
  /** Either source had older entries than the timeline shows. */
  isTruncated: boolean;
}

// One frontend's overview. Mirrors Warp.Core/Models/ClientApplicationOverviewModel.cs.

export interface ClientPeriod {
  errorCount: number;
  /** Events of every type. */
  eventCount: number;
  errorRate: number;
  sessionCount: number;
  sessionsWithErrors: number;
}

export interface ClientIssue {
  fingerprint: string;
  exceptionType: string;
  title: string;
  culprit: string;
  firstSeenAt: string;
  lastSeenAt: string;
  /** Since it was first seen, in any application that has it. */
  count: number;
  /** This application's: the sum of `trend`. */
  recentCount: number;
  /** By whole clock hours, the same ones as `hours`: the first also holds what came before the 24 hours began. */
  trend: number[];
  isNew: boolean;
  isRegressed: boolean;
  sessionsAffected: number;
  /** Null when the first occurrence is no longer stored or carried no release. */
  firstRelease: string | null;
  isNewInCurrentRelease: boolean;
  lastEventId: string | null;
  lastSessionId: string | null;
}

export interface ClientRelease {
  release: string;
  /** The release most of the latest events carry. */
  isCurrent: boolean;
  lastSeenAt: string;
  errorCount: number;
  sessionsWithErrors: number;
  newIssueCount: number;
}

export interface ClientRequestStat {
  method: string;
  path: string;
  count: number;
  failedCount: number;
  p75Ms: number;
  lastFailedTraceId: string | null;
}

export interface ClientServerFailure {
  /** An ErrorSource: Endpoint or Job. */
  source: number;
  name: string;
  application: string | null;
  timestamp: string;
  traceId: string;
  jobId: string | null;
  /** The job's attempt failed and it is not finished. */
  isRetrying: boolean;
  issueFingerprint: string | null;
  sessionId: string | null;
}

export interface ClientErrorSession {
  sessionId: string;
  errorCount: number;
  lastErrorAt: string;
  lastError: string;
  release: string | null;
}

export interface ClientApplicationOverview {
  application: string;
  current: ClientPeriod;
  /** Null when the stored events do not reach back to the period before. */
  previous: ClientPeriod | null;
  /** The 25 clock hours the last 24 hours touch, oldest first; they add up to `current`. */
  hours: { hour: string; errors: number; events: number }[];
  issues: ClientIssue[];
  issueCount: number;
  releases: ClientRelease[];
  vitals: ClientVitalStat[];
  requests: ClientRequestStat[];
  serverFailures: ClientServerFailure[];
  errorSessions: ClientErrorSession[];
  errorsAreCapped: boolean;
  /** The error counts are lower bounds. */
  errorCountsAreCapped: boolean;
  /** Vitals, requests and server failures cover the newest events of the day only. */
  latestEventsAreCapped: boolean;
}

export interface ClientIssueEvent {
  id: string;
  timestamp: string;
  message: string | null;
  url: string | null;
  release: string | null;
  sessionId: string | null;
  /** The trace of a request that failed shortly before: possibly related, by time only. */
  relatedTraceId: string | null;
}
