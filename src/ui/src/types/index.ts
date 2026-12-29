// Mirrors Warp.Core.Enums.JobKind (EnumMirrorTests). Messages and batches are jobs that own child jobs.
export const JobKind = {
  Job: 1,
  Message: 2,
  Batch: 3,
} as const;
export type JobKind = (typeof JobKind)[keyof typeof JobKind];

export const State = {
  Enqueued: 1,
  Awaiting: 2,
  Processing: 3,
  Completed: 4,
  Failed: 5,
  Deleted: 6,
  Scheduled: 7,
} as const;
export type State = (typeof State)[keyof typeof State];

// Graceful: a delete was requested, the running job ends Deleted. GracefulFail: a cancel was requested,
// it ends Failed and is not retried.
export const CancellationMode = {
  None: 0,
  Graceful: 1,
  GracefulFail: 2,
} as const;
export type CancellationMode = (typeof CancellationMode)[keyof typeof CancellationMode];

export interface DashboardStatistics {
  total: number;
  pending: number;
  scheduled: number;
  created: number;
  completed: number;
  failed: number;
  processing: number;
  servers: number;
  /**
   * Jobs a worker is executing now, pipeline included, summed over the servers' last heartbeats (up to
   * HealthCheckInterval old when read);
   * null while no server reports it, absent from older servers. Never counts a finished job waiting for its
   * completion batch or a prefetched job no worker has started, which `processing` does.
   */
  runningJobs?: number | null;
  awaiting: number;
  deleted: number;
  batchesProcessing: number;
  batchesAwaiting: number;
  batchesDeleted: number;
  batchesCompleted: number;
  batchesFailed: number;
  messagesEnqueued: number;
  messagesProcessing: number;
  messagesCompleted: number;
  messagesFailed: number;
  messages: number;
  totalSucceeded: number;
  totalFailed: number;
  totalDeleted: number;
  totalCreated: number;
  adapterRecordsDropped: number;
  endpointRecordsDropped: number;
  clientRecordsDropped: number;
  /** Bridge send samples dropped by the send-stats recorder; absent from older servers. */
  bridgeRecordsDropped?: number;
  batches: number;
  databaseConnection: string | null;
  /**
   * Job types registered servers found unfinished jobs of at their start and cannot run (#558); absent from
   * older servers. Each server counted once, when it started.
   */
  unhandledJobTypes?: UnhandledJobType[];
}

export interface UnhandledJobType {
  /** The stored type name without its assembly part; the handler class's for `handler-not-found`. */
  name: string;
  /** The name was too long for the stored report and was cut: it finds no job. */
  nameCut?: boolean;
  /** `message` for a message not yet routed; the jobs-by-type list lists jobs only. */
  kind?: 'job' | 'message';
  problem: 'type-not-found' | 'no-handler' | 'handler-not-found';
  servers: UnhandledJobTypeServer[];
}

export interface UnhandledJobTypeServer {
  server: string;
  version: string | null;
  /** When the server started and counted; the count is not updated later. */
  checkedAt: string;
  jobs: number;
  /** The server's bounded read stopped before it had seen every job of the type: there are at least `jobs`. */
  jobsAtLeast?: boolean;
}

export interface JobModel {
  id: string;
  type: string;
  message: string;
  createTime: string;
  scheduleTime: string | null;
  processedTime: string | null;
  currentState: State;
  cancellationMode: CancellationMode;
  handlerType: string | null;
  /** The job's queue; set by the lists that take the queue filter. */
  queue?: string | null;
  /** Attempts already spent. Null/absent means the listing didn't compute it, not "never retried". */
  retryCount?: number | null;
}

export interface JobLogModel {
  id: string;
  eventType: string;
  timestamp: string;
  level: string;
  message: string;
  exception: string | null;
  durationMs: number | null;
  workerId: string | null;
  name: string | null;
  value: number | null;
}

/**
 * One page of a list that pages previous/next instead of by count (handler output, worker logs).
 * No total: counting a list that grows without bound costs a scan on every refresh.
 */
export interface PagedSlice<T> {
  items: T[];
  hasMore: boolean;
  /** The page actually read, after the server clamped it. */
  page: number;
  /** The page size actually used, after the server clamped it. */
  pageSize: number;
}

/** Current value of one bar a handler reported via IJobContext.ReportProgress. */
export interface JobProgressModel {
  /** Empty for the unnamed ReportProgress(int) bar. */
  name: string;
  value: number;
  updatedAt: string;
}


export interface JobGroupModel {
  id: string;
  kind: number;
  currentState: State;
  jobCount: number;
  createTime: string;
  type: string | null;
  payload: string | null;
  queue: string | null;
  totalJobs: number;
  completedJobs: number;
  failedJobs: number;
  deletedJobs: number;
  continuationOptions: number | null;
}

export interface ContinuationInfo {
  id: string;
  kind: number;
  currentState: State;
  type: string | null;
  handlerType: string | null;
}

