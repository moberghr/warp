import type { DashboardStatistics } from '@/types';
import { DASHBOARD_LOCALE } from '@/utils/format';

// Two different numbers sit behind "how many completed jobs":
//   - the STATE count (stats.completed / stats.deleted) counts job rows still in the table. Completed and deleted
//     rows expire after JobExpirationTimeout, so it shrinks as retention removes them.
//   - the OUTCOME counters (stats:succeeded / stats:deleted, §8.33) count events ever recorded. They only increase,
//     and a job that ran again after a requeue counts once per run.
// The Completed and Deleted sidebar badges show the all-time counter; the tooltip gives the exact number, names it
// for what it counts, and gives the retained count beside it. The retention period itself is not on the status API,
// so it is named by its setting rather than given a number.

const RETENTION_NOTE = 'Completed and deleted jobs are removed after their retention period (JobExpirationTimeout).';

export interface SidebarBadge {
  /** Drives the badge colour (muted at zero). */
  count: number;
  /** What the badge prints: compact for the all-time counters so the badge stays narrow. */
  display: string;
  title?: string;
}

/**
 * The Jobs sidebar badge for one state. Completed and Deleted show their all-time outcome counter; every other
 * state shows its row count unchanged. Failed keeps its row count on purpose: failed jobs never expire (§8.2), so
 * that count is already complete, and stats:failed counts failures (requeued and deleted jobs included), which is a
 * different number.
 */
export function jobsSidebarBadge(
  to: string,
  retained: number,
  stats: Pick<DashboardStatistics, 'totalSucceeded' | 'totalDeleted'> | null,
): SidebarBadge {
  const plain: SidebarBadge = { count: retained, display: String(retained) };
  if (!stats) {
    return plain;
  }

  if (to === '/jobs/completed') {
    return {
      count: stats.totalSucceeded,
      display: compactCount(stats.totalSucceeded),
      title: `All time: ${formatCount(stats.totalSucceeded)} successful runs (a job that ran again after a requeue counts once per run). Still retained: ${formatCount(retained)} completed jobs. ${RETENTION_NOTE}`,
    };
  }

  if (to === '/jobs/deleted') {
    return {
      count: stats.totalDeleted,
      display: compactCount(stats.totalDeleted),
      title: `All time: ${formatCount(stats.totalDeleted)} deletions. Still retained: ${formatCount(retained)} deleted jobs. ${RETENTION_NOTE}`,
    };
  }

  return plain;
}

const compact = new Intl.NumberFormat(DASHBOARD_LOCALE, { notation: 'compact', maximumFractionDigits: 1 });

/** 999, 15.7K, 1.2M: short enough for a sidebar badge. The exact number goes in the tooltip. */
export function compactCount(value: number): string {
  return compact.format(value);
}

export function formatCount(value: number): string {
  return value.toLocaleString(DASHBOARD_LOCALE);
}
