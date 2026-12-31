import type { JobEdgeFilter, TopologyGraph, TopologyQuery } from '@/types/topology';
import axios from 'axios';
import api from './client';
import { encodeUrlSafeId } from '@/lib/urlSafeId';
import type { DashboardStatistics, JobModel, JobGroupModel, JobGroupDetailModel, RecurringJobModel, RecurringJobDetailModel, RecurringJobHistoryModel, ServerModel, ServerTaskSummary, ServerLogModel, PagedList, BulkResult, StatsHistoryPoint, CounterModel, CounterHistoryPoint, ConcurrencyLimitInfo, RateLimitInfo, TypeCountModel, QueueCountModel, WorkerDetailModel, WorkerJobLogModel, JobLogModel, PagedSlice, JobProgressModel, TraceGraph, UnifiedJobDetailModel, SagaListItem, SagaDetail, SagaActivityResponse, SagaStats, AuthStatus, WarpAddonsInfo } from '@/types';
import type { AdapterListItem, AdapterDetail, AdapterCallDetail, AdapterHistoryPoint } from '@/types/adapters';
import type { BridgeQueue, BridgeQueueDetail, BridgeReceivedPage, BridgeSentPage } from '@/types/bridges';
import type {
  ApplicationSummaryModel,
  ApplicationDetailModel,
  ApplicationInstanceDetailModel,
  ApplicationDeployModel,
  DeployVerdictModel,
  JobExecutionMetricsModel,
} from '@/types/applications';
import type { EndpointListItem, EndpointDetail, EndpointCallDetail, EndpointHistoryPoint } from '@/types/endpoints';
import type { ClientApplicationOverview, ClientIssueEvent, ClientObservabilitySummary, ClientEventPage, ClientEventDetail, ClientSession } from '@/types/client';
import type { TraceOverview } from '@/types/trace';
import type { ErrorGroupList, ErrorGroupDetail } from '@/types/issues';
import type {
  WebhookDeliveryListItem,
  WebhookDeliveryDetail,
  WebhookDeliverySummary,
  WebhookDeliveryFilter,
  WebhookGroupModel,
  WebhookGroupBy,
  WebhookDeliveryHistoryPoint,
} from '@/types/webhooks';
import type { ExtensionManifest } from '@/extensions/types';

// Dashboard
export const getStatus = () => api.get<DashboardStatistics>('/status').then(r => r.data);

// Addon discovery — one call replaces three speculative hide-on-404 probes from MainLayout.
// Always 200; per-addon booleans reflect server-side DI registration.
export const getAddons = () => api.get<WarpAddonsInfo>('/addons').then(r => r.data);

// Jobs by state
export const getEnqueuedJobs = (page = 0, pageSize = 20, signal?: AbortSignal, queues: readonly string[] = []) =>
  api.get<PagedList<JobModel>>('/jobs/enqueued', { params: { page, pageSize, queue: queues }, paramsSerializer: REPEAT_KEYS, signal }).then(r => r.data);

export const getCompletedJobs = (page = 0, pageSize = 20, signal?: AbortSignal) =>
  api.get<PagedList<JobModel>>('/jobs/completed', { params: { page, pageSize }, signal }).then(r => r.data);

export const getFailedJobs = (page = 0, pageSize = 20, signal?: AbortSignal, queues: readonly string[] = []) =>
  api.get<PagedList<JobModel>>('/jobs/failed', { params: { page, pageSize, queue: queues }, paramsSerializer: REPEAT_KEYS, signal }).then(r => r.data);

export const getFailedJobTypes = () =>
  api.get<TypeCountModel[]>('/jobs/failed/types').then(r => r.data);

// `queue=a&queue=b`, as the endpoints bind a repeated key (axios writes `queue[]=a` by default).
const REPEAT_KEYS = { indexes: null };

export const getFailedJobsByType = (type: string, page = 0, pageSize = 20, signal?: AbortSignal, queues: readonly string[] = []) =>
  api.get<PagedList<JobModel>>('/jobs/failed/by-type', { params: { type, page, pageSize, queue: queues }, paramsSerializer: REPEAT_KEYS, signal }).then(r => r.data);

