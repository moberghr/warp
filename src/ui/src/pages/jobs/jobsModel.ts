// The Jobs list pages' URL state, pure. The state is the path (`/jobs/:state`); the query string carries the rest, so
// a shared link or a refresh reproduces the list. Defaults are left out of the URL, and an unknown
// value reads as the default. The job list API filters by state only, plus the job type on the failed list, so those
// and the page are the whole of it (no queue, application or search filter exists to keep).

export interface JobListParams {
  /** Zero-based. */
  page: number;
  /** The failed list's job-type filter; null = every type. */
  type: string | null;
}

export const DEFAULT_JOB_LIST_PARAMS: JobListParams = { page: 0, type: null };

export function parsePage(value: string | null): number {
  const parsed = Number(value);

  return value !== null && Number.isInteger(parsed) && parsed > 0 ? parsed : 0;
}

export function parseJobListParams(params: URLSearchParams): JobListParams {
  const type = params.get('type');

  return { page: parsePage(params.get('page')), type: type !== null && type.trim() !== '' ? type : null };
}

/** A copy of `params` carrying `list` (defaults left out) and every other parameter unchanged. */
export function writeJobListParams(params: URLSearchParams, list: JobListParams): URLSearchParams {
  const next = new URLSearchParams(params);
  next.delete('page');
  next.delete('type');

  if (list.type) {
    next.set('type', list.type);
  }

  if (Number.isInteger(list.page) && list.page > 0) {
    next.set('page', String(list.page));
  }

  return next;
}

/** Which execution metrics the jobs-by-type header shows: the type's own, or its handler's. */
export type JobMetricsDimension = 'type' | 'handler';

/** The `metrics` parameter: `handler`, else the default `type`. */
export function parseMetricsDimension(params: URLSearchParams): JobMetricsDimension {
  return params.get('metrics') === 'handler' ? 'handler' : 'type';
}

export function writeMetricsDimension(params: URLSearchParams, dimension: JobMetricsDimension): URLSearchParams {
  const next = new URLSearchParams(params);
  next.delete('metrics');
  if (dimension === 'handler') {
    next.set('metrics', 'handler');
  }

  return next;
}

/** The dashboard's per-state job counts, the ones the Jobs sidebar shows (a slice of DashboardStatistics). */
export interface JobStateCounts {
  created: number;
  scheduled: number;
  processing: number;
  completed: number;
  failed: number;
  awaiting: number;
  deleted: number;
}

/**
 * How many jobs a list is expected to hold, before the list itself has answered: the type's count on the failed
 * list's type filter, else the state's count from the dashboard statistics. Undefined when neither is loaded or the
 * list has no count (Retrying is a filter with a count of its own, which this page does not ask for).
 *
 * An estimate, used only to size the skeleton rows of a list that is loading; the list's own total replaces it. The
 * state counts are the job rows in that state now (`DashboardStatistics.Completed`, `.Deleted`, ...: the same rows the
 * list pages through, expired ones gone from both), not the all-time outcome totals (`TotalSucceeded`, `TotalDeleted`),
 * so they differ from the list's total only by how old the statistics are.
 */
export function expectedJobListTotal(
  state: string,
  type: string | null,
  stateCounts: JobStateCounts | null | undefined,
  failedTypeCounts: readonly { type: string; count: number }[] | undefined,
): number | undefined {
  if (state === 'failed' && type !== null) {
    return failedTypeCounts?.find((x) => x.type === type)?.count;
  }

  if (!stateCounts) {
    return undefined;
  }

  switch (state) {
    case 'enqueued':
      return stateCounts.created;
    case 'scheduled':
      return stateCounts.scheduled;
    case 'processing':
      return stateCounts.processing;
    case 'completed':
      return stateCounts.completed;
    case 'failed':
      return stateCounts.failed;
    case 'awaiting':
      return stateCounts.awaiting;
    case 'deleted':
      return stateCounts.deleted;
    default:
      return undefined;
  }
}

// Deleting a job moves it to Deleted (a running one is cancelled first); it stays there, and can be requeued, until it
// expires. The confirmations say so instead of promising a permanent removal.
export const DELETED_CAN_BE_REQUEUED_ONE = 'It can be requeued from there until it expires.';
export const DELETED_CAN_BE_REQUEUED_MANY = 'They can be requeued from there until they expire.';
export const DELETE_ONE_DESCRIPTION = `The job will move to Deleted. ${DELETED_CAN_BE_REQUEUED_ONE}`;

// In dispatcher mode (the default) a worker group writes finished jobs in batches, so a job that has finished stays
// Processing until its batch is written: up to CompletionFlushInterval (100 ms by default) later, longer under load. A
// prefetched job is Processing from its claim, before a worker starts it. "Running" is the servers' own count (#560).
export const PROCESSING_TOTAL_HINT =
  'A finished job stays Processing until its worker group writes its completed jobs in one batch, usually within 100 ms (CompletionFlushInterval), and a prefetched job (PrefetchCount) is Processing before a worker starts it. So for a moment this total can be higher than the number of workers. Running counts the jobs a worker is executing, pipeline included, as each server reported with its last heartbeat (every 5 s by default, HealthCheckInterval); with the refresh of this page it can trail a change by up to about 10 s.';
export const PROCESSING_TOTAL_HINT_LABEL = 'Why this total can be higher than the number of workers';
