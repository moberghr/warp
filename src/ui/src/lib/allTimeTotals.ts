import type { DashboardStatistics } from '@/types';
import { DASHBOARD_LOCALE } from '@/utils/format';

// Two different numbers sit behind "how many completed jobs":
//   - the STATE count (stats.completed / stats.deleted) counts job rows still in the table. Completed and deleted
//     rows expire after JobExpirationTimeout, so it shrinks as retention removes them.
//   - the OUTCOME counters (stats:succeeded / stats:deleted, §8.33) count events ever recorded. They only increase,
//     and a job that ran again after a requeue counts once per run.
// The Completed and Deleted sidebar badges show the all-time counter; the list page's "N total" stays the retained
// count, with an info hint beside it saying why the two differ. The retention period itself is not on the status
// API, so it is named by its setting rather than given a number.

export interface SidebarBadge {
  /** Drives the badge colour (muted at zero). */
  count: number;
  /** What the badge prints. */
  display: string;
  title?: string;
}

/**
 * The Jobs sidebar badge for one state. Completed and Deleted show their all-time outcome counter, exact; every other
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
    return { count: stats.totalSucceeded, display: formatCount(stats.totalSucceeded), title: 'All time' };
  }

  if (to === '/jobs/deleted') {
    return { count: stats.totalDeleted, display: formatCount(stats.totalDeleted), title: 'All time' };
  }

  return plain;
}

/**
 * The info hint beside a list's "N total" where that total is smaller than the sidebar badge: why the two differ.
 * Null for every other state, which gets no icon.
 */
export function retentionHint(state: string): string | null {
  if (state === 'completed') {
    return 'This total counts completed jobs still stored. Completed and deleted jobs are removed after their retention period (JobExpirationTimeout). The sidebar shows the all-time count of successful runs, which never goes down.';
  }

  if (state === 'deleted') {
    return 'This total counts deleted jobs still stored. Completed and deleted jobs are removed after their retention period (JobExpirationTimeout). The sidebar shows the all-time count of deletions, which never goes down.';
  }

  return null;
}

export function formatCount(value: number): string {
  return value.toLocaleString(DASHBOARD_LOCALE);
}