/** How many jobs each queue holds in a state, for the queue filter. */
export const getJobQueueCounts = (state: string, signal?: AbortSignal) =>
  api.get<QueueCountModel[]>('/jobs/queues', { params: { state }, signal }).then(r => r.data);

export const getJobsByType = (type: string, page = 0, pageSize = 20, state?: string, edge?: JobEdgeFilter, signal?: AbortSignal) =>
  api.get<PagedList<JobModel>>('/jobs/by-type', { params: { type, page, pageSize, state, ...edge }, signal }).then(r => r.data);

// System topology (§8.35): the graph over a window, aggregated from existing rows.
export const getTopology = (query: TopologyQuery) =>
  api.get<TopologyGraph>('/topology', {
    params: {
      range: query.range,
      application: query.application || undefined,
      compare: query.compare ? 'previous' : undefined,
    },
  }).then(r => r.data);

// Durable per-type / per-handler execution metrics (folded Statistic aggregates; survive Job-row cleanup).
// Optional application filter narrows to a single executor application (percentiles are 0 for that slice).
export const getJobMetrics = (application?: string) =>
  api.get<JobExecutionMetricsModel>('/jobs/metrics', { params: application ? { application } : undefined }).then(r => r.data);


export const getClientSummary = (application?: string) =>
  api.get<ClientObservabilitySummary>('/client/summary', { params: application ? { application } : undefined }).then(r => r.data);

export const getClientApplications = () =>
  api.get<string[]>('/client/applications').then(r => r.data);

/** One frontend's health and problems. 404 when no client event of it is stored. */
export const getClientOverview = (application: string) =>
  api.get<ClientApplicationOverview>('/client/overview', { params: { application } }).then(r => r.data);

export const getClientIssueEvents = (application: string, fingerprint: string) =>
  api.get<ClientIssueEvent[]>(`/client/issues/${encodeURIComponent(fingerprint)}/events`, { params: { application } }).then(r => r.data);

export const getClientEvents = (params: { application?: string; type?: number; session?: string; page?: number; pageSize?: number }) =>
  api.get<ClientEventPage>('/client/events', { params }).then(r => r.data);

export const getClientEvent = (id: string) =>
  api.get<ClientEventDetail>(`/client/events/${encodeURIComponent(id)}`).then(r => r.data);

export const getClientSession = (sessionId: string) =>
  api.get<ClientSession>(`/client/sessions/${encodeURIComponent(sessionId)}`).then(r => r.data);

export const deleteFailedJobsByType = (type: string) =>
  api.post<BulkResult>('/jobs/failed/delete-by-type', null, { params: { type } }).then(r => r.data);

export const requeueFailedJobsByType = (type: string) =>
  api.post<BulkResult>('/jobs/failed/requeue-by-type', null, { params: { type } }).then(r => r.data);

export const getProcessingJobs = (page = 0, pageSize = 20, signal?: AbortSignal, queues: readonly string[] = []) =>
  api.get<PagedList<JobModel>>('/jobs/processing', { params: { page, pageSize, queue: queues }, paramsSerializer: REPEAT_KEYS, signal }).then(r => r.data);

export const getScheduledJobs = (page = 0, pageSize = 20, signal?: AbortSignal, queues: readonly string[] = []) =>
  api.get<PagedList<JobModel>>('/jobs/scheduled', { params: { page, pageSize, queue: queues }, paramsSerializer: REPEAT_KEYS, signal }).then(r => r.data);

export const getRetryingJobs = (page = 0, pageSize = 20, signal?: AbortSignal) =>
  api.get<PagedList<JobModel>>('/jobs/retrying', { params: { page, pageSize }, signal }).then(r => r.data);

export const getRetryingJobsCount = () =>
  api.get<number>('/jobs/retrying/count').then(r => r.data);

export const getAwaitingJobs = (page = 0, pageSize = 20, signal?: AbortSignal, queues: readonly string[] = []) =>
  api.get<PagedList<JobModel>>('/jobs/awaiting', { params: { page, pageSize, queue: queues }, paramsSerializer: REPEAT_KEYS, signal }).then(r => r.data);

export const getDeletedJobs = (page = 0, pageSize = 20, signal?: AbortSignal) =>
  api.get<PagedList<JobModel>>('/jobs/deleted', { params: { page, pageSize }, signal }).then(r => r.data);

