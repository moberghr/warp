import type { JobEdgeFilter } from '@/types/topology';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import * as api from '@/api';
import { COUNTDOWN_POLL_MS, FAILED_TYPES_POLL_MS, queryKeys, queryScopes } from '@/lib/queryClient';
import { errorMessage } from '@/lib/apiError';
import { PAGED_LIST_GC_TIME, samePagedList } from '@/lib/pagedList';
import { nextCountVersion } from '@/lib/countVersion';
import { isLiveCountState, useJobCountsStore } from '@/stores/jobCounts';
import { QUEUE_FILTER_STATES } from '@/pages/jobs/jobsModel';
import type { BulkResult, JobModel, PagedList } from '@/types';

/** A job list page, with its request's version (lib/countVersion; the page compares it with the shared count's). */
export type JobListPage = PagedList<JobModel> & { version: number };

type StateFetcher = (page: number, pageSize: number, signal?: AbortSignal, queues?: readonly string[]) => Promise<PagedList<JobModel>>;

const stateEndpoints: Record<string, StateFetcher> = {
  enqueued: api.getEnqueuedJobs,
  processing: api.getProcessingJobs,
  scheduled: api.getScheduledJobs,
  retrying: api.getRetryingJobs,
  completed: api.getCompletedJobs,
  failed: api.getFailedJobs,
  awaiting: api.getAwaitingJobs,
  deleted: api.getDeletedJobs,
};

/**
 * One list of the Jobs pages: the jobs in a state, or (`type` given, failed only) the failed jobs of one type.
 *
 * A page or page-size change keeps the previous rows as placeholder data until the new page arrives, so the table
 * never empties while paging. A state or type switch does not: those rows belong to another list, and the table shows
 * skeleton rows instead. It is ONE query for both endpoints so that "previous" is always the list the table last
 * showed; with a query per endpoint, the unfiltered failed list would come back from a type filter showing whichever
 * page it held before the filter was chosen.
 *
 * A page the table leaves is not kept (`gcTime: 0`, PAGED_LIST_GC_TIME): coming back to it, or to this list from
 * another state, loads it like a page never visited, never showing what the cache held then as if it were current.
 * The query function passes its `signal` on, which is what lets React Query cancel the fetch of a page the table
 * left: a query still fetching is never collected.
 */
export function useJobList(state: string, type: string | null, page: number, pageSize: number, queues: readonly string[] = []) {
  const failedType = state === 'failed' ? type : null;
  const inQueues = QUEUE_FILTER_STATES.includes(state) ? queues : [];
  const queryKey = failedType !== null
    ? queryKeys.failedJobsByType(failedType, inQueues, page, pageSize)
    : inQueues.length > 0
      ? queryKeys.jobsInQueues(state, inQueues, page, pageSize)
      : queryKeys.jobs(state, page, pageSize);

  return useQuery({
    queryKey,
    queryFn: async ({ signal }): Promise<JobListPage> => {
      const version = nextCountVersion();
      if (failedType !== null) {
        // Filtered by type: its total is the type's, so it does not write the state's shared count.
        return { ...(await api.getFailedJobsByType(failedType, page, pageSize, signal, inQueues)), version };
      }

      const fetcher = stateEndpoints[state];
      if (!fetcher) {
        return { items: [], totalCount: 0, pageCount: 0, version };
      }

      const list = await fetcher(page, pageSize, signal, inQueues);
      // Filtered by queue: like the type filter, its total is not the state's, so it leaves the shared count alone.
      if (isLiveCountState(state) && inQueues.length === 0) {
        useJobCountsStore.getState().write(state, list.totalCount, version);
      }

      return { ...list, version };
    },
    enabled: state in stateEndpoints,
    // Scheduled and Retrying render a countdown; the other tabs ride JobFinalized, which only
    // arrives on a push-enabled deployment but also carries no instant those tabs are waiting for.
    refetchInterval: state === 'scheduled' || state === 'retrying' ? COUNTDOWN_POLL_MS : undefined,
    placeholderData: (previous, previousQuery) => (samePagedList(previousQuery?.queryKey, queryKey) ? previous : undefined),
    gcTime: PAGED_LIST_GC_TIME,
  });
}

/**
 * Count for the Retrying sidebar badge, taken from the list endpoint's totalCount rather than from
 * dashboard stats. Deliberate: the predicate is a metadata scan over the live backlog (~24ms warm,
 * see docs/perf-results.md), and DashboardStatistics is refetched on a timer for every open
 * dashboard. Here it rides the jobs section only — the sidebar renders under /jobs — with a long
 * staleTime so switching tabs inside the section doesn't refire the scan.
 */
export function useRetryingJobsCount(enabled: boolean) {
  return useQuery({
    // Deliberately OUTSIDE the ['jobs'] scope. useRealtimeInvalidation invalidates that whole prefix
    // on every JobFinalized event, and invalidateQueries refetches ACTIVE queries immediately,
    // ignoring staleTime — this query is active on every /jobs/* page, so a ['jobs', ...] key would
    // fire the backlog scan on every completion (~10/sec under push's 100ms coalesce window). That is
    // the same mistake as putting it on the dashboard poll, only worse.
    queryKey: queryKeys.retryingJobsCount,
    queryFn: async () => {
      const version = nextCountVersion();
      const count = await api.getRetryingJobsCount();
      useJobCountsStore.getState().write('retrying', count, version);

      return count;
    },
    staleTime: 30_000,
    enabled,
  });
}

