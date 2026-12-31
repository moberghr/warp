import { QueryClient } from '@tanstack/react-query';

export const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      staleTime: 5_000,
      gcTime: 5 * 60_000,
      refetchOnWindowFocus: false,
      retry: (failureCount, error: unknown) => {
        const status = (error as { response?: { status?: number } })?.response?.status;
        if (status === 401 || status === 403 || status === 404) {
          return false;
        }

        return failureCount < 2;
      },
    },
    mutations: {
      retry: false,
    },
  },
});

export const queryKeys = {
  dashboardStatus: ['dashboard', 'status'] as const,
  dashboardStats: (range?: string) => ['dashboard', 'stats', range ?? '24h'] as const,
  statsHistory: (hours: number) => ['stats', 'history', hours] as const,
  jobs: (state: string, page: number, pageSize: number) =>
    ['jobs', state, page, pageSize] as const,
  /**
   * Intentionally not under the 'jobs' prefix — see useRetryingJobsCount. Realtime invalidation
   * sweeps queryScopes.jobs on every finalized job, and this query backs an unindexed backlog scan.
   */
  retryingJobsCount: ['jobs-retrying-count'] as const,
  failedJobsByType: (type: string, queues: readonly string[], page: number, pageSize: number) =>
    ['jobs', 'failed', 'by-type', type, queues, page, pageSize] as const,
  /** A state's list narrowed to some queues (JobListPage's queue filter). */
  jobsInQueues: (state: string, queues: readonly string[], page: number, pageSize: number) =>
    ['jobs', state, 'in-queues', queues, page, pageSize] as const,
  /**
   * Not under the 'jobs' prefix, for the same reason as retryingJobsCount: a GROUP BY over every failed job,
   * which JobFinalized would otherwise rerun up to once a second while the Failed tab is open. It polls on
   * its own (FAILED_TYPES_POLL_MS) and the job mutations invalidate it directly.
   */
  failedJobTypes: ['jobs-failed-types'] as const,
  /** Per-queue counts of one state, the queue filter's options. Off the 'jobs' prefix for failedJobTypes' reason. */
  jobQueueCounts: (state: string) => [...queryScopes.jobQueueCounts, state] as const,
  /** Under ['jobs'] on purpose for now: moving it needs the metrics read narrowed first (see JobsByTypePage). */
  jobMetrics: ['jobs', 'metrics', 'global'] as const,
  jobsByType: (type: string, state: string | null, edge: unknown, page: number, pageSize: number) =>
    ['jobsByType', type, state, edge, page, pageSize] as const,
  job: (id: string) => ['job', id] as const,
  jobLogs: (id: string) => ['job', id, 'logs'] as const,
  messages: (state: string | undefined, page: number, pageSize: number) =>
    ['messages', state ?? 'all', page, pageSize] as const,
  messageJobs: (id: string, page: number, pageSize: number, state?: string) =>
    ['messages', id, 'jobs', state ?? 'all', page, pageSize] as const,
  messageJobCounts: (id: string) => ['messages', id, 'jobs', 'counts'] as const,
  batches: (state: string | undefined, page: number, pageSize: number) =>
    ['batches', state ?? 'all', page, pageSize] as const,
  batchJobs: (id: string, page: number, pageSize: number, state?: string) =>
    ['batches', id, 'jobs', state ?? 'all', page, pageSize] as const,
  batchJobCounts: (id: string) => ['batches', id, 'jobs', 'counts'] as const,
  recurring: (page: number, pageSize: number) => ['recurring', page, pageSize] as const,
  recurringDetail: (name: string) => ['recurring', name] as const,
  recurringJobs: (name: string, page: number, pageSize: number) =>
    ['recurring', name, 'jobs', page, pageSize] as const,
  /** The SLO list (GET slo): one cache for the SLO page and the board's objective picker. */
  slos: ['slos'] as const,
  /** Under ['slos'], so whatever refreshes the list (acknowledge, edit) refreshes the detail too, and back. */
  slo: (id: number) => ['slos', id] as const,
  sloAnnotations: (id: number) => ['annotations', 'slo', id] as const,
  // range and custom are the metric page's window controls (metricModel's RangeId and CustomRange).
  instrumentAnnotations: (name: string | null, range: string, custom: unknown) => ['annotations', 'instrument', name, range, custom] as const,
  servers: ['servers'] as const,
  serverDetail: (id: string) => ['servers', id] as const,
  serverTasks: (id: string) => ['servers', id, 'tasks'] as const,
  serverLogs: (id: string, page: number, pageSize: number, taskName?: string) =>
    ['servers', id, 'logs', taskName ?? 'all', page, pageSize] as const,
  workerDetail: (id: string) => ['workers', id] as const,
  workerLogs: (id: string, page: number, pageSize: number) =>
    ['workers', id, 'logs', page, pageSize] as const,
  counters: ['counters'] as const,
  countersHistory: (hours: number) => ['counters', 'history', hours] as const,
  concurrencyLimits: ['concurrency-limits'] as const,
  rateLimits: ['rate-limits'] as const,
  trace: (id: string) => ['trace', id] as const,
  detail: (id: string) => ['detail', id] as const,
  /** The metric instrument registry: one cache entry for the Metrics list, a metric's detail page and the SLO editor. */
  metrics: ['metrics', 'list'] as const,
  /** The application list (GET /applications), shared by every page that reads it. */
  applications: ['applications', 'list'] as const,
  /**
   * The newest open issues plus their total: one cache entry behind the nav's Issues badge and the
   * dashboard's Open issues card. Under the ['issues'] prefix on purpose, so resolving or ignoring an
   * issue (which invalidates that prefix) moves the badge at once. No realtime scope covers it.
   */
  openIssues: ['issues', 'open'] as const,
  /** The flat server list the Applications page falls back to when no application is named. */
  serverList: ['servers', 'list'] as const,
  issueList: (source: unknown, status: unknown, application: unknown, kind: unknown) =>
    ['issues', 'list', source, status, application, kind ?? null] as const,
  issueDetail: (fingerprint: string | undefined) => ['issues', 'detail', fingerprint] as const,
  sagaList: (type: string | undefined, correlationKey: string | undefined, page: number, pageSize: number) =>
    ['sagas', 'list', type ?? '', correlationKey ?? '', page, pageSize] as const,
  sagaTypes: ['sagas', 'types'] as const,
  sagaStats: ['sagas', 'stats'] as const,
  sagaDetail: (id: string | undefined) => ['sagas', 'detail', id ?? ''] as const,
  sagaActivity: (id: string | undefined) => ['sagas', 'activity', id ?? ''] as const,
  backgroundServices: ['background-services'] as const,
  backgroundService: (name: string | undefined) => ['background-services', name ?? ''] as const,
  metricBoards: ['metrics', 'boards'] as const,
  /** Prefix of every board read (the board, its deploys and the tile list). */
  metricBoardScope: ['metrics', 'board'] as const,
  metricBoard: (id: unknown, range: unknown, custom: unknown) => ['metrics', 'board', id ?? null, range, custom] as const,
  metricBoardDeploys: (from: unknown, to: unknown) => ['metrics', 'board', 'deploys', from, to] as const,
  metricBoardTiles: ['metrics', 'board', 'tiles'] as const,
  latestDeploy: (application: string | null) => ['metrics', 'latest-deploy', application] as const,
  topology: (range: unknown, application: unknown, compare: unknown) => ['topology', range, application, compare] as const,
  traceOverview: (traceId: string | undefined) => ['trace', 'overview', traceId] as const,
  endpoints: ['endpoints', 'list'] as const,
  endpointsHistory: ['endpoints', 'history', 'global'] as const,
  endpointDetail: (id: unknown) => ['endpoints', 'detail', id] as const,
  endpointCall: (id: unknown, callId: unknown) => ['endpoints', 'call', id, callId] as const,
  adapters: ['adapters', 'list'] as const,
  adaptersHistory: ['adapters', 'history', 'global'] as const,
  adapterDetail: (name: unknown) => ['adapters', 'detail', name] as const,
  adapterCall: (name: unknown, callId: unknown) => ['adapters', 'call', name, callId] as const,
  bridgeQueues: (hours: number) => ['bridges', 'queues', hours] as const,
  bridgeQueue: (id: unknown, hours: number) => ['bridges', 'queue', id, hours] as const,
  bridgeReceived: (queueId: unknown) => ['bridges', 'queue', queueId, 'received'] as const,
  bridgeSent: (queueId: unknown) => ['bridges', 'queue', queueId, 'sent'] as const,
  applicationDetail: (name: string) => ['applications', 'detail', name] as const,
  applicationById: (id: unknown) => ['applications', 'detail', 'byId', id] as const,
  applicationJobStats: (id: unknown) => ['applications', 'jobstats', id] as const,
  applicationDeploys: (id: unknown) => ['applications', 'deploys', id] as const,
  applicationVerdict: (name: unknown) => ['applications', 'verdict', name] as const,
  applicationInstance: (id: unknown, instanceId: unknown) => ['applications', 'instance', id, instanceId] as const,
  clientSummary: (application: unknown) => ['client', 'summary', application] as const,
  clientEvents: (type: unknown, application: unknown) => ['client', 'events', type, application] as const,
  clientEvent: (id: unknown) => ['client', 'event', id] as const,
  clientSession: (sessionId: unknown) => ['client', 'session', sessionId] as const,
  clientOverview: (application: unknown) => ['client', 'overview', application] as const,
  clientIssueEvents: (application: unknown, fingerprint: unknown) => ['client', 'issue-events', application, fingerprint] as const,
  webhookList: (filter: unknown) => ['webhooks', 'list', filter] as const,
  webhookGroupList: (filter: unknown) => ['webhooks', 'group-list', filter] as const,
  webhookDetail: (id: unknown) => ['webhooks', 'detail', id] as const,
  /**
   * The webhook aggregates (summary, delivery history, groups) are whole-table GROUP BYs, so they sit outside
   * ['webhooks']: the countdown signal invalidates that scope whenever a retry falls due, up to once a second.
   * They refresh every WEBHOOK_STATS_POLL_MS while shown and after the page's own actions.
   */
  webhookSummary: ['webhook-stats', 'summary'] as const,
  webhookHistory: (scope: unknown) => ['webhook-stats', 'history', scope] as const,
  webhookGroups: (kind: 'type' | 'endpoint') => ['webhook-stats', 'groups', kind] as const,
};