// Job details & actions
export const getSiblingJobs = (jobId: string, page = 0, pageSize = 20) =>
  api.get<PagedList<JobModel>>(`/jobs/${encodeURIComponent(jobId)}/siblings`, { params: { page, pageSize } }).then(r => r.data);

export const getChildJobs = (jobId: string, page = 0, pageSize = 20) =>
  api.get<PagedList<JobModel>>(`/jobs/${encodeURIComponent(jobId)}/children`, { params: { page, pageSize } }).then(r => r.data);

export const getTraceJobs = (jobId: string, page = 0, pageSize = 20) =>
  api.get<PagedList<JobModel>>(`/jobs/${encodeURIComponent(jobId)}/trace`, { params: { page, pageSize } }).then(r => r.data);

export const getTraceTree = (traceId: string) =>
  api.get<TraceGraph>(`/trace/${encodeURIComponent(traceId)}`).then(r => r.data);

export const getTrace = (traceId: string) =>
  api.get<TraceOverview>(`/traces/${encodeURIComponent(traceId)}`).then(r => r.data);

export const getDetail = (id: string) =>
  api.get<UnifiedJobDetailModel>(`/detail/${encodeURIComponent(id)}`).then(r => r.data);

// Handler output, newest first. Kept off /detail/{id} because a chatty job writes tens of thousands of rows.
export const getJobLogs = (jobId: string, page = 0, pageSize = 100) =>
  api.get<PagedSlice<JobLogModel>>(`/jobs/${encodeURIComponent(jobId)}/logs`, { params: { page, pageSize } }).then(r => r.data);

// Current value per progress bar. Small and cheap, so the detail page polls it while the job runs.
export const getJobProgress = (jobId: string) =>
  api.get<JobProgressModel[]>(`/jobs/${encodeURIComponent(jobId)}/progress`).then(r => r.data);

export const requeueJob = (jobId: string) => api.post(`/jobs/${encodeURIComponent(jobId)}/requeue`);
export const deleteJob = (jobId: string) => api.post(`/jobs/${encodeURIComponent(jobId)}/delete`);
// Stops a running job and leaves it Failed (not retried). Deleting a running job stops it and leaves it Deleted.
export const cancelJob = (jobId: string) => api.post(`/jobs/${encodeURIComponent(jobId)}/cancel`);

// Messages
export const getMessages = (page = 0, pageSize = 20, state?: string) =>
  api.get<PagedList<JobGroupModel>>('/messages', { params: { page, pageSize, state } }).then(r => r.data);

export const getMessageById = (messageId: string) =>
  api.get<JobGroupDetailModel>(`/messages/${encodeURIComponent(messageId)}`).then(r => r.data);

export const getMessageJobCounts = (messageId: string) =>
  api.get<Record<string, number>>(`/messages/${encodeURIComponent(messageId)}/jobs/counts`).then(r => r.data);

export const getMessageJobs = (messageId: string, page = 0, pageSize = 20, state?: string) =>
  api.get<PagedList<JobModel>>(`/messages/${encodeURIComponent(messageId)}/jobs`, { params: { page, pageSize, state } }).then(r => r.data);

// Recurring jobs — addressed by the NAME the definition was registered under (the identity
// IRecurringJobService keys on; the surrogate id is not stable across a delete-and-re-register).
// A name may hold '/' and spaces, so it travels as its URL-safe base64 (mirrors UrlSafeId).
export const getRecurringJobs = (page = 0, pageSize = 20) =>
  api.get<PagedList<RecurringJobModel>>('/recurring', { params: { page, pageSize } }).then(r => r.data);

export const getRecurringJob = (name: string) =>
  api.get<RecurringJobDetailModel>(`/recurring/${encodeUrlSafeId(name)}`).then(r => r.data);

export const getRecurringJobJobs = (name: string, page = 0, pageSize = 20) =>
  api.get<PagedList<RecurringJobHistoryModel>>(`/recurring/${encodeUrlSafeId(name)}/jobs`, { params: { page, pageSize } }).then(r => r.data);