export function useJobsByType(type: string, page: number, pageSize: number, state?: string, edge?: JobEdgeFilter) {
  // Page and page size last, like the other paged keys: what comes before them is the list (samePagedList).
  const queryKey = queryKeys.jobsByType(type, state ?? null, edge ?? null, page, pageSize);

  return useQuery({
    queryKey,
    queryFn: ({ signal }) => api.getJobsByType(type, page, pageSize, state, edge, signal),
    enabled: !!type,
    placeholderData: (previous, previousQuery) => (samePagedList(previousQuery?.queryKey, queryKey) ? previous : undefined),
    gcTime: PAGED_LIST_GC_TIME,
  });
}

/**
 * Per-queue job counts of a state, for the queue filter. A GROUP BY that, except on Enqueued, reads every job in the
 * state, so it is asked for only while `enabled` (the filter is open) and is not polled.
 */
export function useJobQueueCounts(state: string, enabled: boolean) {
  return useQuery({
    queryKey: queryKeys.jobQueueCounts(state),
    queryFn: ({ signal }) => api.getJobQueueCounts(state, signal),
    enabled: enabled && QUEUE_FILTER_STATES.includes(state),
  });
}

export function useFailedJobTypes(enabled: boolean) {
  return useQuery({
    queryKey: queryKeys.failedJobTypes,
    queryFn: () => api.getFailedJobTypes(),
    refetchInterval: FAILED_TYPES_POLL_MS,
    enabled,
  });
}

export function useJobDetail(id: string | undefined) {
  return useQuery({
    queryKey: queryKeys.detail(id ?? ''),
    queryFn: () => api.getDetail(id!),
    enabled: !!id,
  });
}

function invalidateJobs(qc: ReturnType<typeof useQueryClient>) {
  qc.invalidateQueries({ queryKey: queryScopes.jobs });
  qc.invalidateQueries({ queryKey: queryKeys.failedJobTypes });
  qc.invalidateQueries({ queryKey: queryScopes.jobQueueCounts });
  qc.invalidateQueries({ queryKey: queryScopes.detail });
  qc.invalidateQueries({ queryKey: queryScopes.dashboard });
}

// A bulk requeue skips what it leaves as it was (a recurring job's run while another run of it is alive, a job
// that changed meanwhile), so the toast gives both counts, as a warning when anything was skipped.
function announceRequeue(result: BulkResult) {
  if (result.skipped > 0) {
    toast.warning(`${result.succeeded} requeued, ${result.skipped} skipped`);

    return;
  }

  toast.success(`${result.succeeded} requeued`);
}

export function useRequeueJob() {
  const qc = useQueryClient();

  return useMutation({
    mutationFn: (id: string) => api.requeueJob(id),
    onSuccess: () => {
      invalidateJobs(qc);
      toast.success('Job requeued');
    },
    // A run of a recurring job is refused (409) while another run of it is alive; the server says why.
    onError: (err: Error) => toast.error(errorMessage(err, 'Could not requeue the job.')),
  });
}

export function useDeleteJob() {
  const qc = useQueryClient();

  return useMutation({
    mutationFn: (id: string) => api.deleteJob(id),
    onSuccess: () => {
      invalidateJobs(qc);
      toast.success('Job deleted');
    },
    onError: (err: Error) => toast.error(err.message),
  });
}

export function useBulkRequeueJobs() {
  const qc = useQueryClient();

  return useMutation({
    mutationFn: (ids: string[]) => api.bulkRequeueJobs(ids),
    onSuccess: (result) => {
      invalidateJobs(qc);
      announceRequeue(result);
    },
    onError: (err: Error) => toast.error(err.message),
  });
}

export function useBulkDeleteJobs() {
  const qc = useQueryClient();

  return useMutation({
    mutationFn: (ids: string[]) => api.bulkDeleteJobs(ids),
    onSuccess: () => {
      invalidateJobs(qc);
      toast.success('Jobs deleted');
    },
    onError: (err: Error) => toast.error(err.message),
  });
}

export function useRequeueFailedJobsByType() {
  const qc = useQueryClient();

  return useMutation({
    mutationFn: (type: string) => api.requeueFailedJobsByType(type),
    onSuccess: (result) => {
      invalidateJobs(qc);
      announceRequeue(result);
    },
    onError: (err: Error) => toast.error(err.message),
  });
}

export function useDeleteFailedJobsByType() {
  const qc = useQueryClient();

  return useMutation({
    mutationFn: (type: string) => api.deleteFailedJobsByType(type),
    onSuccess: () => {
      invalidateJobs(qc);
      toast.success('Failed jobs deleted');
    },
    onError: (err: Error) => toast.error(err.message),
  });
}
