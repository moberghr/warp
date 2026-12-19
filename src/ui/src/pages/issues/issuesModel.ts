// The Issues list's filters as URL state, so a shared link or a refresh reproduces the list. Pure: the
// page reads and writes through here. Defaults are left out of the URL, and an unknown value reads as the default.

import { jobListUrl } from '@/lib/topologyModel';
import { ErrorGroupStatus, ErrorSource } from '@/types/issues';

export interface IssuesFilters {
  /** Null = every source. */
  source: ErrorSource | null;
  status: ErrorGroupStatus;
  /** Null = every application. */
  application: string | null;
  /** Also list the 4xx (StatusCode) groups, which are hidden by default. */
  show4xx: boolean;
}

export const DEFAULT_ISSUES_FILTERS: IssuesFilters = {
  source: null,
  status: ErrorGroupStatus.Unresolved,
  application: null,
  show4xx: false,
};

/** Every query key the Issues list reads (and owns when writing). */
const ISSUES_KEYS = ['source', 'status', 'application', 'show4xx'] as const;

const SOURCE_TOKENS: Record<ErrorSource, string> = {
  [ErrorSource.Job]: 'job',
  [ErrorSource.Endpoint]: 'endpoint',
  [ErrorSource.Adapter]: 'adapter',
  [ErrorSource.Client]: 'client',
  [ErrorSource.Bridge]: 'bridge',
};

const STATUS_TOKENS: Record<ErrorGroupStatus, string> = {
  [ErrorGroupStatus.Unresolved]: 'unresolved',
  [ErrorGroupStatus.Resolved]: 'resolved',
  [ErrorGroupStatus.Ignored]: 'ignored',
};

function fromToken<T extends number>(tokens: Record<T, string>, value: string | null): T | null {
  const entry = Object.entries(tokens).find(([, token]) => token === value);

  return entry ? (Number(entry[0]) as T) : null;
}

export function parseIssuesParams(params: URLSearchParams): IssuesFilters {
  const application = params.get('application');

  return {
    source: fromToken(SOURCE_TOKENS, params.get('source')),
    status: fromToken(STATUS_TOKENS, params.get('status')) ?? DEFAULT_ISSUES_FILTERS.status,
    application: application !== null && application.trim() !== '' ? application : null,
    show4xx: params.get('show4xx') === '1' || params.get('show4xx') === 'true',
  };
}

/** A copy of `params` carrying `filters` (defaults left out) and every other parameter unchanged. */
export function writeIssuesParams(params: URLSearchParams, filters: IssuesFilters): URLSearchParams {
  const next = new URLSearchParams(params);
  for (const key of ISSUES_KEYS) {
    next.delete(key);
  }

  if (filters.source !== null) {
    next.set('source', SOURCE_TOKENS[filters.source]);
  }

  if (filters.status !== DEFAULT_ISSUES_FILTERS.status) {
    next.set('status', STATUS_TOKENS[filters.status]);
  }

  if (filters.application) {
    next.set('application', filters.application);
  }

  if (filters.show4xx) {
    next.set('show4xx', '1');
  }

  return next;
}

const HOUR_MS = 3_600_000;

/** At least this many hourly slots, so one busy hour is one bar among many instead of a full-width block. */
export const TREND_MIN_HOURS = 24;

/** At most this many: a group seen over weeks keeps its newest week. */
export const TREND_MAX_HOURS = 168;

/**
 * The issue's hourly trend as contiguous slots ending at the current hour, empty hours included. The API returns
 * only the hours that had events, so drawn as-is a group seen in a single hour was one bar the width of the chart.
 */
export function trendSlots(points: { hour: string; count: number }[], now: Date): { hour: Date; count: number }[] {
  const end = Math.floor(now.getTime() / HOUR_MS) * HOUR_MS;
  const counts = new Map<number, number>();
  for (const point of points) {
    const hour = Math.floor(new Date(point.hour).getTime() / HOUR_MS) * HOUR_MS;
    counts.set(hour, (counts.get(hour) ?? 0) + point.count);
  }

  const earliest = Math.min(end - (TREND_MIN_HOURS - 1) * HOUR_MS, ...counts.keys());
  const start = Math.max(earliest, end - (TREND_MAX_HOURS - 1) * HOUR_MS);
  const slots: { hour: Date; count: number }[] = [];
  for (let hour = start; hour <= end; hour += HOUR_MS) {
    slots.push({ hour: new Date(hour), count: counts.get(hour) ?? 0 });
  }

  return slots;
}

// Culprits of a job-source issue that name no job type: the overflow bucket past MaxDistinctErrorGroups
// (ErrorGroupAggregator's `{other}`) and the worker's placeholder for a job stored without a type.
const NOT_A_JOB_TYPE = new Set(['{other}', 'job']);

/**
 * Where "View jobs of this type" goes: the jobs-by-type list of the issue's culprit, or null when there is none to
 * open. Only a job-source issue's culprit is a job type (an endpoint's is a route, an adapter's an operation, a
 * client's a script location, a bridge's a queue). It is the type WITHOUT its assembly, which the list matches
 * against the stored assembly-qualified names (#478). The list holds every job of that type in any state, not the
 * jobs that hit this issue: those are linked one by one from the recent occurrences (the last 10 only).
 */
export function affectedJobsLink(issue: { source: ErrorSource; culprit: string | null | undefined }): string | null {
  const culprit = issue.culprit ?? '';
  if (issue.source !== ErrorSource.Job || culprit.trim() === '' || NOT_A_JOB_TYPE.has(culprit)) return null;

  return jobListUrl(culprit);
}