export const triggerRecurringJob = (name: string) => api.post(`/recurring/${encodeUrlSafeId(name)}/trigger`);
export const enableRecurringJob = (name: string) => api.post(`/recurring/${encodeUrlSafeId(name)}/enable`);
export const disableRecurringJob = (name: string) => api.post(`/recurring/${encodeUrlSafeId(name)}/disable`);
export const deleteRecurringJob = (name: string) => api.delete(`/recurring/${encodeUrlSafeId(name)}`);

// Bulk actions
export const bulkDeleteJobs = (jobIds: string[]) =>
  api.post<BulkResult>('/jobs/bulk/delete', { jobIds }).then(r => r.data);

export const bulkRequeueJobs = (jobIds: string[]) =>
  api.post<BulkResult>('/jobs/bulk/requeue', { jobIds }).then(r => r.data);

// Batches
export const getBatches = (page = 0, pageSize = 20, state?: string) =>
  api.get<PagedList<JobGroupModel>>('/batches', { params: { page, pageSize, state } }).then(r => r.data);

export const getBatchById = (batchId: string) =>
  api.get<JobGroupDetailModel>(`/batches/${encodeURIComponent(batchId)}`).then(r => r.data);

export const getBatchJobCounts = (batchId: string) =>
  api.get<Record<string, number>>(`/batches/${encodeURIComponent(batchId)}/jobs/counts`).then(r => r.data);

export const getBatchJobs = (batchId: string, page = 0, pageSize = 20, state?: string) =>
  api.get<PagedList<JobModel>>(`/batches/${encodeURIComponent(batchId)}/jobs`, { params: { page, pageSize, state } }).then(r => r.data);

export const cancelBatch = (batchId: string) =>
  api.post<BulkResult>(`/batches/${encodeURIComponent(batchId)}/cancel`).then(r => r.data);

// Servers
export const getServers = () => api.get<ServerModel[]>('/servers').then(r => r.data);

export const getServerById = (serverId: string) =>
  api.get<ServerModel>(`/servers/${encodeURIComponent(serverId)}`).then(r => r.data);

export const getServerTaskSummaries = (serverId: string) =>
  api.get<ServerTaskSummary[]>(`/servers/${encodeURIComponent(serverId)}/tasks`).then(r => r.data);

export const getServerLogs = (serverId: string, page = 0, pageSize = 20, taskName?: string) =>
  api.get<PagedList<ServerLogModel>>(`/servers/${encodeURIComponent(serverId)}/logs`, { params: { page, pageSize, taskName } }).then(r => r.data);

export const getWorkerById = (workerId: string) =>
  api.get<WorkerDetailModel>(`/workers/${encodeURIComponent(workerId)}`).then(r => r.data);

export const getWorkerJobLogs = (workerId: string, page = 0, pageSize = 20) =>
  api.get<PagedSlice<WorkerJobLogModel>>(`/workers/${encodeURIComponent(workerId)}/logs`, { params: { page, pageSize } }).then(r => r.data);

export const pauseServer = (serverId: string) => api.post(`/servers/${encodeURIComponent(serverId)}/pause`);
export const resumeServer = (serverId: string) => api.post(`/servers/${encodeURIComponent(serverId)}/resume`);
export const pauseWorkerGroup = (groupId: string) => api.post(`/groups/${encodeURIComponent(groupId)}/pause`);
export const resumeWorkerGroup = (groupId: string) => api.post(`/groups/${encodeURIComponent(groupId)}/resume`);

// Applications — multi-app observability roster (§8.19). The renamed Servers surface: IApplicationQueryService
// is always registered by AddWarp, so these resolve in dashboard-only processes. The {id} path segment is the
// URL-safe base64 of the application name (encodeAppId, mirrors the backend UrlSafeId.Encode).
export const getApplications = () =>
  api.get<ApplicationSummaryModel[]>('/applications').then(r => r.data);

export const getApplicationDetail = (id: string) =>
  api.get<ApplicationDetailModel>(`/applications/${encodeURIComponent(id)}`).then(r => r.data);

export const getInstanceDetail = (id: string, instanceId: string) =>
  api.get<ApplicationInstanceDetailModel>(`/applications/${encodeURIComponent(id)}/instances/${encodeURIComponent(instanceId)}`).then(r => r.data);

