import { useMemo } from 'react';
import { create } from 'zustand';
import type { DashboardStatistics } from '@/types';
import { useDashboardStore } from '@/stores/dashboard';
import { nextCountVersion, statsVersionOf } from '@/lib/countVersion';

// ONE live count per job state, shared by every place that shows one: the header's Jobs badge, the Jobs sidebar,
// the list page's "N total" and its page count. Several responses carry such a count, and each writes it here:
//   - the status response (stats.created, .scheduled, ...), polled or pushed over SignalR;
//   - every UNFILTERED job list response, its totalCount for that state;
//   - the retrying count request (and the unfiltered Retrying list).
// Without this the sidebar showed the status response's count next to the list's own total, two answers from two
// moments, e.g. "2471" beside "1305 total".
//
// Newest wins: each write carries the version of its request (lib/countVersion, one counter taken when a request is
// SENT), and an answer to an older request never overwrites one to a newer request, however late it arrives. A pushed
// status snapshot has no request; it takes a version when it is received (the server built it just before sending).
//
// Completed and Deleted are not here on purpose: the sidebar shows their all-time counters (lib/allTimeTotals) and
// the list its retained rows, with a hint saying why the two differ. A list filtered by type never writes: its total
// is the type's, not the state's.

export const LIVE_COUNT_STATES = ['enqueued', 'scheduled', 'processing', 'awaiting', 'failed', 'retrying'] as const;

export type LiveCountState = (typeof LIVE_COUNT_STATES)[number];

export interface LiveCount {
  count: number;
  /** The version (lib/countVersion) of the request that answered with this count. */
  version: number;
}

interface JobCountsStore {
  counts: Partial<Record<LiveCountState, LiveCount>>;
  /** Records `count` for `state` unless a newer request already answered. */
  write: (state: LiveCountState, count: number, version: number) => void;
  /** Records the per-state counts a status response carries (Retrying is not on it). */
  writeStatus: (stats: DashboardStatistics, version: number) => void;
}

export function isLiveCountState(state: string): state is LiveCountState {
  return (LIVE_COUNT_STATES as readonly string[]).includes(state);
}

function merge(
  counts: Partial<Record<LiveCountState, LiveCount>>,
  entries: readonly (readonly [LiveCountState, number])[],
  version: number,
): Partial<Record<LiveCountState, LiveCount>> | null {
  let next: Partial<Record<LiveCountState, LiveCount>> | null = null;
  for (const [state, count] of entries) {
    const current = counts[state];
    if (current && current.version >= version) {
      continue;
    }

    next ??= { ...counts };
    next[state] = { count, version };
  }

  return next;
}

export const useJobCountsStore = create<JobCountsStore>((set, get) => ({
  counts: {},
  write: (state, count, version) => {
    const next = merge(get().counts, [[state, count]], version);
    if (next) {
      set({ counts: next });
    }
  },
  writeStatus: (stats, version) => {
    const next = merge(
      get().counts,
      [
        ['enqueued', stats.created],
        ['scheduled', stats.scheduled],
        ['processing', stats.processing],
        ['awaiting', stats.awaiting],
        ['failed', stats.failed],
      ],
      version,
    );
    if (next) {
      set({ counts: next });
    }
  },
}));

// Every status response reaches the dashboard store, whichever path brought it (the /status fetch, the SignalR
// snapshot, a test or the demo writing it directly), so the counts follow that store rather than each writer. A
// fetched response carries its request's version (lib/countVersion); any other one was received just now and takes a
// new version.
useDashboardStore.subscribe((state, previous) => {
  if (!state.stats || state.stats === previous.stats) {
    return;
  }

  useJobCountsStore.getState().writeStatus(state.stats, statsVersionOf(state.stats) ?? nextCountVersion());
});

/** The live count of one state, or undefined while nothing has answered for it. */
export function useLiveCount(state: string): LiveCount | undefined {
  return useJobCountsStore((x) => (isLiveCountState(state) ? x.counts[state] : undefined));
}

/**
 * The status response with its per-state counts replaced by the live ones, for the readers that take the whole
 * statistics object (the header badges, the sidebar). Null while the status has not answered.
 */
export function useLiveStats(): DashboardStatistics | null {
  return useLiveStatsWhile(true);
}

/**
 * useLiveStats, read only while `enabled`: otherwise both selectors return null, so the caller does not re-render on
 * status updates it has no use for (the list page, once its rows are on screen).
 */
export function useLiveStatsWhile(enabled: boolean): DashboardStatistics | null {
  const stats = useDashboardStore((x) => (enabled ? x.stats : null));
  const counts = useJobCountsStore((x) => (enabled ? x.counts : null));

  return useMemo(() => (counts ? withLiveCounts(stats, counts) : null), [stats, counts]);
}

export function withLiveCounts(
  stats: DashboardStatistics | null,
  counts: Partial<Record<LiveCountState, LiveCount>>,
): DashboardStatistics | null {
  if (!stats) {
    return null;
  }

  return {
    ...stats,
    created: counts.enqueued?.count ?? stats.created,
    scheduled: counts.scheduled?.count ?? stats.scheduled,
    processing: counts.processing?.count ?? stats.processing,
    awaiting: counts.awaiting?.count ?? stats.awaiting,
    failed: counts.failed?.count ?? stats.failed,
  };
}

/** Test hook: forgets every count. */
export function resetJobCountsForTests() {
  useJobCountsStore.setState({ counts: {} });
}