/**
 * Top-level "scope" keys used by realtime invalidation. Invalidating by prefix
 * here matches every paginated/filtered variant (e.g. `['jobs', 'failed', 0, 20]`).
 */
// Liveness no longer needs this — the server sends its threshold and every dot re-derives the answer
// on the clock (lib/liveness). What still does is everything else on the row: CPU, memory, and an
// instance that started after the page was opened. Slower than the servers list's 10s because a page
// renders one detail read per application.
export const INSTANCE_ROSTER_POLL_MS = 15_000;

// A page rendering a countdown needs a live data source, not just a live label. The cross-zero
// signal (lib/dueSignal) fires once, ~1s after the instant — before ScheduledActivationInterval
// (10s) or the recurring scheduler has moved anything — and the recurring and webhook surfaces have
// no other refresh at all: no hub event touches their scopes and neither uses useRealtimeRefetch's
// safety net. Without this poll a healthy hourly cron reads "overdue by 20 minutes" and keeps
// counting, which is precisely the stopped-scheduler accusation the label is meant to reserve for a
// real fault. Only the surfaces that carry a countdown pay for it.
export const COUNTDOWN_POLL_MS = 15_000;

export const FAILED_TYPES_POLL_MS = 30_000;

export const WEBHOOK_STATS_POLL_MS = 30_000;

export const queryScopes = {
  // Every annotation list: an SLO's and each instrument's (a note on a metric can cover an SLO's window).
  annotations: ['annotations'] as const,
  jobs: ['jobs'] as const,
  jobQueueCounts: ['jobs-queue-counts'] as const,
  messages: ['messages'] as const,
  batches: ['batches'] as const,
  recurring: ['recurring'] as const,
  webhooks: ['webhooks'] as const,
  webhookStats: ['webhook-stats'] as const,
  issues: ['issues'] as const,
  servers: ['servers'] as const,
  workers: ['workers'] as const,
  counters: ['counters'] as const,
  detail: ['detail'] as const,
  dashboard: ['dashboard'] as const,
  stats: ['stats'] as const,
};