export const getApplicationJobStats = (id: string) =>
  api.get<JobExecutionMetricsModel>(`/applications/${encodeURIComponent(id)}/jobstats`).then(r => r.data);

// Detected deploys (#325), newest first. The per-application route takes the URL-safe id; the cross-application
// route takes the application NAME (the Metrics page's application filter is a name). from/to are ISO instants,
// either side optional.
export const getApplicationDeploys = (id: string) =>
  api.get<ApplicationDeployModel[]>(`/applications/${encodeURIComponent(id)}/deploys`).then(r => r.data);

export const getDeploys = (params: { application?: string; from?: string; to?: string } = {}) =>
  api.get<ApplicationDeployModel[]>('/applications/deploys', { params }).then(r => r.data);

// Post-deploy verdict: pass / warn / fail / pending / noData for one deploy of an application (by NAME). No version =
// the latest deploy; no environment = the newest match in any environment.
export const getDeployVerdict = (params: { application: string; version?: string; environment?: string; minWindowMinutes?: number; minCoverage?: number }) =>
  api.get<DeployVerdictModel>('/applications/verdict', { params }).then(r => r.data);

export const getStatsHistory = (hours = 24) =>
  api.get<StatsHistoryPoint[]>('/stats/history', { params: { hours } }).then(r => r.data);

export const getCounters = () =>
  api.get<CounterModel[]>('/stats/counters').then(r => r.data);

export const getCountersHistory = (hours = 24) =>
  api.get<CounterHistoryPoint[]>('/stats/counters/history', { params: { hours } }).then(r => r.data);

// Concurrency limits
export const listConcurrencyLimits = () =>
  api.get<ConcurrencyLimitInfo[]>('/concurrency').then(r => r.data);

export const getConcurrencyLimit = (name: string) =>
  api.get<ConcurrencyLimitInfo | null>(`/concurrency/${encodeURIComponent(name)}`).then(r => r.data);

export const upsertConcurrencyLimit = (name: string, limit: number) =>
  api.put<ConcurrencyLimitInfo>(`/concurrency/${encodeURIComponent(name)}`, { limit }).then(r => r.data);

export const deleteConcurrencyLimit = (name: string) =>
  api.delete(`/concurrency/${encodeURIComponent(name)}`).then(() => undefined);

// Rate limits
export const listRateLimits = () =>
  api.get<RateLimitInfo[]>('/ratelimits').then(r => r.data);

export const getRateLimit = (name: string) =>
  api.get<RateLimitInfo | null>(`/ratelimits/${encodeURIComponent(name)}`).then(r => r.data);

export const upsertRateLimit = (name: string, count: number, windowSeconds: number) =>
  api.put<RateLimitInfo>(`/ratelimits/${encodeURIComponent(name)}`, { count, windowSeconds }).then(r => r.data);

export const deleteRateLimit = (name: string) =>
  api.delete(`/ratelimits/${encodeURIComponent(name)}`).then(() => undefined);

// Bridge queues (#441): 404 where no bridge is known (the nav hides the page there).
export const listBridgeQueues = (hours: number) =>
  api.get<BridgeQueue[]>('/bridges/queues', { params: { hours } }).then(r => r.data);

export const getBridgeQueue = (id: string, hours: number) =>
  api.get<BridgeQueueDetail>(`/bridges/queues/${encodeURIComponent(id)}`, { params: { hours } }).then(r => r.data);

export const getBridgeReceivedMessages = (id: string, before?: string | null, limit = 25) =>
  api.get<BridgeReceivedPage>(`/bridges/queues/${encodeURIComponent(id)}/messages`, { params: { before: before ?? undefined, limit } }).then(r => r.data);

export const getBridgeSentMessages = (id: string, before?: string | null, limit = 25) =>
  api.get<BridgeSentPage>(`/bridges/queues/${encodeURIComponent(id)}/sent`, { params: { before: before ?? undefined, limit } }).then(r => r.data);

// Sagas
export const listSagas = (page = 0, pageSize = 20, type?: string, key?: string) => {
  const params: Record<string, string | number> = { page, pageSize };
  if (type) params.type = type;
  if (key) params.key = key;
  return api.get<PagedList<SagaListItem>>('/sagas', { params }).then(r => r.data);
};