export interface JobGroupDetailModel extends JobGroupModel {
  parentJobId: string | null;
  parentJobKind: number | null;
  traceId: string | null;
  spawnedJobsCount: number;
  /** First 50 continuation batches; continuationCount has the total. */
  continuations: ContinuationInfo[];
  continuationCount: number;
  /** Lifecycle events only; handler output and progress come from their own endpoints. */
  logs: JobLogModel[];
}

export interface UnifiedJobDetailModel {
  id: string;
  kind: number;
  type: string | null;
  currentState: State;
  createTime: string;
  cancellationMode: CancellationMode;
  message: string | null;
  handlerType: string | null;
  scheduleTime: string | null;
  retriedTimes: number;
  maxRetries: number;
  totalJobs: number;
  completedJobs: number;
  failedJobs: number;
  deletedJobs: number;
  continuationOptions: number | null;
  queue: string | null;
  traceId: string | null;
  parentJob: ContinuationInfo | null;
  spawnedByJob: ContinuationInfo | null;
  /** First UnifiedJobDetailModel.MaxRelatedJobs (50) continuations; continuationCount has the total. */
  continuations: ContinuationInfo[];
  continuationCount: number;
  /** First 50 spawned jobs; spawnedJobCount has the total. */
  spawnedJobs: ContinuationInfo[];
  spawnedJobCount: number;
  origin: JobOriginModel | null;
  /** The broker queue a bridge listener received this job from (#441). */
  bridgeSource?: JobBridgeSourceModel | null;
  /** The broker queue or topic a bridge send job sent to (#441). */
  bridgeTarget?: JobBridgeTargetModel | null;
  metadata: Record<string, string> | null;
  logs: JobLogModel[];
}

/** Mirrors Warp.Core/Models/JobBridgeModels.cs. `kind` is the broker's own string (e.g. "sqs"). */
export interface JobBridgeSourceModel {
  kind: string;
  address: string;
  messageId: string | null;
  sentAt: string | null;
  waitMs: number | null;
  attempt: number | null;
  senderJobId: string | null;
  senderJob: ContinuationInfo | null;
  viaKind: string | null;
  viaAddress: string | null;
  viaMessageId: string | null;
}

export interface JobBridgeTargetModel {
  kind: string;
  address: string;
  messageId: string | null;
}

export interface JobOriginModel {
  method: string;
  routeTemplate: string;
  user: string | null;
  callId: string;
  endpointId: string;
}

export interface TraceJobModel {
  id: string;
  kind: number;
  type: string | null;
  handlerType: string | null;
  currentState: State;
  parentJobId: string | null;
  spawnedByJobId: string | null;
  createTime: string;
  /** The broker queue a bridge listener received this job from (#441). */
  bridgeSource?: JobBridgeSourceModel | null;
  /** The broker queue or topic this bridge send job sent to (#441). */
  bridgeTarget?: JobBridgeTargetModel | null;
}

/** The trace's earliest jobs for the job graph, capped at 500; `isTruncated` says the trace has more. */
export interface TraceGraph {
  jobs: TraceJobModel[];
  isTruncated: boolean;
}

export interface RecurringJobModel {
  id: number;
  name: string;
  cron: string;
  type: string;
  nextExecution: string | null;
  // The scheduler's bookkeeping: the cron occurrence it last fired. A manual trigger never moves it,
  // so the pages show lastRunAt and only fall back to this (see recurringModel.lastRunTime).
  lastExecution: string | null;
  createdAt: string;
  disabledAt: string | null;
  // The last run is the newest non-skipped firing, scheduled or manual. lastRunAt, lastJobId,
  // lastState and lastRunCleanedUp all describe that one firing.
  hasLastRun: boolean;
  lastRunAt: string | null;
  lastJobId: string | null;
  // Live while the job row exists, then the outcome ExpirationCleanup stamped on the audit row.
  lastState: State | null;
  // lastState came from the stamp: the outcome is known, but there is no job detail page to open.
  lastRunCleanedUp: boolean;
  // The time zone id the cron is read in; null is UTC.
  timeZone: string | null;
  // No occurrence after this instant runs. With maxRuns, what ends the definition by itself.
  endAt: string | null;
  maxRuns: number | null;
  // Scheduled runs so far; manual triggers and skipped occurrences are not counted.
  runCount: number;
}

export interface RecurringJobDetailModel extends RecurringJobModel {
  message: string | null;
  updatedAt: string | null;
}

export interface RecurringJobHistoryModel {
  jobId: string | null;
  createdAt: string;
  // Whether there is still a job detail page to link to — the outcome below can outlive it.
  jobExists: boolean;
  type: string | null;
  currentState: State | null;
  skipped: boolean;
}

