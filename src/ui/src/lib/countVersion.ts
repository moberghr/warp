import type { DashboardStatistics } from '@/types';

// The order of the answers that write the shared job counts (stores/jobCounts). One counter for every writer, taken
// when a request is SENT (a pushed status snapshot, which has no request, takes one when it is received), so the answer
// to the request sent last wins however late it arrives. A counter rather than a clock: two requests sent in the same
// millisecond still have an order.

let last = 0;

export function nextCountVersion(): number {
  last += 1;

  return last;
}

// The version of the request behind a status response travels WITH the response object, not beside it in the store:
// a write of `stats` that did not come from that request (a pushed snapshot, a test, the demo) cannot inherit a
// version left over from an earlier fetch.
const statsVersions = new WeakMap<DashboardStatistics, number>();

/** Records that `stats` answered the request sent with `version`. */
export function rememberStatsVersion(stats: DashboardStatistics, version: number): void {
  statsVersions.set(stats, version);
}

/** The version of the request that answered with `stats`, or undefined when no request is known for it. */
export function statsVersionOf(stats: DashboardStatistics): number | undefined {
  return statsVersions.get(stats);
}
