import { useQuery } from '@tanstack/react-query';
import * as api from '@/api';
import { queryKeys } from '@/lib/queryClient';
import { OPEN_ISSUES_QUERY } from '@/pages/issues/openIssues';

/** Same cadence as the Issues list itself: a group's count moves on the aggregator's tick, not per event. */
export const OPEN_ISSUES_POLL_MS = 30_000;

/**
 * The newest open issues and how many there are in all, from ONE small request: five rows plus the
 * filtered total the list endpoint already returns. The nav badge (every page) and the dashboard card
 * share this cache entry, so the dashboard costs no second request and the badge never fetches a list
 * just to count it.
 *
 * Polled, and deliberately outside every realtime scope: issues are folded by a server task, so a
 * JobFinalized push says nothing about them, and a key under queryScopes.jobs would refetch on every
 * completion (see useRetryingJobsCount for that mistake spelled out).
 */
export function useOpenIssues() {
  return useQuery({
    queryKey: queryKeys.openIssues,
    queryFn: () => api.getIssues(OPEN_ISSUES_QUERY),
    refetchInterval: OPEN_ISSUES_POLL_MS,
  });
}