export interface ServerModel {
  id: string;
  serverName: string;
  /** The server's ApplicationName; null (or absent, from an older backend) when it names none. */
  application?: string | null;
  startedTime: string;
  lastHeartbeatTime: string;
  serviceCount: number;
  cpuUsagePercent: number | null;
  memoryWorkingSetBytes: number | null;
  /** The database clock minus this server's clock in ms, from its last heartbeat. */
  clockOffsetMs?: number | null;
  pausedAt: string | null;
  workers: WorkerModel[];
}

export interface ServerTaskSummary {
  taskName: string;
  lastStatus: string | null;
  lastMessage: string | null;
  lastRun: string | null;
  lastDurationMs: number | null;
  intervalSeconds: number | null;
  /** One schedule for the whole cluster, run by one server per tick (rule 6.23). */
  clusterWide?: boolean;
  nextRunAt?: string | null;
  lastServerId?: string | null;
  runningOn?: string | null;
}

export interface ServerLogModel {
  id: number;
  taskName: string;
  status: string;
  message: string | null;
  timestamp: string;
  durationMs: number | null;
}

export interface WorkerModel {
  workerId: string;
  startedTime: string;
  lastHeartbeatTime: string | null;
  currentJobId: string | null;
  currentJobType: string | null;
  queues: string | null;
  pollingIntervalMs: number | null;
  workerGroupId: string | null;
  workerGroupPausedAt: string | null;
}

export interface PagedList<T> {
  totalCount: number;
  pageCount: number;
  items: T[];
}

// BatchModel and MessageModel are now unified as JobGroupModel above

export interface BulkResult {
  succeeded: number;
  skipped: number;
}

export interface WorkerDetailModel {
  workerId: string;
  startedTime: string;
  lastHeartbeatTime: string | null;
  currentJobId: string | null;
  currentJobType: string | null;
  serverId: string;
  serverName: string;
  queues: string | null;
  pollingIntervalMs: number | null;
  serverPausedAt: string | null;
  workerGroupId: string | null;
  workerGroupPausedAt: string | null;
}

export interface WorkerJobLogModel {
  id: string;
  jobId: string;
  jobType: string | null;
  eventType: string;
  timestamp: string;
  level: string;
  message: string;
  exception: string | null;
  durationMs: number | null;
}

export interface TypeCountModel {
  type: string;
  count: number;
}

export interface QueueCountModel {
  queue: string;
  count: number;
}

export interface StatsHistoryPoint {
  hour: string;
  succeeded: number;
  failed: number;
}

export interface CounterModel {
  key: string;
  value: number;
}

export interface CounterHistoryPoint {
  hour: string;
  key: string;
  value: number;
}

export interface ConcurrencyLimitInfo {
  name: string;
  limit: number;
  updatedAt: string;
}

export interface RateLimitInfo {
  name: string;
  count: number;
  windowSeconds: number;
  updatedAt: string;
}

export interface SagaListItem {
  id: string;
  type: string;
  correlationKey: string;
  createdAt: string;
  updatedAt: string;
}

export interface SagaDetail {
  id: string;
  type: string;
  correlationKey: string;
  stateJson: string;
  createdAt: string;
  updatedAt: string;
  version: string;
}

export interface SagaActivityEntry {
  jobId: string;
  messageType: string;
  jobState: string;
  createTime: string;
  logs: JobLogModel[];
}

export interface SagaActivityResponse {
  entries: SagaActivityEntry[];
  totalInvocations: number;
  isTruncated: boolean;
}

export interface SagaStats {
  liveSagas: number;
  startedToday: number;
  completedToday: number;
}

export interface AuthStatus {
  authenticated: boolean;
}

export interface WarpAddonsInfo {
  /** Jobs > Retrying tab. Explicit host declaration, not marker detection — defaults true. */
  retry: boolean;
  concurrency: boolean;
  rateLimits: boolean;
  push: boolean;
  sagas: boolean;
  /** Bridge listeners page (#441). True where AddBridgeListener ran in this process; optional for older servers. */
  bridges?: boolean;
  adapters: boolean;
  endpoints: boolean;
  client: boolean;
  webhooks: boolean;
  applications: boolean;
  slo: boolean;
  /** Custom application metrics page. True where AddMetrics() ran (or the host forced ShowMetrics()). */
  metrics: boolean;
  /**
   * Seconds of silence after which an instance stops counting as live — the server's own
   * ApplicationInstanceStaleGrace. Optional: a pre-6.2 backend does not send it, and the dashboard
   * falls back to its historical 30s guess (lib/liveness).
   */
  instanceStaleAfterSeconds?: number;
  /** The Warp release serving this dashboard. Optional: a pre-7.2 backend does not send it. */
  version?: string;
}

export type {
  ServiceScope,
  BackgroundServiceStatus,
  BackgroundServiceLogSource,
  LogLevel,
  BackgroundServiceListItem,
  BackgroundServiceInstance,
  BackgroundServiceDetail,
  BackgroundServiceLeaseDto,
  BackgroundServiceLogDto,
} from './backgroundServices';
