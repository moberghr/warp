import { hashKey, type QueryKey } from '@tanstack/react-query';

// Loading behaviour shared by the paged grids, pure.

/**
 * How many skeleton rows stand in for a page that is still loading, so the table keeps the height the page will
 * have. With a known total that is what the page will hold: a full page, or what is left on the last one. Without
 * one it is a full page. Never less than one row (an empty or out-of-range page still shows that something is
 * loading) and never more than a page.
 *
 * `page` is zero-based, like every list in the dashboard.
 */
export function skeletonRowCount(page: number, pageSize: number, totalCount?: number | null): number {
  const size = Number.isFinite(pageSize) ? Math.max(1, Math.floor(pageSize)) : 1;
  if (totalCount == null || !Number.isFinite(totalCount)) {
    return size;
  }

  const index = Number.isFinite(page) ? Math.max(0, Math.floor(page)) : 0;
  const remaining = Math.floor(totalCount) - index * size;

  return Math.min(size, Math.max(1, remaining));
}

/**
 * Whether two query keys address the same list and differ at most in the page and the page size. The paged list
 * keys end in `page, pageSize` (lib/queryClient), so everything before those two is the list's identity: the state,
 * the filter, the owner.
 *
 * It decides `placeholderData`: the previous rows stay on screen while another page of the SAME list loads, and never
 * while a different list does (a state or filter switch), where they would be rows that do not belong to it.
 */
export function samePagedList(previous: QueryKey | undefined, current: QueryKey): boolean {
  if (!previous || previous.length < 2 || previous.length !== current.length) {
    return false;
  }

  return hashKey(previous.slice(0, -2)) === hashKey(current.slice(0, -2));
}
