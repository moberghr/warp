import type { DashboardStatistics } from '@/types';
import { DASHBOARD_LOCALE } from '@/utils/format';

// Two different numbers sit behind "how many completed jobs":
//   - the STATE count (stats.completed, a list's totalCount) counts job rows still in the table. Completed and
//     deleted rows expire after JobExpirationTimeout, so this count shrinks as retention removes them.
//   - the OUTCOME counters (stats:succeeded / stats:failed / stats:deleted, §8.33) count events ever recorded.
//     They only increase, and a job that ran again after a requeue counts once per run.
// The copy below keeps the two apart: "retained" for the state count, "succeeded / failed / deleted all time"
// for the counters, never one presented as the other. The retention period itself is not on the status API, so it
// is named by its setting rather than given a number.

/** Where the all-time numbers are broken down by reason. */
export const JOB_OUTCOMES_HREF = '/counters/job-outcomes';

export const RETENTION_NOTE = 'Completed and deleted jobs are removed once their retention period (JobExpirationTimeout) ends.';

export const SIDEBAR_RETAINED_HINT: Partial<Record<string, string>> = {
  '/jobs/completed': `Completed jobs still retained. ${RETENTION_NOTE}`,
  '/jobs/deleted': `Deleted jobs still retained. ${RETENTION_NOTE}`,
};

export const ALL_TIME_HINT =
  'Outcomes recorded since Warp started counting. Unlike the counts above, they never go down when retention removes old jobs. A job that ran again after a requeue counts once per run.';

export interface AllTimeOutcome {
  key: 'succeeded' | 'failed' | 'deleted';
  value: number;
  label: string;
}

/** The Dashboard's "All time" row: the three outcome counters, in lifecycle order. */
export function allTimeOutcomes(stats: Pick<DashboardStatistics, 'totalSucceeded' | 'totalFailed' | 'totalDeleted'>): AllTimeOutcome[] {
  return [
    { key: 'succeeded', value: stats.totalSucceeded, label: 'succeeded' },
    { key: 'failed', value: stats.totalFailed, label: 'failed' },
    { key: 'deleted', value: stats.totalDeleted, label: 'deleted' },
  ];
}

export interface RetainedSummary {
  retained: number;
  allTime: number;
  /** Follows the all-time number, e.g. "succeeded all time". */
  allTimeLabel: string;
  hint: string;
}

/**
 * The job list header for a state whose rows expire: the retained count beside the all-time counter. Null for every
 * other state, which keeps its plain "N total".
 *
 * Failed is deliberately left out. Failed jobs never expire (§8.2), so the list already shows every job that is in
 * Failed now and nothing is missing from it; stats:failed counts failures ever, including jobs since requeued or
 * deleted, so putting it beside the list's count would read as a gap that is not there.
 */
export function retainedSummary(
  state: string,
  retained: number,
  stats: Pick<DashboardStatistics, 'totalSucceeded' | 'totalDeleted'> | null,
): RetainedSummary | null {
  if (!stats) {
    return null;
  }

  if (state === 'completed') {
    return {
      retained,
      allTime: stats.totalSucceeded,
      allTimeLabel: 'succeeded all time',
      hint: `Retained: completed jobs still stored. ${RETENTION_NOTE} Succeeded all time: successful runs ever recorded. It never goes down, and a job that ran again after a requeue counts once per run.`,
    };
  }

  if (state === 'deleted') {
    return {
      retained,
      allTime: stats.totalDeleted,
      allTimeLabel: 'deleted all time',
      hint: `Retained: deleted jobs still stored. ${RETENTION_NOTE} Deleted all time: deletions ever recorded. It never goes down.`,
    };
  }

  return null;
}

export function formatCount(value: number): string {
  return value.toLocaleString(DASHBOARD_LOCALE);
}