export const getSagaTypes = () =>
  api.get<string[]>('/sagas/types').then(r => r.data);

export const getSagaStats = () =>
  api.get<SagaStats>('/sagas/stats').then(r => r.data);

export const getSagaById = (id: string) =>
  api.get<SagaDetail>(`/sagas/${encodeURIComponent(id)}`).then(r => r.data);

export const getSagaActivity = (id: string) =>
  api.get<SagaActivityResponse>(`/sagas/${encodeURIComponent(id)}/activity`).then(r => r.data);

export const forceCompleteSaga = (id: string) =>
  api.delete(`/sagas/${encodeURIComponent(id)}`).then(() => undefined);

// Adapters — outbound service-call observability. Nav gated on addons.adapters; the
// endpoints themselves are always registered (dashboard-only processes resolve them).
export const getAdapters = () =>
  api.get<AdapterListItem[]>('/adapters').then(r => r.data);

export const getAdapterDetail = (name: string) =>
  api.get<AdapterDetail>(`/adapters/${encodeURIComponent(name)}`).then(r => r.data);

export const getAdapterCall = (name: string, id: string) =>
  api.get<AdapterCallDetail>(`/adapters/${encodeURIComponent(name)}/calls/${encodeURIComponent(id)}`).then(r => r.data);

export const getAdapterGlobalHistory = () =>
  api.get<AdapterHistoryPoint[]>('/adapters/history').then(r => r.data);

// Endpoints — inbound HTTP request observability, the mirror of adapters. Nav gated on
// addons.endpoints; the query endpoints themselves are always registered (dashboard-only
// processes resolve them).
export const getEndpoints = () =>
  api.get<EndpointListItem[]>('/endpoints').then(r => r.data);

export const getEndpointDetail = (id: string) =>
  api.get<EndpointDetail>(`/endpoints/${encodeURIComponent(id)}`).then(r => r.data);

export const getEndpointGlobalHistory = () =>
  api.get<EndpointHistoryPoint[]>('/endpoints/history').then(r => r.data);

export const getEndpointCall = (id: string, callId: string) =>
  api.get<EndpointCallDetail>(`/endpoints/${encodeURIComponent(id)}/calls/${encodeURIComponent(callId)}`).then(r => r.data);

// Webhooks — durable outbound delivery. Nav gated on addons.webhooks (IWebhookRedeliveryEnqueuer
// presence); the query endpoints themselves are always registered (dashboard-only processes resolve
// them). The list returns a paged envelope (PagedList) — page/pageSize params, items/pageCount/totalCount.
export const getWebhooks = (filter: WebhookDeliveryFilter = {}) => {
  const params: Record<string, string | number> = {};
  if (filter.status !== undefined) params.status = filter.status;
  if (filter.eventType) params.eventType = filter.eventType;
  if (filter.reference) params.reference = filter.reference;
  if (filter.group) params.group = filter.group;
  if (filter.since) params.since = filter.since;
  if (filter.until) params.until = filter.until;
  if (filter.page !== undefined) params.page = filter.page;
  if (filter.pageSize !== undefined) params.pageSize = filter.pageSize;

  return api.get<PagedList<WebhookDeliveryListItem>>('/webhooks', { params }).then(r => r.data);
};

export const getWebhookGroups = (by: WebhookGroupBy) =>
  api.get<WebhookGroupModel[]>('/webhooks/groups', { params: { by } }).then(r => r.data);

export const getWebhookDeliveryHistory = (scope: { eventType?: string; group?: string } = {}) => {
  const params: Record<string, string> = {};
  if (scope.eventType) params.eventType = scope.eventType;
  if (scope.group) params.group = scope.group;

  return api.get<WebhookDeliveryHistoryPoint[]>('/webhooks/history', { params }).then(r => r.data);
};

export const getWebhookSummary = () =>
  api.get<WebhookDeliverySummary>('/webhooks/summary').then(r => r.data);

export const getWebhookDetail = (id: string) =>
  api.get<WebhookDeliveryDetail>(`/webhooks/${encodeURIComponent(id)}`).then(r => r.data);

