// The Jobs list pages' URL state, pure. The state is the path (`/jobs/:state`); the query string carries the rest, so
// a shared link or a refresh reproduces the list. Defaults are left out of the URL, and an unknown
// value reads as the default. The job list API filters by state only, plus the job type on the failed list, so those
// and the page are the whole of it (no queue, application or search filter exists to keep).

import type { JobExecutionStatModel } from '@/types/applications';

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

/**
 * Whether a stored job type is the one the jobs-by-type page was opened for, as `GET jobs/by-type` matches it
 * (TypeMatch.ShortNamePattern): the same name, or, for a name given without any assembly part (an issue's culprit,
 * `Shop.Jobs.SendEmail`), a stored assembly-qualified name that continues with a comma right after it. So
 * `Shop.Jobs.SendEmailLater, Shop` is another type.
 */
export function matchesJobType(stored: string, type: string): boolean {
  if (stored === type) return true;

  return type !== '' && !type.includes(',') && stored.startsWith(`${type},`);
}

/** The execution metrics of one type, and how many metric rows (assembly versions of the type) they add up. */
export interface JobTypeStat {
  stat: JobExecutionStatModel;
  /** More than one: the percentiles are upper bounds, the largest of the rows'. */
  rows: number;
}

/**
 * The jobs-by-type header's metrics for `type`. The metric rows are keyed by the stored assembly-qualified name, so
 * a type given without its assembly can match one row per deployed assembly version: their counts add up, the
 * average is weighted by executions, and the percentile of the union is at most the largest of the rows'.
 */
export function jobTypeStat(rows: JobExecutionStatModel[] | undefined, type: string): JobTypeStat | null {
  const matched = (rows ?? []).filter((x) => matchesJobType(x.identifier, type));
  if (matched.length === 0) return null;
  if (matched.length === 1) return { stat: matched[0], rows: 1 };

  const executedCount = matched.reduce((sum, x) => sum + x.executedCount, 0);
  const errorCount = matched.reduce((sum, x) => sum + x.errorCount, 0);
  const durationSum = matched.reduce((sum, x) => sum + x.avgDurationMs * x.executedCount, 0);

  return {
    stat: {
      identifier: type,
      executedCount,
      errorCount,
      errorRate: executedCount > 0 ? errorCount / executedCount : 0,
      avgDurationMs: executedCount > 0 ? durationSum / executedCount : 0,
      p95DurationMs: Math.max(...matched.map((x) => x.p95DurationMs)),
      p99DurationMs: Math.max(...matched.map((x) => x.p99DurationMs)),
    },
    rows: matched.length,
  };
}