// Redeliver outcome, mapped from the endpoint's distinct HTTP statuses (WebhookRedeliveryResult):
// 200 Enqueued, 404 NotFound, 409 Rejected (already in flight) / Unavailable (no worker in this
// process). The two 409s share a status code and are told apart by the response message body, so the
// caller can surface a distinct, accurate toast for each.
export type RedeliverOutcome = 'enqueued' | 'not-found' | 'in-flight' | 'unavailable' | 'error';

export const redeliverWebhook = async (id: string): Promise<RedeliverOutcome> => {
  try {
    await api.post(`/webhooks/${encodeURIComponent(id)}/redeliver`);

    return 'enqueued';
  } catch (error) {
    if (!axios.isAxiosError(error) || !error.response) {
      return 'error';
    }
    if (error.response.status === 404) {
      return 'not-found';
    }
    if (error.response.status === 409) {
      const message = String((error.response.data as { message?: string } | undefined)?.message ?? '');

      // Only the Unavailable body mentions the process/worker; everything else at 409 is Rejected.
      return message.toLowerCase().includes('unavailable') ? 'unavailable' : 'in-flight';
    }

    return 'error';
  }
};

// Cancel (8.1): 200 cancelled, 409 already settled, 404 unknown.
export type CancelOutcome = 'cancelled' | 'settled' | 'not-found' | 'error';

export const cancelWebhook = async (id: string): Promise<CancelOutcome> => {
  try {
    await api.post(`/webhooks/${encodeURIComponent(id)}/cancel`);

    return 'cancelled';
  } catch (error) {
    if (!axios.isAxiosError(error) || !error.response) {
      return 'error';
    }
    if (error.response.status === 404) {
      return 'not-found';
    }

    return error.response.status === 409 ? 'settled' : 'error';
  }
};

/** Cancels every pending and parked delivery of an endpoint group; resolves to how many were cancelled. */
export const cancelWebhookGroup = (group: string) =>
  api.post<{ cancelled: number }>('/webhooks/groups/cancel', null, { params: { group } }).then(r => r.data.cancelled);

// "Retry now" for a failing endpoint (8.1): 200 probing, 404 no health record, 409 told apart by its `reason` code
// (healthy / nothing-parked / unavailable in this process).
export type RetryEndpointOutcome = 'probing' | 'not-found' | 'healthy' | 'nothing-parked' | 'unavailable' | 'error';

export const retryWebhookEndpoint = async (group: string): Promise<RetryEndpointOutcome> => {
  try {
    await api.post('/webhooks/groups/retry', null, { params: { group } });

    return 'probing';
  } catch (error) {
    if (!axios.isAxiosError(error) || !error.response) {
      return 'error';
    }
    if (error.response.status === 404) {
      return 'not-found';
    }
    if (error.response.status === 409) {
      const reason = (error.response.data as { reason?: string } | undefined)?.reason;
      if (reason === 'healthy' || reason === 'nothing-parked' || reason === 'unavailable') {
        return reason;
      }

      return 'error';
    }

    return 'error';
  }
};

// Issues — error grouping (§8.29). Fingerprints group errors across all four sources (jobs,
// endpoints, adapters, client). Registered by AddWarp itself (like IAdapterQueryService), so
// these resolve in dashboard-only processes; the Issues nav is always shown (Core feature).
export const getIssues = (params: { source?: number; status?: number; application?: string; kind?: number; page?: number; pageSize?: number } = {}) =>
  api.get<ErrorGroupList>('/issues', { params }).then(r => r.data);

export const getIssue = (fingerprint: string) =>
  api.get<ErrorGroupDetail>(`/issues/${encodeURIComponent(fingerprint)}`).then(r => r.data);

export const setIssueStatus = (fingerprint: string, status: number) =>
  api.post(`/issues/${encodeURIComponent(fingerprint)}/status`, { status });

// SLO / error-budget (§8.31). ISloQueryService / ISloCommandService are registered by AddWarp, so these
// resolve in dashboard-only processes; the SLO nav is gated on addons.slo.
export const getSlos = () => api.get<import('@/types/slo').SloList>('/slo').then(r => r.data);

export const getSlo = (id: number) => api.get<import('@/types/slo').SloObjective>(`/slo/${encodeURIComponent(id)}`).then(r => r.data);

export const upsertSlo = (body: import('@/types/slo').SloUpsertRequest) =>
  api.post<{ id: number }>('/slo', body).then(r => r.data);

export const deleteSlo = (id: number) => api.delete(`/slo/${encodeURIComponent(id)}`);

export const ackSlo = (id: number, minutes: number) => api.post(`/slo/${encodeURIComponent(id)}/ack`, { minutes });

// Custom application metrics. IMetricQueryService is registered by AddWarp, so these resolve in
// dashboard-only processes; the Metrics nav is gated on addons.metrics. The series id is the URL-safe
// base64 of the instrument name, and the query string is pre-built (see buildSeriesQuery) because `filter`
// repeats.
export const getMetrics = () =>
  api.get<import('@/types/metrics').MetricInstrument[]>('/metrics').then(r => r.data);

export const getMetricSeries = (instrument: string, query: string) =>
  api.get<import('@/types/metrics').MetricSeries>(`/metrics/${encodeUrlSafeId(instrument)}/series?${query}`).then(r => r.data);

// Metrics health board (#326): every tile evaluated over [from, to) in one batched read, and tile CRUD. Registered by
// AddWarp, so a dashboard-only host serves them; the upsert's 400 body is a plain message string.
// `board` is a board id; without it the server reads the Default board.
export const getMetricBoard = (from: string, to: string, board?: number) =>
  api.get<import('@/types/metricBoard').MetricBoard>('/metrics/board', { params: board === undefined ? { from, to } : { from, to, board } }).then(r => r.data);

// Named boards: the GET creates the Default board on first use; POST creates (id 0) or renames; DELETE removes the board
// and its tiles (the Default board answers 400). Errors are { error }.
export const getMetricBoards = () =>
  api.get<import('@/types/metricBoard').MetricBoardSummary[]>('/metrics/boards').then(r => r.data);

export const upsertMetricBoard = (body: import('@/types/metricBoard').MetricBoardUpsert) =>
  api.post<{ id: number }>('/metrics/boards', body).then(r => r.data);

export const deleteMetricBoard = (id: number) => api.delete(`/metrics/boards/${encodeURIComponent(id)}`);

export const getMetricBoardTiles = () =>
  api.get<import('@/types/metricBoard').MetricBoardTile[]>('/metrics/board/tiles').then(r => r.data);

export const upsertMetricBoardTile = (body: import('@/types/metricBoard').MetricBoardTile) =>
  api.post<{ id: number }>('/metrics/board/tiles', body).then(r => r.data);

export const deleteMetricBoardTile = (id: number) => api.delete(`/metrics/board/tiles/${encodeURIComponent(id)}`);

// Metric annotations (#333): known-issue notes on an instrument or an SLO objective. The read takes one target and an
// optional window (notes overlapping it, ongoing ones included); the upsert's 400 body is a plain message string, a 404
// means the note being edited was deleted meanwhile.
export const getAnnotations = (params: { instrument?: string; slo?: number; from?: string; to?: string }) =>
  api.get<import('@/types/annotations').MetricAnnotationList>('/annotations', { params }).then(r => r.data);

export const upsertAnnotation = (body: import('@/types/annotations').MetricAnnotationUpsert) =>
  api.post<{ id: number }>('/annotations', body).then(r => r.data);

export const deleteAnnotation = (id: number) => api.delete(`/annotations/${encodeURIComponent(id)}`);

// Setup of browser frontends (§8.27): refused requests, and the path for the script tag.
export const getClientSetup = () =>
  api.get<import('@/types/clientFrontends').ClientFrontendSetup>('/client/setup').then(r => r.data);

// Extensions
export const getExtensions = () =>
  api.get<ExtensionManifest[]>('/extensions').then(r => r.data);

// Auth — cookie-free probe so the SPA can render the login page without firing a 401 first.
export const getAuthStatus = () =>
  api.get<AuthStatus>('/auth/status').then(r => r.data);

// Background services
export {
  getBackgroundServices,
  getBackgroundService,
  getBackgroundServiceLease,
  getBackgroundServiceLogs,
} from './backgroundServices';
export type { GetBackgroundServiceLogsOptions } from './backgroundServices';
